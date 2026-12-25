//! CORS and HSTS, configured the way the C# relay does it (Startup.cs).

use std::env;

use axum::{
    body::Body,
    http::{HeaderMap, HeaderName, HeaderValue, Uri, header, request::Parts},
    response::Response,
};
use tower_http::cors::{AllowOrigin, Any, CorsLayer};

/// 365 days, as in the C# relay's AddHsts.
const HSTS_VALUE: &str = "max-age=31536000";

/// `Cors:AllowedOrigins` from the environment: one list separated by `,` or `;`, or `Cors__AllowedOrigins__0`, `__1`, ...
/// Empty means any origin.
pub fn allowed_origins_from_env() -> Vec<String> {
    let list = env::var("Cors__AllowedOrigins").unwrap_or_default();
    let mut indexed = env::vars()
        .filter(|(name, _)| {
            name.to_ascii_lowercase()
                .starts_with("cors__allowedorigins__")
        })
        .collect::<Vec<_>>();
    indexed.sort();
    parse_origins(&list, indexed.into_iter().map(|(_, value)| value))
}

fn parse_origins(list: &str, indexed: impl Iterator<Item = String>) -> Vec<String> {
    let mut origins: Vec<String> = Vec::new();
    for origin in list.split([',', ';']).map(str::to_owned).chain(indexed) {
        let origin = origin.trim().trim_end_matches('/');
        if !origin.is_empty() && !origins.iter().any(|o| o.eq_ignore_ascii_case(origin)) {
            origins.push(origin.to_owned());
        }
    }
    origins
}

fn origin_is_allowed(allowed: &[String], origin: &HeaderValue) -> bool {
    origin
        .to_str()
        .is_ok_and(|origin| allowed.iter().any(|o| o.eq_ignore_ascii_case(origin)))
}

pub fn cors_layer(allowed: &[String]) -> CorsLayer {
    let any = allowed.is_empty() || allowed.iter().any(|origin| origin == "*");
    let origin = if any {
        AllowOrigin::from(Any)
    } else {
        let allowed = allowed.to_vec();
        AllowOrigin::predicate(move |origin: &HeaderValue, _: &Parts| {
            origin_is_allowed(&allowed, origin)
        })
    };
    CorsLayer::new()
        .allow_origin(origin)
        .allow_methods(Any)
        .allow_headers(Any)
        .expose_headers([
            HeaderName::from_static("grpc-status"),
            HeaderName::from_static("grpc-message"),
            HeaderName::from_static("grpc-status-details-bin"),
            HeaderName::from_static("grpc-encoding"),
            HeaderName::from_static("grpc-accept-encoding"),
            HeaderName::from_static("x-grpc-web"),
            header::USER_AGENT,
        ])
}

/// The host a request was made to, without the port: `:authority` on HTTP/2, `Host` on HTTP/1.1.
pub fn request_host(uri: &Uri, headers: &HeaderMap) -> Option<String> {
    let authority = uri.authority().map(|a| a.as_str()).or_else(|| {
        headers
            .get(header::HOST)
            .and_then(|value| value.to_str().ok())
    })?;
    let host = match authority.strip_prefix('[') {
        Some(v6) => v6.split(']').next()?,
        None => authority.split(':').next()?,
    };
    (!host.is_empty()).then(|| host.to_ascii_lowercase())
}

/// Tells browsers to stay on HTTPS for this host. Never for this computer, as in ASP.NET's HstsMiddleware.
pub fn add_hsts(host: Option<&str>, response: &mut Response<Body>) {
    if host.is_some_and(|host| !matches!(host, "localhost" | "127.0.0.1" | "::1")) {
        response.headers_mut().insert(
            header::STRICT_TRANSPORT_SECURITY,
            HeaderValue::from_static(HSTS_VALUE),
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn origins_come_from_the_list_and_the_indexed_values_without_repeats() {
        let origins = parse_origins(
            " https://a.example, https://b.example/ ;;HTTPS://A.example",
            ["https://c.example ".to_owned(), " ".to_owned()].into_iter(),
        );
        assert_eq!(
            origins,
            [
                "https://a.example",
                "https://b.example",
                "https://c.example"
            ]
        );
        assert!(parse_origins("", std::iter::empty()).is_empty());
    }

    #[test]
    fn only_listed_origins_are_allowed() {
        let allowed = ["https://a.example".to_owned()];
        let check = |origin| origin_is_allowed(&allowed, &HeaderValue::from_static(origin));
        assert!(check("https://A.example"));
        assert!(!check("https://a.example.other"));
        assert!(!check("http://a.example"));
        assert!(!check("null"));
    }

    #[test]
    fn hsts_skips_this_computer() {
        let sent = |uri: &str, host: Option<&str>| {
            let mut headers = HeaderMap::new();
            if let Some(host) = host {
                headers.insert(header::HOST, host.parse().unwrap());
            }
            let mut response = Response::new(Body::empty());
            let host = request_host(&uri.parse().unwrap(), &headers);
            add_hsts(host.as_deref(), &mut response);
            response
                .headers()
                .contains_key(header::STRICT_TRANSPORT_SECURITY)
        };
        assert!(sent("/health", Some("relay.example")));
        assert!(sent("/health", Some("relay.example:8443")));
        assert!(sent("https://relay.example/health", None));
        assert!(!sent("/health", Some("localhost:5001")));
        assert!(!sent("/health", Some("127.0.0.1")));
        assert!(!sent("/health", Some("[::1]:5001")));
        assert!(!sent("/health", None));
    }
}

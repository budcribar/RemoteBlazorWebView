# syntax=docker/dockerfile:1
# Rust RemoteBlazorWebView relay for Railway TCP proxy: single-port TLS + HTTP/2 (ALPN h2/http/1.1) on 8443.
# To fall back to the .NET 11 Native AOT relay, switch dockerfilePath to Dockerfile.dotnet in railway.json.
FROM rust:slim-bookworm AS build
RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates libssl-dev pkg-config \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY icons/ icons/
COPY src/Protos/ src/Protos/
COPY src/RemoteWebViewService.Lib/VoiceClient.js src/RemoteWebViewService.Lib/VoiceClient.js
COPY rust/remote-webview-server/ rust/remote-webview-server/
COPY global.json .gi[t] /gitstamp/
ARG RAILWAY_GIT_COMMIT_SHA=""
RUN sha="$RAILWAY_GIT_COMMIT_SHA"; \
    if [ -z "$sha" ] && [ -f /gitstamp/HEAD ]; then \
      head="$(cat /gitstamp/HEAD)"; \
      case "$head" in \
        "ref: "*) ref="${head#ref: }"; \
          if [ -f "/gitstamp/$ref" ]; then sha="$(cat "/gitstamp/$ref")"; \
          elif [ -f /gitstamp/packed-refs ]; then sha="$(grep " $ref\$" /gitstamp/packed-refs | cut -d' ' -f1)"; fi ;; \
        *) sha="$head" ;; \
      esac; \
    fi; \
    echo "Rust relay commit: ${sha:-unknown}"; \
    RAILWAY_GIT_COMMIT_SHA="${sha:-unknown}" \
      cargo build --locked --release --manifest-path rust/remote-webview-server/Cargo.toml

FROM gcr.io/distroless/cc-debian12:nonroot AS runtime
WORKDIR /app
COPY --from=build /src/rust/remote-webview-server/target/release/remote-webview-server ./
ENV ASPNETCORE_ENVIRONMENT=Production \
    REMOTEWEBVIEW_TLS_PORT=8443 \
    RUST_LOG=info
EXPOSE 8443
USER nonroot
ENTRYPOINT ["./remote-webview-server"]

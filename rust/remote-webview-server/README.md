# Rust relay port

This crate is a partial Rust implementation of the RemoteBlazorWebView relay. It compiles the canonical `src/Protos/webview.proto` and serves its existing gRPC method paths. Implemented paths include session creation, client file transfer, browser streaming and messages, basic control handoff, file watching, ClientIPC group/list/status/cache RPCs, shutdown, ID listing, ping, HTTP status and health endpoints, session pages, and static files with client and server cache behavior. ClientIPC follows the no-sign-in group policy; logged events are empty and relay sign-in/authorization is not ported.

The wider .NET relay still contains complete authorization policy, voice rooms, agent services, sign-in providers, full mirror and client-management behavior, logged-event reporting, and the embedded-host API. File watching supports the `REMOTEWEBVIEW_FILEWATCHER_ALLOWED_ROOT` restriction but is not yet integrated with relay sign-in authorization. Those paths are not ported yet, so this crate is not a drop-in replacement for `RemoteWebViewService`.

## Run locally

Install stable Rust for the host target, then:

```powershell
cargo build --manifest-path rust/remote-webview-server/Cargo.toml --release
$env:REMOTEWEBVIEW_HTTP_ADDR = "localhost:5001"
$env:REMOTEWEBVIEW_USE_CLIENT_CACHE = "true"
.\rust\remote-webview-server\target\release\remote-webview-server.exe
```

HTTP/WebSockets, gRPC-Web, and native HTTP/2 gRPC are served on a single port (`REMOTEWEBVIEW_HTTP_ADDR`, default `127.0.0.1:5001`). Setting `REMOTEWEBVIEW_TLS_CERT_PATH` and `REMOTEWEBVIEW_TLS_KEY_PATH` (or `REMOTEWEBVIEW_TLS_CERT_PEM` and `REMOTEWEBVIEW_TLS_KEY_PEM`) enables TLS with ALPN `h2`/`http/1.1`. Additional configuration is via `REMOTEWEBVIEW_HTTP_PUBLIC_URI`, `REMOTEWEBVIEW_GRPC_PUBLIC_URI`, `REMOTEWEBVIEW_USE_CLIENT_CACHE`, `REMOTEWEBVIEW_USE_SERVER_CACHE`, `REMOTEWEBVIEW_FILEWATCHER_ALLOWED_ROOT`, and `CACHE_TIMEOUT_SECONDS` (default 600).

## Compare with .NET Native AOT

From the repository root, run:

```powershell
.\scripts\bench-rust-vs-aot.ps1 -Rounds 3
```

The script builds this crate in release mode, publishes the net11 no-authorization relay as a `win-arm64` Native AOT process, then runs both servers against the same .NET 11 file-sync client. It alternates server order each round and writes raw samples plus median comparisons to `artifacts/benchmarks/rust-vs-aot.json`.

Scenarios cover a three-file 448-byte fetch, a three-file 1.75-MiB transfer through the production 8-KiB gRPC client chunks, conditional GETs with ETags and the net11 static-content Cache-Control provider, server-cache hits, gRPC session create/close, initial transfer of a 1-MiB file through FileWatcherIPC, and ClientIPC group/list/status/cache RPCs. Latency measures the full client-to-server request path. `driverAllocatedBytes` measures the common .NET client process only and does not compare server memory use.

The benchmark is a local loopback microbenchmark. It does not represent TLS, WAN latency, many concurrent sessions, or the relay features still pending in the Rust port.

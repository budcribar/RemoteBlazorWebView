# Rust Relay (`remote-webview-server`)

Rust implementation of the RemoteBlazorWebView relay server. It compiles the canonical `src/Protos/webview.proto` and `src/Protos/agent.proto` and serves HTTP/WebSockets, gRPC-Web, and native HTTP/2 gRPC on a **single port** with optional TLS (ALPN `h2` / `http/1.1`).

Implemented capabilities include session lifecycle (`WebViewIPC`), chunked file transfer with client/server caching, browser streaming and shared control (`BrowserIPC`), mirror waiting/reconnect/restart flows, `FileWatcherIPC`, `ClientIPC`, `AgentHub` / `AgentAdmin` (with `WatchActions`, the technician actions Admin saves in a shop's activity log), in-session voice signaling, and `RemoteTicket` authorization.

## Run locally

Install stable Rust (1.85+ / edition 2024), then:

```powershell
cargo build --manifest-path rust/remote-webview-server/Cargo.toml --release
$env:REMOTEWEBVIEW_HTTP_ADDR = "localhost:5001"
$env:REMOTEWEBVIEW_TLS_CERT_PATH = "$env:TEMP\rbwv-rust-devcert.pem"
$env:REMOTEWEBVIEW_TLS_KEY_PATH = "$env:TEMP\rbwv-rust-devcert.key"
.\rust\remote-webview-server\target\release\remote-webview-server.exe
```

### Configuration

- **Bind address**: `REMOTEWEBVIEW_HTTP_ADDR` (e.g. `localhost:5001`). When omitted, defaults to `0.0.0.0:$REMOTEWEBVIEW_TLS_PORT` (default `8443`) when TLS or `REMOTEWEBVIEW_TLS_PORT` is set, `0.0.0.0:$PORT` when `PORT` is set, or `127.0.0.1:5001` otherwise.
- **TLS**: `REMOTEWEBVIEW_TLS_CERT_PATH` + `REMOTEWEBVIEW_TLS_KEY_PATH`, or `REMOTEWEBVIEW_TLS_CERT_PEM` + `REMOTEWEBVIEW_TLS_KEY_PEM` (supports single-line `\n`-escaped env vars).
- **Caching & files**: `REMOTEWEBVIEW_USE_CLIENT_CACHE`, `REMOTEWEBVIEW_USE_SERVER_CACHE`, `CACHE_TIMEOUT_SECONDS` (default `600`), `REMOTEWEBVIEW_CACHE_SETTINGS_PATH` (optional JSON file path to persist `SetCache` toggles across restarts; defaults to `$REMOTEWEBVIEW_DATA_DIR/cache-settings.json`, `$RAILWAY_VOLUME_MOUNT_PATH/cache-settings.json`, or `/data/cache-settings.json` when `/data` exists; set to `none` to disable), `REMOTEWEBVIEW_FILEWATCHER_ALLOWED_ROOT`.
- **Auth & agents**: `Authorization__Provider=RemoteTicket`, `RelayTicket__AuthorityUrl`, `RelayTicket__SigningKey`, `PUBLIC_BASE_URL`, `AGENT_ENROLLMENT_KEYS`, `AGENT_ADMIN_KEY`.
- **CORS**: `Cors__AllowedOrigins` (a list separated by `,` or `;`, or `Cors__AllowedOrigins__0`, `__1`, ...). When omitted, any origin may call the gRPC-Web services.

### Compared with the C# relay

- **HSTS**: sent on every HTTPS response (365 days), except for `localhost` and in Development. The relay terminates TLS itself, so no proxy adds it.
- **gRPC compression**: every service reads gzip. Only `AgentAdmin` answers with gzip; the C# relay does so for every service, but session messages are small and compressing them costs latency and memory.
- **HTTP compression**: none. The C# relay doesn't compress over HTTPS either.
- **HTTPS redirect**: none. There is one port, and with TLS on it plain HTTP gets no answer. The C# relay turns the redirect off in the same setup.

## Performance Summary (Rust vs. `.NET 11`)

Measured head-to-head with [`rust/relay-bench`](../relay-bench) over single-port **HTTPS + HTTP/2** (`https://localhost:5001`, TLS + ALPN `h2`) on a 2-vCPU Linux VM (relay and load generator sharing the same 2 cores, 0 errors on both):

### Concurrent Active Sessions (Counter Click Round-Trip)
Each session holds 3 live streams (`CreateWebView`, `RequestClientFileRead`, `BrowserIPC.ReceiveMessage`) and sends 2 Counter clicks/sec with 1.5 KB render-batch responses:

| Concurrent Clients | Active H2 Streams | p50 (Rust / `.NET 11`) | p99 (Rust / `.NET 11`) | Server RSS (Rust / `.NET 11`) |
|---:|---:|---:|---:|---:|
| **50** | 150 | 1.20 ms / 1.96 ms | **2.10 ms** / 6.90 ms | **20.0 MB** / 111.2 MB |
| **250** | 750 | 0.94 ms / 1.22 ms | **1.81 ms** / 2.25 ms | **45.4 MB** / 161.4 MB |
| **500** | 1,500 | 1.07 ms / 1.74 ms | **2.58 ms** / 142.43 ms | **77.2 MB** / 226.5 MB |
| **1,000** | 3,000 | 1.31 ms / 3.04 ms | **3.50 ms** / 184.35 ms | **139.9 MB** / 311.2 MB |
| **2,000** | 6,000 | **3.28 ms** / 49.60 ms | **33.34 ms** / 372.98 ms | **264.5 MB** / 425.0 MB |
| **3,000** (Rust ceiling) | 9,000 | 101.80 ms / — | 416.82 ms / — | 4,283 clicks/sec (0 errors) |

- Under a **100 ms p99 SLO**, the Rust relay handles **~6–8× more concurrent clients** than `.NET 11` with **2–5.6× lower RSS memory** (~129 KB/session at 2,000 clients).

### Cold 29-File Page-Load Storm (Uncached, 8 KiB gRPC Chunks)
Each client simultaneously fetches all 29 Counter assets (~1.08 MB/session) end-to-end through the relay (`ServerCache=false`):

| Concurrent Loads | Total Data | Rust | `.NET 11` | Speedup |
|---:|---:|---|---|---:|
| **25** (725 files) | 25.7 MB | **159 ms** (161.4 MB/s, 113% CPU) | 368 ms (69.8 MB/s, 149% CPU) | **2.3× faster** |
| **50** (1,450 files) | 51.3 MB | **350 ms** (146.7 MB/s, 103% CPU) | 951 ms (54.0 MB/s, 161% CPU) | **2.7× faster** |

### Mirror Viewer Fan-Out & Full Windows CI Suite
- **Mirror fan-out** (20 apps × 25 mirror viewers = 500 browser streams): 5,000 broadcast deliveries in 1.40 s (**p50 = 7.76 ms**, **p99 = 11.84 ms**, 8% CPU).
- **Full Windows CI test suite** (all 7 shards passing on `FileSyncServer.Tests` + WPF/WinForms/Photino tutorial apps): **~38% faster** total test execution time vs. `.NET 11` (21m 13s vs. 33m 19s – 34m 46s summed across shards).

## Running Benchmarks

- **Concurrent scale benchmark** (`rust/relay-bench`):
  ```bash
  cargo build --release --manifest-path rust/relay-bench/Cargo.toml
  ./rust/relay-bench/target/release/relay-bench --label rust --host localhost --port 5001 --steps 50,100,250,500,1000,2000
  ```
- **Single-session microbenchmark vs. `.NET` Native AOT**:
  ```powershell
  .\scripts\bench-rust-vs-aot.ps1 -Rounds 3
  ```

use bytes::{BufMut, Bytes, BytesMut};
use http::{Request, StatusCode};
use http_body_util::{BodyExt, Full, StreamBody};
use hyper::body::{Frame, Incoming};
use hyper::client::conn::http2::{self, SendRequest};
use hyper_util::rt::{TokioExecutor, TokioIo};
use prost::Message;
use rustls::client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier};
use rustls::pki_types::{CertificateDer, ServerName, UnixTime};
use rustls::{ClientConfig, DigitallySignedStruct, SignatureScheme};
use serde::Serialize;
use std::collections::HashMap;
use std::env;
use std::sync::Arc;
use std::sync::atomic::{AtomicU64, AtomicUsize, Ordering};
use std::time::{Duration, Instant};
use tokio::net::TcpStream;
use tokio::sync::{Mutex, Notify, mpsc};
use tokio_rustls::TlsConnector;
use tokio_stream::wrappers::ReceiverStream;
use uuid::Uuid;

pub mod webview {
    tonic::include_proto!("webview");
}

use webview::{
    CacheRequest, ClientFileReadResponse, CreateWebViewRequest, FileData, FileMetadata,
    IdMessageRequest, Init, ReceiveMessageRequest, SendMessageRequest, SendSequenceMessageRequest,
    ServerFileReadRequest, StringRequest, WebMessageResponse,
    client_file_read_response::Response as FileClientResponse,
    server_file_read_request::RequestType,
};

#[derive(Debug)]
struct NoCertVerify;

impl ServerCertVerifier for NoCertVerify {
    fn verify_server_cert(
        &self,
        _end_entity: &CertificateDer<'_>,
        _intermediates: &[CertificateDer<'_>],
        _server_name: &ServerName<'_>,
        _ocsp_response: &[u8],
        _now: UnixTime,
    ) -> Result<ServerCertVerified, rustls::Error> {
        Ok(ServerCertVerified::assertion())
    }

    fn verify_tls12_signature(
        &self,
        _message: &[u8],
        _cert: &CertificateDer<'_>,
        _dss: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, rustls::Error> {
        Ok(HandshakeSignatureValid::assertion())
    }

    fn verify_tls13_signature(
        &self,
        _message: &[u8],
        _cert: &CertificateDer<'_>,
        _dss: &DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, rustls::Error> {
        Ok(HandshakeSignatureValid::assertion())
    }

    fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
        vec![
            SignatureScheme::RSA_PKCS1_SHA256,
            SignatureScheme::RSA_PKCS1_SHA384,
            SignatureScheme::RSA_PKCS1_SHA512,
            SignatureScheme::ECDSA_NISTP256_SHA256,
            SignatureScheme::ECDSA_NISTP384_SHA384,
            SignatureScheme::ED25519,
            SignatureScheme::RSA_PSS_SHA256,
            SignatureScheme::RSA_PSS_SHA384,
            SignatureScheme::RSA_PSS_SHA512,
        ]
    }
}

type BoxBody = http_body_util::combinators::BoxBody<Bytes, std::convert::Infallible>;

#[derive(Clone)]
struct H2Pool {
    host: String,
    port: u16,
    authority: String,
    tls: TlsConnector,
    senders: Arc<Vec<Mutex<Option<SendRequest<BoxBody>>>>>,
    rr: Arc<AtomicUsize>,
}

impl H2Pool {
    fn new(host: &str, port: u16, pool_size: usize) -> Self {
        let _ = rustls::crypto::ring::default_provider().install_default();
        let mut cfg = ClientConfig::builder()
            .dangerous()
            .with_custom_certificate_verifier(Arc::new(NoCertVerify))
            .with_no_client_auth();
        cfg.alpn_protocols = vec![b"h2".to_vec()];
        let tls = TlsConnector::from(Arc::new(cfg));
        let senders = (0..pool_size).map(|_| Mutex::new(None)).collect();
        Self {
            host: host.to_owned(),
            port,
            authority: format!("{host}:{port}"),
            tls,
            senders: Arc::new(senders),
            rr: Arc::new(AtomicUsize::new(0)),
        }
    }

    async fn get_sender(&self, slot: usize) -> Result<SendRequest<BoxBody>, String> {
        let mut guard = self.senders[slot % self.senders.len()].lock().await;
        if let Some(existing) = guard.as_ref() {
            if !existing.is_closed() {
                return Ok(existing.clone());
            }
        }
        let stream = TcpStream::connect((self.host.as_str(), self.port))
            .await
            .map_err(|e| format!("tcp connect: {e}"))?;
        let _ = stream.set_nodelay(true);
        let server_name =
            ServerName::try_from(self.host.clone()).map_err(|e| format!("server name: {e}"))?;
        let tls_stream = self
            .tls
            .connect(server_name, stream)
            .await
            .map_err(|e| format!("tls connect: {e}"))?;
        let (sender, conn) = http2::Builder::new(TokioExecutor::new())
            .initial_stream_window_size(1024 * 1024)
            .initial_connection_window_size(4 * 1024 * 1024)
            .max_concurrent_streams(2000)
            .handshake::<_, BoxBody>(TokioIo::new(tls_stream))
            .await
            .map_err(|e| format!("h2 handshake: {e}"))?;
        tokio::spawn(async move {
            let _ = conn.await;
        });
        *guard = Some(sender.clone());
        Ok(sender)
    }

    fn next_slot(&self) -> usize {
        self.rr.fetch_add(1, Ordering::Relaxed)
    }

    async fn send(&self, slot: usize, req: Request<BoxBody>) -> Result<http::Response<Incoming>, String> {
        let mut sender = self.get_sender(slot).await?;
        sender
            .ready()
            .await
            .map_err(|e| format!("h2 ready: {e}"))?;
        sender
            .send_request(req)
            .await
            .map_err(|e| format!("h2 send: {e}"))
    }

    fn uri(&self, path: &str) -> String {
        format!("https://{}{}", self.authority, path)
    }
}

fn encode_grpc_frame<M: Message>(msg: &M) -> Bytes {
    let len = msg.encoded_len();
    let mut buf = BytesMut::with_capacity(5 + len);
    buf.put_u8(0);
    buf.put_u32(len as u32);
    msg.encode(&mut buf).expect("prost encode");
    buf.freeze()
}

fn full_body(bytes: Bytes) -> BoxBody {
    Full::new(bytes).boxed()
}

struct GrpcFrameReader {
    body: Incoming,
    buf: BytesMut,
}

impl GrpcFrameReader {
    fn new(body: Incoming) -> Self {
        Self {
            body,
            buf: BytesMut::with_capacity(4096),
        }
    }

    async fn next_message<M: Message + Default>(&mut self) -> Result<Option<M>, String> {
        loop {
            if self.buf.len() >= 5 {
                let flags = self.buf[0];
                let len = u32::from_be_bytes([self.buf[1], self.buf[2], self.buf[3], self.buf[4]])
                    as usize;
                if self.buf.len() >= 5 + len {
                    let _ = self.buf.split_to(5);
                    let payload = self.buf.split_to(len);
                    // 0x80 bit marks gRPC-Web trailers frame
                    if (flags & 0x80) != 0 {
                        return Ok(None);
                    }
                    let msg = M::decode(payload).map_err(|e| format!("prost decode: {e}"))?;
                    return Ok(Some(msg));
                }
            }
            match self.body.frame().await {
                Some(Ok(frame)) => {
                    if let Ok(data) = frame.into_data() {
                        self.buf.extend_from_slice(&data);
                    }
                }
                Some(Err(e)) => return Err(format!("body read: {e}")),
                None => return Ok(None),
            }
        }
    }
}

/// 29-file Counter app bundle (~1.08 MB total, matching FileSyncServer.Tests Counter app).
fn counter_bundle() -> Arc<HashMap<String, Bytes>> {
    let mut files = HashMap::new();
    files.insert(
        "index.html".into(),
        Bytes::from_static(
            b"<!DOCTYPE html><html><head><base href=\"/\" /><link href=\"css/bootstrap/bootstrap.min.css\" rel=\"stylesheet\" /></head><body><div id=\"app\">Loading...</div><script src=\"_framework/blazor.webview.js\"></script></body></html>",
        ),
    );
    // Approximate real Counter app asset sizes summing to ~1.08 MB across 29 files
    let asset_sizes: &[(&str, usize)] = &[
        ("_framework/blazor.webview.js", 215_000),
        ("css/bootstrap/bootstrap.min.css", 163_000),
        ("css/app.css", 4_200),
        ("css/open-iconic/font/css/open-iconic-bootstrap.min.css", 9_400),
        ("css/open-iconic/font/fonts/open-iconic.woff", 14_984),
        ("favicon.ico", 32_038),
        ("RemoteBlazorWebViewTutorial.styles.css", 5_800),
        ("assets/bundle-01.js", 64_000),
        ("assets/bundle-02.js", 64_000),
        ("assets/bundle-03.js", 64_000),
        ("assets/bundle-04.js", 64_000),
        ("assets/bundle-05.js", 48_000),
        ("assets/bundle-06.js", 48_000),
        ("assets/bundle-07.js", 32_000),
        ("assets/bundle-08.js", 32_000),
        ("assets/bundle-09.js", 32_000),
        ("assets/bundle-10.js", 32_000),
        ("assets/chunk-11.css", 16_000),
        ("assets/chunk-12.css", 16_000),
        ("assets/chunk-13.css", 16_000),
        ("assets/chunk-14.css", 16_000),
        ("assets/chunk-15.css", 16_000),
        ("assets/icon-16.svg", 12_000),
        ("assets/icon-17.svg", 12_000),
        ("assets/icon-18.svg", 12_000),
        ("assets/icon-19.svg", 12_000),
        ("assets/icon-20.svg", 12_000),
        ("assets/icon-21.svg", 12_000),
    ];
    for (i, (name, size)) in asset_sizes.iter().enumerate() {
        let mut data = vec![b'A' + (i as u8 % 26); *size];
        if *size > 16 {
            data[0..4].copy_from_slice(b"/*ok");
        }
        files.insert((*name).to_owned(), Bytes::from(data));
    }
    Arc::new(files)
}

#[derive(Clone, Copy)]
struct ProcSample {
    rss_kb: u64,
    cpu_ticks: u64,
    time: Instant,
}

fn sample_proc(pid: u32) -> Option<ProcSample> {
    let status = std::fs::read_to_string(format!("/proc/{pid}/status")).ok()?;
    let mut rss_kb = 0u64;
    for line in status.lines() {
        if let Some(rest) = line.strip_prefix("VmRSS:") {
            rss_kb = rest
                .split_whitespace()
                .next()
                .and_then(|s| s.parse().ok())
                .unwrap_or(0);
            break;
        }
    }
    let stat = std::fs::read_to_string(format!("/proc/{pid}/stat")).ok()?;
    let after_comm = stat.rsplit_once(')')?.1;
    let fields: Vec<&str> = after_comm.split_whitespace().collect();
    // utime is field index 11 (14th overall), stime is index 12 (15th overall)
    let utime: u64 = fields.get(11)?.parse().ok()?;
    let stime: u64 = fields.get(12)?.parse().ok()?;
    Some(ProcSample {
        rss_kb,
        cpu_ticks: utime + stime,
        time: Instant::now(),
    })
}

fn cpu_percent(start: ProcSample, end: ProcSample) -> f64 {
    let dt = end.time.duration_since(start.time).as_secs_f64();
    if dt <= 0.0 {
        return 0.0;
    }
    let ticks = end.cpu_ticks.saturating_sub(start.cpu_ticks) as f64;
    // Linux USER_HZ is 100 ticks/sec
    (ticks / 100.0) / dt * 100.0
}

async fn set_server_cache(pool: &H2Pool, enabled: bool) -> Result<(), String> {
    let req = Request::builder()
        .method("POST")
        .uri(pool.uri("/webview.ClientIPC/SetCache"))
        .header("content-type", "application/grpc")
        .header("te", "trailers")
        .body(full_body(encode_grpc_frame(&CacheRequest {
            enable_server_cache: Some(enabled),
            enable_client_cache: Some(false),
        })))
        .map_err(|e| e.to_string())?;
    let resp = pool.send(pool.next_slot(), req).await?;
    let _ = resp.into_body().collect().await;
    Ok(())
}

async fn shutdown_session(pool: &H2Pool, slot: usize, id: &str, app_key: &str) {
    if let Ok(req) = Request::builder()
        .method("POST")
        .uri(pool.uri("/webview.WebViewIPC/Shutdown"))
        .header("content-type", "application/grpc")
        .header("te", "trailers")
        .header("x-app-key", app_key)
        .body(full_body(encode_grpc_frame(&IdMessageRequest {
            id: id.to_owned(),
        })))
    {
        if let Ok(resp) = pool.send(slot, req).await {
            let _ = resp.into_body().collect().await;
        }
    }
}

struct LiveSession {
    id: String,
    app_key: String,
    client_id: String,
    client_key: String,
    slot: usize,
    seq: AtomicU64,
    pending_clicks: Arc<Mutex<HashMap<u64, Instant>>>,
    latencies_us: Arc<Mutex<Vec<u64>>>,
    stop: Arc<Notify>,
    tasks: Vec<tokio::task::JoinHandle<()>>,
}

impl LiveSession {
    async fn start(
        pool: H2Pool,
        bundle: Arc<HashMap<String, Bytes>>,
        with_browser: bool,
        render_payload_bytes: usize,
    ) -> Result<Self, String> {
        let id = Uuid::new_v4().to_string();
        let app_key = Uuid::new_v4().simple().to_string() + &Uuid::new_v4().simple().to_string();
        let client_id = Uuid::new_v4().to_string();
        let client_key = Uuid::new_v4().simple().to_string();
        let slot = pool.next_slot();
        let stop = Arc::new(Notify::new());
        let pending_clicks: Arc<Mutex<HashMap<u64, Instant>>> = Arc::new(Mutex::new(HashMap::new()));
        let latencies_us: Arc<Mutex<Vec<u64>>> = Arc::new(Mutex::new(Vec::new()));
        let mut tasks = Vec::new();

        // 1. Open WebViewIPC/CreateWebView
        let create_req = Request::builder()
            .method("POST")
            .uri(pool.uri("/webview.WebViewIPC/CreateWebView"))
            .header("content-type", "application/grpc")
            .header("te", "trailers")
            .body(full_body(encode_grpc_frame(&CreateWebViewRequest {
                id: id.clone(),
                html_host_path: "index.html".into(),
                markup: String::new(),
                group: "bench".into(),
                host_name: "bench-host".into(),
                pid: 1234,
                process_name: "RelayBench".into(),
                enable_mirrors: true,
                voice_host_key: String::new(),
                owner_key: String::new(),
                participant_events: false,
                local_page_events: false,
                app_key: app_key.clone(),
            })))
            .map_err(|e| e.to_string())?;
        let create_resp = pool.send(slot, create_req).await?;
        if create_resp.status() != StatusCode::OK {
            return Err(format!("CreateWebView HTTP {}", create_resp.status()));
        }
        let mut create_reader = GrpcFrameReader::new(create_resp.into_body());
        match create_reader.next_message::<WebMessageResponse>().await? {
            Some(msg) if msg.response.starts_with("created:") => {}
            other => return Err(format!("CreateWebView unexpected: {other:?}")),
        }

        // 2. Open WebViewIPC/RequestClientFileRead bidi stream (await response headers inside task
        // because ASP.NET Core gRPC flushes response headers lazily on the first server message)
        let (file_out_tx, file_out_rx) = mpsc::channel::<Result<Frame<Bytes>, std::convert::Infallible>>(64);
        let init_frame = encode_grpc_frame(&ClientFileReadResponse {
            request_id: String::new(),
            client_id: id.clone(),
            path: String::new(),
            response: Some(FileClientResponse::Init(Init {
                html_host_path: "index.html".into(),
            })),
        });
        let _ = file_out_tx.send(Ok(Frame::data(init_frame))).await;
        let file_body = StreamBody::new(ReceiverStream::new(file_out_rx)).boxed();
        let file_req = Request::builder()
            .method("POST")
            .uri(pool.uri("/webview.WebViewIPC/RequestClientFileRead"))
            .header("content-type", "application/grpc")
            .header("te", "trailers")
            .header("x-app-key", app_key.as_str())
            .body(file_body)
            .map_err(|e| e.to_string())?;

        // Spawn file-sync responder task
        {
            let pool_c = pool.clone();
            let id_c = id.clone();
            let bundle_c = bundle.clone();
            let stop_c = stop.clone();
            tasks.push(tokio::spawn(async move {
                let Ok(file_resp) = pool_c.send(slot, file_req).await else {
                    return;
                };
                if file_resp.status() != StatusCode::OK {
                    return;
                }
                let mut file_reader = GrpcFrameReader::new(file_resp.into_body());
                loop {
                    let msg = tokio::select! {
                        _ = stop_c.notified() => break,
                        res = file_reader.next_message::<ServerFileReadRequest>() => match res {
                            Ok(Some(m)) => m,
                            _ => break,
                        }
                    };
                    let path = msg.path.trim_start_matches('/');
                    if msg.request_type == RequestType::MetaData as i32 {
                        let meta = if let Some(bytes) = bundle_c.get(path) {
                            FileMetadata {
                                length: bytes.len() as i64,
                                last_modified: 1_700_000_000,
                                status_code: 200,
                                e_tag: format!("\"{}-{}\"", path.len(), bytes.len()),
                                cache_control: "no-cache".into(),
                            }
                        } else {
                            FileMetadata {
                                length: 0,
                                last_modified: 0,
                                status_code: 404,
                                e_tag: String::new(),
                                cache_control: String::new(),
                            }
                        };
                        let resp = ClientFileReadResponse {
                            request_id: msg.request_id,
                            client_id: id_c.clone(),
                            path: msg.path,
                            response: Some(FileClientResponse::Metadata(meta)),
                        };
                        if file_out_tx
                            .send(Ok(Frame::data(encode_grpc_frame(&resp))))
                            .await
                            .is_err()
                        {
                            break;
                        }
                    } else if msg.request_type == RequestType::FileData as i32 {
                        if let Some(bytes) = bundle_c.get(path) {
                            for chunk in bytes.chunks(8192) {
                                let resp = ClientFileReadResponse {
                                    request_id: msg.request_id.clone(),
                                    client_id: id_c.clone(),
                                    path: msg.path.clone(),
                                    response: Some(FileClientResponse::FileData(FileData {
                                        file_chunk: chunk.to_vec(),
                                    })),
                                };
                                if file_out_tx
                                    .send(Ok(Frame::data(encode_grpc_frame(&resp))))
                                    .await
                                    .is_err()
                                {
                                    break;
                                }
                            }
                        }
                        // Send empty chunk to signal EOF (matches ClientFileSyncManager)
                        let eof = ClientFileReadResponse {
                            request_id: msg.request_id,
                            client_id: id_c.clone(),
                            path: msg.path,
                            response: Some(FileClientResponse::FileData(FileData {
                                file_chunk: Vec::new(),
                            })),
                        };
                        if file_out_tx
                            .send(Ok(Frame::data(encode_grpc_frame(&eof))))
                            .await
                            .is_err()
                        {
                            break;
                        }
                    }
                }
            }));
        }

        // Spawn app-side CreateWebView listener: echoes a realistic Blazor render batch on each click
        {
            let pool_c = pool.clone();
            let id_c = id.clone();
            let app_key_c = app_key.clone();
            let stop_c = stop.clone();
            let pad = "X".repeat(render_payload_bytes);
            tasks.push(tokio::spawn(async move {
                loop {
                    let msg = tokio::select! {
                        _ = stop_c.notified() => break,
                        res = create_reader.next_message::<WebMessageResponse>() => match res {
                            Ok(Some(m)) => m,
                            _ => break,
                        }
                    };
                    if let Some(rest) = msg.response.strip_prefix("click:") {
                        let reply = format!("render:{rest}:{pad}");
                        if let Ok(req) = Request::builder()
                            .method("POST")
                            .uri(pool_c.uri("/webview.WebViewIPC/SendMessage"))
                            .header("content-type", "application/grpc")
                            .header("te", "trailers")
                            .header("x-app-key", app_key_c.as_str())
                            .body(full_body(encode_grpc_frame(&SendMessageRequest {
                                id: id_c.clone(),
                                message: reply,
                            })))
                        {
                            if let Ok(resp) = pool_c.send(slot, req).await {
                                let _ = resp.into_body().collect().await;
                            }
                        }
                    }
                }
            }));
        }

        if with_browser {
            // 3. Browser: GET /app/{id} to attach session
            let app_req = Request::builder()
                .method("GET")
                .uri(pool.uri(&format!("/app/{id}")))
                .body(full_body(Bytes::new()))
                .map_err(|e| e.to_string())?;
            let app_resp = pool.send(slot, app_req).await?;
            let _ = app_resp.into_body().collect().await;

            // 4. Browser: Open BrowserIPC/ReceiveMessage (gRPC-Web stream)
            let recv_req = Request::builder()
                .method("POST")
                .uri(pool.uri("/webview.BrowserIPC/ReceiveMessage"))
                .header("content-type", "application/grpc-web+proto")
                .header("x-grpc-web", "1")
                .body(full_body(encode_grpc_frame(&ReceiveMessageRequest {
                    id: id.clone(),
                    client_id: client_id.clone(),
                    is_primary: true,
                    is_owner: false,
                    client_key: client_key.clone(),
                    owner_token: String::new(),
                })))
                .map_err(|e| e.to_string())?;
            let recv_resp = pool.send(slot, recv_req).await?;
            if recv_resp.status() != StatusCode::OK {
                return Err(format!("BrowserIPC/ReceiveMessage HTTP {}", recv_resp.status()));
            }
            let mut recv_reader = GrpcFrameReader::new(recv_resp.into_body());
            let pending_c = pending_clicks.clone();
            let lat_c = latencies_us.clone();
            let stop_c = stop.clone();
            tasks.push(tokio::spawn(async move {
                loop {
                    let msg = tokio::select! {
                        _ = stop_c.notified() => break,
                        res = recv_reader.next_message::<StringRequest>() => match res {
                            Ok(Some(m)) => m,
                            _ => break,
                        }
                    };
                    if let Some(rest) = msg.request.strip_prefix("render:") {
                        if let Some((cid_str, _)) = rest.split_once(':') {
                            if let Ok(cid) = cid_str.parse::<u64>() {
                                if let Some(sent_at) = pending_c.lock().await.remove(&cid) {
                                    lat_c.lock().await.push(sent_at.elapsed().as_micros() as u64);
                                }
                            }
                        }
                    }
                }
            }));

            // 5. Browser: Send "connected:" (seq 1)
            let conn_req = Request::builder()
                .method("POST")
                .uri(pool.uri("/webview.BrowserIPC/SendMessage"))
                .header("content-type", "application/grpc-web+proto")
                .header("x-grpc-web", "1")
                .body(full_body(encode_grpc_frame(&SendSequenceMessageRequest {
                    id: id.clone(),
                    message: "connected:".into(),
                    url: format!("https://localhost:5001/{id}"),
                    cookies: String::new(),
                    sequence: 1,
                    client_id: client_id.clone(),
                    is_primary: true,
                    client_key: client_key.clone(),
                })))
                .map_err(|e| e.to_string())?;
            let conn_resp = pool.send(slot, conn_req).await?;
            let _ = conn_resp.into_body().collect().await;
        }

        Ok(Self {
            id,
            app_key,
            client_id,
            client_key,
            slot,
            seq: AtomicU64::new(2),
            pending_clicks,
            latencies_us,
            stop,
            tasks,
        })
    }

    async fn send_click(&self, pool: &H2Pool, click_id: u64) -> Result<(), String> {
        let seq = self.seq.fetch_add(1, Ordering::Relaxed) as u32;
        self.pending_clicks.lock().await.insert(click_id, Instant::now());
        let req = Request::builder()
            .method("POST")
            .uri(pool.uri("/webview.BrowserIPC/SendMessage"))
            .header("content-type", "application/grpc-web+proto")
            .header("x-grpc-web", "1")
            .body(full_body(encode_grpc_frame(&SendSequenceMessageRequest {
                id: self.id.clone(),
                message: format!("click:{click_id}"),
                url: format!("https://localhost:5001/{}/counter", self.id),
                cookies: String::new(),
                sequence: seq,
                client_id: self.client_id.clone(),
                is_primary: true,
                client_key: self.client_key.clone(),
            })))
            .map_err(|e| e.to_string())?;
        let resp = pool.send(self.slot, req).await?;
        if resp.status() != StatusCode::OK {
            return Err(format!("SendMessage HTTP {}", resp.status()));
        }
        let _ = resp.into_body().collect().await;
        Ok(())
    }

    async fn close(self, pool: &H2Pool) {
        self.stop.notify_waiters();
        shutdown_session(pool, self.slot, &self.id, &self.app_key).await;
        for t in self.tasks {
            t.abort();
        }
    }
}

#[derive(Serialize)]
struct ClickStepResult {
    clients: usize,
    setup_ms: u64,
    clicks_sent: usize,
    clicks_completed: usize,
    errors: usize,
    throughput_clicks_per_sec: f64,
    p50_ms: f64,
    p95_ms: f64,
    p99_ms: f64,
    server_rss_mb: f64,
    kb_per_session: f64,
    server_cpu_pct: f64,
}

#[derive(Serialize)]
struct ColdLoadResult {
    clients: usize,
    server_cache: bool,
    total_files: usize,
    total_mb: f64,
    elapsed_ms: u64,
    sessions_per_sec: f64,
    mb_per_sec: f64,
    errors: usize,
    server_rss_mb: f64,
    server_cpu_pct: f64,
}

#[derive(Serialize)]
struct FanoutResult {
    apps: usize,
    mirrors_per_app: usize,
    total_viewers: usize,
    deliveries: usize,
    elapsed_ms: u64,
    deliveries_per_sec: f64,
    p50_ms: f64,
    p99_ms: f64,
    server_rss_mb: f64,
    server_cpu_pct: f64,
}

#[derive(Serialize)]
struct BenchReport {
    label: String,
    url: String,
    click_ramp: Vec<ClickStepResult>,
    cold_loads: Vec<ColdLoadResult>,
    fanout: FanoutResult,
}

fn percentile(sorted: &[u64], pct: f64) -> f64 {
    if sorted.is_empty() {
        return 0.0;
    }
    let idx = ((sorted.len() as f64 - 1.0) * pct).round() as usize;
    sorted[idx.min(sorted.len() - 1)] as f64 / 1000.0
}

async fn run_click_ramp(
    pool: &H2Pool,
    bundle: &Arc<HashMap<String, Bytes>>,
    steps: &[usize],
    server_pid: Option<u32>,
) -> Vec<ClickStepResult> {
    let mut results = Vec::new();
    let base_rss = server_pid.and_then(sample_proc).map(|s| s.rss_kb).unwrap_or(0);

    for &n in steps {
        eprintln!("  [click-ramp] starting {n} concurrent app+browser sessions...");
        let t_setup = Instant::now();
        let mut futs = Vec::with_capacity(n);
        for _ in 0..n {
            let p = pool.clone();
            let b = bundle.clone();
            futs.push(tokio::spawn(async move {
                LiveSession::start(p, b, true, 1500).await
            }));
        }
        let mut sessions = Vec::with_capacity(n);
        let mut errors = 0usize;
        for f in futs {
            match f.await {
                Ok(Ok(s)) => sessions.push(Arc::new(s)),
                Ok(Err(e)) => {
                    if errors < 3 {
                        eprintln!("    session start error: {e}");
                    }
                    errors += 1;
                }
                Err(_) => errors += 1,
            }
        }
        let setup_ms = t_setup.elapsed().as_millis() as u64;
        // Let streams settle briefly
        tokio::time::sleep(Duration::from_millis(200)).await;

        let proc_start = server_pid.and_then(sample_proc);
        let click_id_counter = Arc::new(AtomicU64::new(1));
        let send_errors = Arc::new(AtomicUsize::new(0));
        let rounds = 6usize; // 6 clicks per session spaced over ~3s = 2 Hz per session
        let t_run = Instant::now();

        let mut click_tasks = Vec::with_capacity(sessions.len());
        for (idx, sess) in sessions.iter().enumerate() {
            let s = sess.clone();
            let p = pool.clone();
            let cid = click_id_counter.clone();
            let errs = send_errors.clone();
            click_tasks.push(tokio::spawn(async move {
                // Stagger start across 500ms so clicks are distributed evenly
                tokio::time::sleep(Duration::from_millis((idx as u64 * 500) / (n.max(1) as u64))).await;
                for _ in 0..rounds {
                    let id = cid.fetch_add(1, Ordering::Relaxed);
                    if s.send_click(&p, id).await.is_err() {
                        errs.fetch_add(1, Ordering::Relaxed);
                    }
                    tokio::time::sleep(Duration::from_millis(500)).await;
                }
            }));
        }
        for t in click_tasks {
            let _ = t.await;
        }
        // Wait up to 2s for trailing replies
        let wait_until = Instant::now() + Duration::from_secs(2);
        let expected = sessions.len() * rounds;
        loop {
            let mut got = 0usize;
            for s in &sessions {
                got += s.latencies_us.lock().await.len();
            }
            if got >= expected || Instant::now() >= wait_until {
                break;
            }
            tokio::time::sleep(Duration::from_millis(25)).await;
        }
        let run_secs = t_run.elapsed().as_secs_f64();
        let proc_end = server_pid.and_then(sample_proc);

        let mut all_lat = Vec::with_capacity(expected);
        for s in &sessions {
            all_lat.extend_from_slice(&s.latencies_us.lock().await);
        }
        all_lat.sort_unstable();
        let completed = all_lat.len();
        errors += send_errors.load(Ordering::Relaxed);
        let rss_kb = proc_end.map(|s| s.rss_kb).unwrap_or(0);
        let kb_per_session = if sessions.is_empty() {
            0.0
        } else {
            rss_kb.saturating_sub(base_rss) as f64 / sessions.len() as f64
        };
        let cpu_pct = match (proc_start, proc_end) {
            (Some(a), Some(b)) => cpu_percent(a, b),
            _ => 0.0,
        };

        let res = ClickStepResult {
            clients: sessions.len(),
            setup_ms,
            clicks_sent: expected,
            clicks_completed: completed,
            errors,
            throughput_clicks_per_sec: completed as f64 / run_secs,
            p50_ms: percentile(&all_lat, 0.50),
            p95_ms: percentile(&all_lat, 0.95),
            p99_ms: percentile(&all_lat, 0.99),
            server_rss_mb: rss_kb as f64 / 1024.0,
            kb_per_session,
            server_cpu_pct: cpu_pct,
        };
        eprintln!(
            "    N={:4} | setup={:4}ms | {}/{} clicks ({:.0}/s) | p50={:.2}ms p95={:.2}ms p99={:.2}ms | RSS={:.1}MB ({:.1} KB/sess) | CPU={:.0}%",
            res.clients,
            res.setup_ms,
            res.clicks_completed,
            res.clicks_sent,
            res.throughput_clicks_per_sec,
            res.p50_ms,
            res.p95_ms,
            res.p99_ms,
            res.server_rss_mb,
            res.kb_per_session,
            res.server_cpu_pct
        );
        results.push(res);

        // Tear down all sessions before next step
        let mut closes = Vec::with_capacity(sessions.len());
        for s in sessions {
            if let Ok(owned) = Arc::try_unwrap(s) {
                let p = pool.clone();
                closes.push(tokio::spawn(async move { owned.close(&p).await }));
            }
        }
        for c in closes {
            let _ = c.await;
        }
        tokio::time::sleep(Duration::from_millis(300)).await;
    }
    results
}

async fn run_cold_load(
    pool: &H2Pool,
    bundle: &Arc<HashMap<String, Bytes>>,
    clients: usize,
    server_cache: bool,
    server_pid: Option<u32>,
) -> ColdLoadResult {
    let _ = set_server_cache(pool, server_cache).await;
    eprintln!("  [cold-load] N={clients} sessions x 29 files (~1.08 MB each), server_cache={server_cache}...");
    let mut sessions = Vec::with_capacity(clients);
    let mut start_futs = Vec::with_capacity(clients);
    for _ in 0..clients {
        let p = pool.clone();
        let b = bundle.clone();
        start_futs.push(tokio::spawn(async move {
            LiveSession::start(p, b, false, 0).await
        }));
    }
    for f in start_futs {
        if let Ok(Ok(s)) = f.await {
            sessions.push(s);
        }
    }
    // Wait briefly for all file streams to attach
    tokio::time::sleep(Duration::from_millis(150)).await;

    let paths: Arc<Vec<String>> = Arc::new(bundle.keys().cloned().collect());
    let proc_start = server_pid.and_then(sample_proc);
    let t0 = Instant::now();
    let total_bytes = Arc::new(AtomicU64::new(0));
    let total_files = Arc::new(AtomicUsize::new(0));
    let errors = Arc::new(AtomicUsize::new(0));

    let mut load_tasks = Vec::with_capacity(sessions.len());
    for s in &sessions {
        let id = s.id.clone();
        let slot = s.slot;
        let p = pool.clone();
        let paths_c = paths.clone();
        let tb = total_bytes.clone();
        let tf = total_files.clone();
        let errs = errors.clone();
        load_tasks.push(tokio::spawn(async move {
            // Fetch all 29 files concurrently over HTTP/2 (like a real browser page load)
            let mut file_futs = Vec::with_capacity(paths_c.len());
            for path in paths_c.iter() {
                let uri = if path == "index.html" {
                    p.uri(&format!("/{id}"))
                } else {
                    p.uri(&format!("/{id}/{path}"))
                };
                let p2 = p.clone();
                let tb2 = tb.clone();
                let tf2 = tf.clone();
                let e2 = errs.clone();
                file_futs.push(tokio::spawn(async move {
                    let req = Request::builder()
                        .method("GET")
                        .uri(uri)
                        .body(full_body(Bytes::new()))
                        .unwrap();
                    match p2.send(slot, req).await {
                        Ok(resp) if resp.status().is_success() => {
                            if let Ok(body) = resp.into_body().collect().await {
                                tb2.fetch_add(body.to_bytes().len() as u64, Ordering::Relaxed);
                                tf2.fetch_add(1, Ordering::Relaxed);
                            } else {
                                e2.fetch_add(1, Ordering::Relaxed);
                            }
                        }
                        _ => {
                            e2.fetch_add(1, Ordering::Relaxed);
                        }
                    }
                }));
            }
            for ff in file_futs {
                let _ = ff.await;
            }
        }));
    }
    for t in load_tasks {
        let _ = t.await;
    }
    let elapsed_ms = t0.elapsed().as_millis() as u64;
    let proc_end = server_pid.and_then(sample_proc);
    let secs = elapsed_ms as f64 / 1000.0;
    let mb = total_bytes.load(Ordering::Relaxed) as f64 / (1024.0 * 1024.0);
    let cpu_pct = match (proc_start, proc_end) {
        (Some(a), Some(b)) => cpu_percent(a, b),
        _ => 0.0,
    };

    let res = ColdLoadResult {
        clients: sessions.len(),
        server_cache,
        total_files: total_files.load(Ordering::Relaxed),
        total_mb: mb,
        elapsed_ms,
        sessions_per_sec: sessions.len() as f64 / secs.max(0.001),
        mb_per_sec: mb / secs.max(0.001),
        errors: errors.load(Ordering::Relaxed),
        server_rss_mb: proc_end.map(|s| s.rss_kb as f64 / 1024.0).unwrap_or(0.0),
        server_cpu_pct: cpu_pct,
    };
    eprintln!(
        "    N={:3} cache={:<5} | {} files ({:.1} MB) in {}ms | {:.1} sess/s | {:.1} MB/s | errs={} | RSS={:.1}MB | CPU={:.0}%",
        res.clients,
        res.server_cache,
        res.total_files,
        res.total_mb,
        res.elapsed_ms,
        res.sessions_per_sec,
        res.mb_per_sec,
        res.errors,
        res.server_rss_mb,
        res.server_cpu_pct
    );

    for s in sessions {
        s.close(pool).await;
    }
    let _ = set_server_cache(pool, false).await;
    tokio::time::sleep(Duration::from_millis(300)).await;
    res
}

async fn run_fanout(
    pool: &H2Pool,
    bundle: &Arc<HashMap<String, Bytes>>,
    apps: usize,
    mirrors_per_app: usize,
    server_pid: Option<u32>,
) -> FanoutResult {
    eprintln!("  [fan-out] {apps} apps x {mirrors_per_app} mirror viewers = {} browser streams...", apps * mirrors_per_app);
    let mut sessions = Vec::with_capacity(apps);
    for _ in 0..apps {
        if let Ok(s) = LiveSession::start(pool.clone(), bundle.clone(), true, 0).await {
            sessions.push(s);
        }
    }
    let stop = Arc::new(Notify::new());
    let mut viewer_tasks = Vec::new();
    let sent_times: Arc<Mutex<HashMap<u64, Instant>>> = Arc::new(Mutex::new(HashMap::new()));
    let all_lat: Arc<Mutex<Vec<u64>>> = Arc::new(Mutex::new(Vec::new()));

    // Attach mirrors_per_app viewers per app
    for s in &sessions {
        for _ in 0..mirrors_per_app {
            let p = pool.clone();
            let id = s.id.clone();
            let slot = p.next_slot();
            let stop_c = stop.clone();
            let sent_c = sent_times.clone();
            let lat_c = all_lat.clone();
            viewer_tasks.push(tokio::spawn(async move {
                let cid = Uuid::new_v4().to_string();
                let ckey = Uuid::new_v4().simple().to_string();
                let req = Request::builder()
                    .method("POST")
                    .uri(p.uri("/webview.BrowserIPC/ReceiveMessage"))
                    .header("content-type", "application/grpc-web+proto")
                    .header("x-grpc-web", "1")
                    .body(full_body(encode_grpc_frame(&ReceiveMessageRequest {
                        id,
                        client_id: cid,
                        is_primary: false,
                        is_owner: false,
                        client_key: ckey,
                        owner_token: String::new(),
                    })))
                    .unwrap();
                let Ok(resp) = p.send(slot, req).await else {
                    return;
                };
                let mut reader = GrpcFrameReader::new(resp.into_body());
                let mut local_lat = Vec::new();
                loop {
                    let msg = tokio::select! {
                        _ = stop_c.notified() => break,
                        res = reader.next_message::<StringRequest>() => match res {
                            Ok(Some(m)) => m,
                            _ => break,
                        }
                    };
                    if let Some(rest) = msg.request.strip_prefix("bcast:") {
                        if let Some((bid_s, _)) = rest.split_once(':') {
                            if let Ok(bid) = bid_s.parse::<u64>() {
                                if let Some(t0) = sent_c.lock().await.get(&bid).copied() {
                                    local_lat.push(t0.elapsed().as_micros() as u64);
                                }
                            }
                        }
                    }
                }
                lat_c.lock().await.extend(local_lat);
            }));
        }
    }
    tokio::time::sleep(Duration::from_millis(600)).await;

    let proc_start = server_pid.and_then(sample_proc);
    let t0 = Instant::now();
    let pad = "B".repeat(1500);
    let rounds = 10usize;
    let bid_counter = Arc::new(AtomicU64::new(1));
    for _ in 0..rounds {
        let mut send_futs = Vec::with_capacity(sessions.len());
        for s in &sessions {
            let p = pool.clone();
            let id = s.id.clone();
            let app_key = s.app_key.clone();
            let slot = s.slot;
            let bid = bid_counter.fetch_add(1, Ordering::Relaxed);
            sent_times.lock().await.insert(bid, Instant::now());
            let payload = format!("bcast:{bid}:{pad}");
            send_futs.push(tokio::spawn(async move {
                if let Ok(req) = Request::builder()
                    .method("POST")
                    .uri(p.uri("/webview.WebViewIPC/SendMessage"))
                    .header("content-type", "application/grpc")
                    .header("te", "trailers")
                    .header("x-app-key", app_key.as_str())
                    .body(full_body(encode_grpc_frame(&SendMessageRequest {
                        id,
                        message: payload,
                    })))
                {
                    if let Ok(resp) = p.send(slot, req).await {
                        let _ = resp.into_body().collect().await;
                    }
                }
            }));
        }
        for sf in send_futs {
            let _ = sf.await;
        }
        tokio::time::sleep(Duration::from_millis(100)).await;
    }
    tokio::time::sleep(Duration::from_millis(300)).await;
    let elapsed_ms = t0.elapsed().as_millis() as u64;
    let proc_end = server_pid.and_then(sample_proc);

    stop.notify_waiters();
    for vt in viewer_tasks {
        let _ = vt.await;
    }
    for s in sessions {
        s.close(pool).await;
    }

    let mut lats = all_lat.lock().await.clone();
    lats.sort_unstable();
    let deliveries = lats.len();
    let cpu_pct = match (proc_start, proc_end) {
        (Some(a), Some(b)) => cpu_percent(a, b),
        _ => 0.0,
    };
    let res = FanoutResult {
        apps,
        mirrors_per_app,
        total_viewers: apps * mirrors_per_app,
        deliveries,
        elapsed_ms,
        deliveries_per_sec: deliveries as f64 / (elapsed_ms as f64 / 1000.0).max(0.001),
        p50_ms: percentile(&lats, 0.50),
        p99_ms: percentile(&lats, 0.99),
        server_rss_mb: proc_end.map(|s| s.rss_kb as f64 / 1024.0).unwrap_or(0.0),
        server_cpu_pct: cpu_pct,
    };
    eprintln!(
        "    {} viewers | {} deliveries in {}ms ({:.0}/s) | p50={:.2}ms p99={:.2}ms | RSS={:.1}MB | CPU={:.0}%",
        res.total_viewers,
        res.deliveries,
        res.elapsed_ms,
        res.deliveries_per_sec,
        res.p50_ms,
        res.p99_ms,
        res.server_rss_mb,
        res.server_cpu_pct
    );
    res
}

#[tokio::main(flavor = "multi_thread")]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    let args: Vec<String> = env::args().collect();
    let mut label = "server".to_string();
    let mut host = "localhost".to_string();
    let mut port: u16 = 5001;
    let mut server_pid: Option<u32> = None;
    let mut steps: Vec<usize> = vec![50, 100, 250, 500, 1000];
    let mut pool_size: usize = 32;

    let mut i = 1;
    while i < args.len() {
        match args[i].as_str() {
            "--label" => {
                i += 1;
                label = args[i].clone();
            }
            "--host" => {
                i += 1;
                host = args[i].clone();
            }
            "--port" => {
                i += 1;
                port = args[i].parse()?;
            }
            "--pid" => {
                i += 1;
                server_pid = Some(args[i].parse()?);
            }
            "--steps" => {
                i += 1;
                steps = args[i]
                    .split(',')
                    .filter_map(|s| s.trim().parse().ok())
                    .collect();
            }
            "--pool" => {
                i += 1;
                pool_size = args[i].parse()?;
            }
            _ => {}
        }
        i += 1;
    }

    let pool = H2Pool::new(&host, port, pool_size);
    let bundle = counter_bundle();

    // Quick health check
    let hreq = Request::builder()
        .method("GET")
        .uri(pool.uri("/health"))
        .body(full_body(Bytes::new()))?;
    let hresp = pool.send(0, hreq).await?;
    if !hresp.status().is_success() {
        return Err(format!("Health check failed: {}", hresp.status()).into());
    }
    let _ = hresp.into_body().collect().await;

    eprintln!("=== Benchmarking {label} at https://{host}:{port} (pid={server_pid:?}) ===");
    let click_ramp = run_click_ramp(&pool, &bundle, &steps, server_pid).await;
    let cold_loads = vec![
        run_cold_load(&pool, &bundle, 25, false, server_pid).await,
        run_cold_load(&pool, &bundle, 50, false, server_pid).await,
        run_cold_load(&pool, &bundle, 50, true, server_pid).await,
    ];
    let fanout = run_fanout(&pool, &bundle, 20, 25, server_pid).await;

    let report = BenchReport {
        label,
        url: format!("https://{host}:{port}"),
        click_ramp,
        cold_loads,
        fanout,
    };
    println!("{}", serde_json::to_string_pretty(&report)?);
    Ok(())
}

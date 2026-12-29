use std::{
    collections::{BTreeMap, HashMap, VecDeque},
    env,
    net::SocketAddr,
    pin::Pin,
    sync::Arc,
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

use axum::{
    Json, Router,
    body::Body,
    extract::{
        Path as AxumPath, Query, RawQuery, State,
        ws::{Message, WebSocket, WebSocketUpgrade},
    },
    http::{HeaderMap, HeaderValue, StatusCode, header},
    response::{IntoResponse, Response},
    routing::get,
};
use bytes::Bytes;
use notify::{Event, RecursiveMode, Watcher};
use sha2::Digest;
use std::path::Path;
use tokio::sync::{Mutex, RwLock, mpsc, oneshot};
use tokio_stream::{Stream, StreamExt, wrappers::ReceiverStream};
use tonic::{codec::CompressionEncoding, Request, Response as GrpcResponse, Status, Streaming};
use tracing::{Event as TraceEvent, Subscriber, debug, info, warn};
use tracing_subscriber::{EnvFilter, Layer, layer::Context, prelude::*, registry::LookupSpan};
use uuid::Uuid;

mod actions;
mod ci_map;
mod http_policy;
mod progress_watch;

use ci_map::CiMap;
use progress_watch::{AGENT_ACK_TIMEOUT, ProgressEvent, ProgressWatch, WatchedProgress};

pub mod webview {
    tonic::include_proto!("webview");
}

pub mod agent {
    tonic::include_proto!("rwvagent");
}

use webview::{
    CacheRequest, ClientFileReadResponse, ClientResponse, ClientResponseList, ClientState,
    ConnectionResponse, CreateWebViewRequest, FileChangedNotification, FileChunk, FileData,
    FileMetadata, IdArrayResponse, IdMessageRequest, LoggedEventResponse, PingMessageRequest,
    PingMessageResponse, ReceiveMessageRequest, RestartRequest, SendMessageRequest,
    AppMessageReply, AppMessageRequest, SendMessageResponse, SendSequenceMessageRequest,
    ServerFileReadRequest, ServerResponse,
    SetPrimaryRequest, StringRequest, TaskResponse, UserMessageRequest, UserRequest, UserResponse,
    WatchFileRequest, WatchFileResponse, WebMessageResponse,
    app_message_ipc_server::{AppMessageIpc, AppMessageIpcServer},
    browser_ipc_server::{BrowserIpc, BrowserIpcServer},
    client_file_read_response::Response as FileClientResponse,
    client_ipc_server::{ClientIpc, ClientIpcServer},
    file_watcher_ipc_server::{FileWatcherIpc, FileWatcherIpcServer},
    watch_file_response::Response as WatchResponse,
    web_view_ipc_server::{WebViewIpc, WebViewIpcServer},
};

type Sessions = Arc<RwLock<HashMap<String, Arc<Session>>>>;
type Outbound = Pin<Box<dyn Stream<Item = Result<ServerFileReadRequest, Status>> + Send>>;
type CreateOutbound = Pin<Box<dyn Stream<Item = Result<WebMessageResponse, Status>> + Send>>;
type PingOutbound = Pin<Box<dyn Stream<Item = Result<PingMessageResponse, Status>> + Send>>;
type WatchOutbound = Pin<Box<dyn Stream<Item = Result<WatchFileResponse, Status>> + Send>>;
type BrowserOutbound = Pin<Box<dyn Stream<Item = Result<StringRequest, Status>> + Send>>;
type ClientListOutbound = Pin<Box<dyn Stream<Item = Result<ClientResponseList, Status>> + Send>>;
type AgentHubOutbound = Pin<Box<dyn Stream<Item = Result<agent::HubCommand, Status>> + Send>>;
type AgentListOutbound = Pin<Box<dyn Stream<Item = Result<agent::AgentList, Status>> + Send>>;
type LaunchOutbound = Pin<Box<dyn Stream<Item = Result<agent::LaunchProgress, Status>> + Send>>;
type UpdateOutbound = Pin<Box<dyn Stream<Item = Result<agent::UpdateRpcdProgress, Status>> + Send>>;
type UninstallOutbound = Pin<Box<dyn Stream<Item = Result<agent::UninstallRpcdProgress, Status>> + Send>>;
type MetricsOutbound = Pin<Box<dyn Stream<Item = Result<agent::MetricsUpload, Status>> + Send>>;
type AlertsOutbound = Pin<Box<dyn Stream<Item = Result<agent::AlertUpload, Status>> + Send>>;
type ActionsOutbound =
    Pin<Box<dyn Stream<Item = Result<agent::TechnicianAction, Status>> + Send>>;

// A browser reload closes its IPC stream just before the HTTP refresh handler
// can flag the session for restart. Keep that handoff short so a real browser
// disconnect still shuts the app down promptly.
const PRIMARY_STREAM_RESTART_HANDOFF: Duration = Duration::from_secs(2);
/// How long a session that ends waits for its app to take the "shutdown:" message.
const SHUTDOWN_NOTICE_TIMEOUT: Duration = Duration::from_secs(5);

struct BrowserClient {
    key: String,
    owner: bool,
    join_order: u64,
    user_name: String,
    active_streams: usize,
}

struct Session {
    id: String,
    html_host_path: RwLock<String>,
    markup: String,
    process_name: String,
    host_name: String,
    pid: i32,
    group: String,
    app_key: String,
    owner_key: String,
    voice: Option<Arc<VoiceRoom>>,
    owner_holds_app: std::sync::atomic::AtomicBool,
    owner_page_served: std::sync::atomic::AtomicBool,
    page_served: std::sync::atomic::AtomicBool,
    owner_token: RwLock<String>,
    enable_mirrors: bool,
    participant_events: bool,
    local_page_events: bool,
    create_tx: mpsc::Sender<Result<WebMessageResponse, Status>>,
    browser_messages: tokio::sync::broadcast::Sender<StringRequest>,
    message_history: Mutex<Vec<StringRequest>>,
    latest_scroll: Mutex<Option<StringRequest>>,
    clients: Mutex<HashMap<String, BrowserClient>>,
    next_join_order: std::sync::atomic::AtomicU64,
    owner_client_id: RwLock<String>,
    primary_client_id: RwLock<String>,
    owner_control_initialized: std::sync::atomic::AtomicBool,
    restart_requested: std::sync::atomic::AtomicBool,
    restart_requested_notify: tokio::sync::Notify,
    refresh_armed: std::sync::atomic::AtomicBool,
    captured_cookies: RwLock<String>,
    controller_user_id: RwLock<Option<String>>,
    closed_tx: tokio::sync::watch::Sender<bool>,
    lent_by: RwLock<String>,
    control_change: Mutex<()>,
    sequence: Mutex<(u32, BTreeMap<u32, SendSequenceMessageRequest>)>,
    in_use: std::sync::atomic::AtomicBool,
    file_tx: RwLock<Option<mpsc::Sender<ServerFileReadRequest>>>,
    pending: Mutex<HashMap<String, Pending>>,
    file_cache: Mutex<HashMap<String, CachedFile>>,
    started: Instant,
    total_files_read: std::sync::atomic::AtomicI32,
    total_bytes_read: std::sync::atomic::AtomicI64,
    ping_active: std::sync::atomic::AtomicBool,
    /// App messages waiting for the app's "appReply:", by correlation id (AppMessageIPC.Send).
    app_replies: Mutex<HashMap<String, oneshot::Sender<AppReplyEnvelope>>>,
}

struct VoicePeer {
    tx: mpsc::Sender<String>,
}
#[derive(Default)]
struct VoiceState {
    host: Option<VoicePeer>,
    controller: Option<VoicePeer>,
    controller_connected: bool,
    mirror_granted: bool,
    page_granted: bool,
    page_claimed: bool,
    call_id: String,
    call_state: u8,
}
struct VoiceRoom {
    host_key: String,
    controller_key: String,
    page_key: String,
    state: std::sync::Mutex<VoiceState>,
}
impl VoiceRoom {
    fn controller_script(id: &str, key: &str) -> String {
        format!(
            "<script defer src=\"/voice/client.js\" data-session=\"{id}\" data-key=\"{key}\"></script>"
        )
    }
    fn create(key: &str) -> Option<Arc<Self>> {
        if key.len() != 64 || !key.bytes().all(|b| b.is_ascii_hexdigit()) {
            return None;
        }
        Some(Arc::new(Self {
            host_key: key.to_owned(),
            controller_key: Uuid::new_v4().simple().to_string()
                + &Uuid::new_v4().simple().to_string(),
            page_key: Uuid::new_v4().simple().to_string() + &Uuid::new_v4().simple().to_string(),
            state: std::sync::Mutex::new(VoiceState::default()),
        }))
    }
    fn join(&self, key: &str, tx: mpsc::Sender<String>) -> Result<bool, &'static str> {
        let Ok(mut s) = self.state.lock() else {
            return Err("lock_poisoned");
        };
        if constant_time_eq(key.as_bytes(), self.host_key.as_bytes()) {
            if s.host.is_some() {
                return Err("host_already_connected");
            }
            s.host = Some(VoicePeer { tx });
            return Ok(true);
        }
        if constant_time_eq(key.as_bytes(), self.controller_key.as_bytes()) {
            let controller_open = if s.mirror_granted {
                s.controller.is_none()
            } else {
                !s.controller_connected
            };
            if !controller_open {
                return Err("controller_already_connected");
            }
            s.controller_connected = true;
            s.controller = Some(VoicePeer { tx });
            return Ok(false);
        }
        Err("unrecognized_key")
    }
    fn grant_controller(&self) -> Option<String> {
        let mut s = self.state.lock().ok()?;
        if s.page_granted {
            return None;
        }
        s.page_granted = true;
        Some(self.page_key.clone())
    }
    fn take_controller_page(&self, cookie: Option<&str>) -> Option<String> {
        let key = cookie?;
        if !constant_time_eq(key.as_bytes(), self.page_key.as_bytes()) {
            return None;
        }
        let mut s = self.state.lock().ok()?;
        if s.page_claimed {
            return None;
        }
        s.page_claimed = true;
        Some(self.controller_key.clone())
    }
    fn take_controller_for_mirror(&self) -> Option<String> {
        let mut s = self.state.lock().ok()?;
        if (s.page_granted || s.page_claimed) && !s.mirror_granted {
            return None;
        }
        if s.controller.is_some() {
            return None;
        }
        s.page_granted = true;
        s.page_claimed = true;
        s.mirror_granted = true;
        Some(self.controller_key.clone())
    }
    fn forward(&self, host: bool, message: &str, sender: &mpsc::Sender<String>) -> bool {
        let Ok(v) = serde_json::from_str::<serde_json::Value>(message) else {
            return false;
        };
        let (Some(ty), Some(id)) = (
            v.get("type").and_then(|x| x.as_str()),
            v.get("callId").and_then(|x| x.as_str()),
        ) else {
            return false;
        };
        if Uuid::parse_str(id).map_or(true, |value| value.is_nil()) {
            return false;
        }
        let Ok(mut s) = self.state.lock() else {
            return false;
        };
        let target = if host {
            s.controller.as_ref()
        } else {
            s.host.as_ref()
        }
        .map(|peer| peer.tx.clone());
        let Some(target) = target else {
            if let Ok(value) =
                serde_json::to_string(&serde_json::json!({"type":"unavailable","callId":id}))
            {
                let _ = sender.try_send(value);
            }
            return true;
        };
        let valid = match ty {
            "invite" if !host && s.call_state == 0 => {
                s.call_id = id.to_owned();
                s.call_state = 1;
                true
            }
            "accept" if host && s.call_state == 1 && s.call_id == id => {
                s.call_state = 2;
                true
            }
            "offer" if !host && s.call_state == 2 && s.call_id == id => true,
            "answer" if host && s.call_state == 2 && s.call_id == id => true,
            "ice" if s.call_state == 2 && s.call_id == id => true,
            "end" if s.call_state != 0 && s.call_id == id => {
                s.call_state = 0;
                true
            }
            _ => false,
        };
        if valid {
            let _ = target.try_send(message.to_owned());
        }
        true
    }
    fn leave(&self, host: bool, sender: &mpsc::Sender<String>) {
        if let Ok(mut s) = self.state.lock() {
            let is_current = if host {
                s.host.as_ref().is_some_and(|p| p.tx.same_channel(sender))
            } else {
                s.controller
                    .as_ref()
                    .is_some_and(|p| p.tx.same_channel(sender))
            };
            if !is_current {
                return;
            }
            let other = if host {
                s.controller.as_ref()
            } else {
                s.host.as_ref()
            };
            if s.call_state != 0 {
                if let Some(peer) = other {
                    let _ = peer
                        .tx
                        .try_send(serde_json::json!({"type":"end","callId":s.call_id}).to_string());
                }
            }
            if host {
                s.host = None;
            } else {
                s.controller = None;
            }
            s.call_state = 0;
        }
    }
}

struct CachedFile {
    etag: String,
    bytes: Bytes,
    expires_at: tokio::time::Instant,
}

enum Pending {
    Metadata(oneshot::Sender<FileMetadata>),
    FileData(mpsc::Sender<Bytes>),
}

#[derive(Clone)]
struct AppState {
    sessions: Sessions,
    client_cache: Arc<std::sync::atomic::AtomicBool>,
    server_cache: Arc<std::sync::atomic::AtomicBool>,
    cache_settings_path: Option<std::path::PathBuf>,
    cache_settings_lock: Arc<std::sync::Mutex<()>>,
    cache_timeout: Duration,
    client_events: tokio::sync::broadcast::Sender<()>,
    started: std::time::Instant,
    grpc_public_uri: String,
    http_requests: Arc<std::sync::atomic::AtomicU64>,
    grpc_streams: Arc<std::sync::atomic::AtomicU64>,
    event_log: Arc<std::sync::Mutex<VecDeque<(SystemTime, Vec<String>)>>>,
    process_metrics: Arc<std::sync::Mutex<(Instant, ProcessMetrics)>>,
    agents: Arc<RwLock<CiMap<AgentRecord>>>,
    agent_events: tokio::sync::broadcast::Sender<()>,
    agent_connection_id: Arc<std::sync::atomic::AtomicU64>,
    enrollment_keys: Vec<String>,
    require_agent_keys: bool,
    admin_key: Option<String>,
    authorization_enabled: bool,
    ticket_authority: Option<String>,
    ticket_secret: Option<String>,
    ticket_login_url: Option<String>,
    allow_unregistered_groups: bool,
    group_cache: Arc<Mutex<HashMap<String, (Instant, RemoteTicketGroupInfo)>>>,
    http_client: reqwest::Client,
    latest_release: Arc<RwLock<Option<agent::ReleaseAvailableCommand>>>,
    launches: Arc<Mutex<CiMap<AgentLaunch>>>,
    launch_events: tokio::sync::broadcast::Sender<()>,
    public_base_url: Option<String>,
    metrics_events: tokio::sync::broadcast::Sender<agent::MetricsUpload>,
    alert_events: tokio::sync::broadcast::Sender<agent::AlertUpload>,
    actions: Arc<actions::ActionLog>,
    update_state: Arc<Mutex<AgentUpdateState>>,
    update_events: tokio::sync::broadcast::Sender<ProgressEvent<agent::UpdateRpcdProgress>>,
    uninstall_state: Arc<Mutex<AgentUninstallState>>,
    uninstall_events: tokio::sync::broadcast::Sender<ProgressEvent<agent::UninstallRpcdProgress>>,
    tls_enabled: bool,
    ping_interval: Duration,
    session_controllers: Arc<Mutex<HashMap<String, (Instant, String)>>>,
    shutdown_reasons: Arc<Mutex<HashMap<String, (Instant, String)>>>,
}

const FORGET_REQUEST_AFTER: Duration = Duration::from_secs(24 * 60 * 60);

// Words Admin matches on: keep them the same as AgentRegistry in the C# relay.
const NO_AGENT_ERROR: &str = "No computer was chosen";
const UNKNOWN_AGENT_ERROR: &str = "That computer isn't registered with the relay";
const OFFLINE_ERROR: &str = "That computer is offline";
const UNKNOWN_LAUNCH_ERROR: &str = "No launch with that request_id";

struct AgentRecord {
    info: agent::AgentInfo,
    commands: mpsc::Sender<agent::HubCommand>,
    token_hash: Option<[u8; 32]>,
    connection_id: u64,
    disconnect: tokio::sync::watch::Sender<bool>,
}

struct AgentLaunch {
    machine_id: String,
    progress: agent::LaunchProgress,
    updated: SystemTime,
    /// The signed-in user ID of whoever asked for the session (empty without sign-in), and the name shown for them.
    started_by: String,
    requester: String,
}

struct AgentUpdate {
    machine_id: String,
    progress: agent::UpdateRpcdProgress,
    updated: SystemTime,
}

struct PendingUpdateAck {
    request_id: String,
    ignore_request_id: Option<String>,
    sender: oneshot::Sender<agent::UpdateRpcdProgress>,
}

#[derive(Default)]
struct AgentUpdateState {
    updates: CiMap<AgentUpdate>,
    latest_by_machine: CiMap<String>,
    pending: CiMap<PendingUpdateAck>,
}

impl AgentUpdateState {
    fn remove_pending_if(&mut self, machine_id: &str, request_id: &str) {
        if self
            .pending
            .get(machine_id)
            .is_some_and(|pending| pending.request_id == request_id)
        {
            self.pending.remove(machine_id);
        }
    }

    /// The stored snapshot of one request, or of the computer's latest when `request_id` is empty.
    fn stored(&self, machine_id: &str, request_id: &str) -> Option<&agent::UpdateRpcdProgress> {
        let id = if request_id.is_empty() {
            self.latest_by_machine.get(machine_id)?
        } else {
            request_id
        };
        self.updates.get(id).map(|entry| &entry.progress)
    }

    fn forget_expired(&mut self, now: SystemTime) {
        let expired = self
            .updates
            .iter()
            .filter(|(_, entry)| {
                now.duration_since(entry.updated).unwrap_or_default() >= FORGET_REQUEST_AFTER
            })
            .map(|(id, entry)| (id.clone(), entry.machine_id.clone()))
            .collect::<Vec<_>>();
        for (id, machine_id) in expired {
            self.updates.remove(&id);
            if self
                .latest_by_machine
                .get(&machine_id)
                .is_some_and(|latest| latest.eq_ignore_ascii_case(&id))
            {
                self.latest_by_machine.remove(&machine_id);
            }
        }
    }
}

struct AgentUninstall {
    machine_id: String,
    progress: agent::UninstallRpcdProgress,
    updated: SystemTime,
}

struct PendingUninstallAck {
    request_id: String,
    ignore_request_id: Option<String>,
    sender: oneshot::Sender<agent::UninstallRpcdProgress>,
}

#[derive(Default)]
struct AgentUninstallState {
    uninstalls: CiMap<AgentUninstall>,
    latest_by_machine: CiMap<String>,
    pending: CiMap<PendingUninstallAck>,
}

impl AgentUninstallState {
    fn remove_pending_if(&mut self, machine_id: &str, request_id: &str) {
        if self
            .pending
            .get(machine_id)
            .is_some_and(|pending| pending.request_id == request_id)
        {
            self.pending.remove(machine_id);
        }
    }

    /// The stored snapshot of one request, or of the computer's latest when `request_id` is empty.
    fn stored(&self, machine_id: &str, request_id: &str) -> Option<&agent::UninstallRpcdProgress> {
        let id = if request_id.is_empty() {
            self.latest_by_machine.get(machine_id)?
        } else {
            request_id
        };
        self.uninstalls.get(id).map(|entry| &entry.progress)
    }

    fn forget_expired(&mut self, now: SystemTime) {
        let expired = self
            .uninstalls
            .iter()
            .filter(|(_, entry)| {
                now.duration_since(entry.updated).unwrap_or_default() >= FORGET_REQUEST_AFTER
            })
            .map(|(id, entry)| (id.clone(), entry.machine_id.clone()))
            .collect::<Vec<_>>();
        for (id, machine_id) in expired {
            self.uninstalls.remove(&id);
            if self
                .latest_by_machine
                .get(&machine_id)
                .is_some_and(|latest| latest.eq_ignore_ascii_case(&id))
            {
                self.latest_by_machine.remove(&machine_id);
            }
        }
    }
}

struct AgentHubService {
    state: AppState,
}

struct AgentAdminService {
    state: AppState,
}

#[derive(Default)]
struct AgentAdminAccess {
    admin_key_valid: bool,
    group_scope: Option<String>,
    user_name: Option<String>,
}

#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct TicketAuthorizeRequest<'a> {
    enrollment_key: Option<&'a str>,
    ticket: Option<&'a str>,
    agent_id: Option<&'a str>,
    agent_token: Option<&'a str>,
}

#[derive(serde::Deserialize)]
#[serde(rename_all = "camelCase")]
struct TicketAuthorizeResponse {
    accepted: bool,
    #[serde(default)]
    group: String,
    denial_reason: Option<String>,
    role: Option<String>,
    unattended_authorized: Option<bool>,
    issued_agent_token: Option<String>,
}

#[derive(serde::Deserialize)]
struct RemoteTicketPayload {
    oid: String,
    #[serde(default)]
    name: String,
    #[serde(default)]
    groups: Vec<String>,
    #[serde(default)]
    exp: i64,
}

#[derive(serde::Deserialize, Clone)]
#[serde(rename_all = "camelCase")]
struct RemoteTicketGroupInfo {
    #[serde(default)]
    active: bool,
    #[serde(default)]
    max_concurrent_sessions: i32,
}

async fn remote_ticket_group(
    state: &AppState,
    group: &str,
) -> Result<Option<RemoteTicketGroupInfo>, ()> {
    if let Some((expires, info)) = state.group_cache.lock().await.get(group).cloned() {
        if expires > Instant::now() {
            return Ok(Some(info));
        }
    }
    let (Some(authority), Some(secret)) = (&state.ticket_authority, &state.ticket_secret) else {
        return Err(());
    };
    let encoded_group =
        percent_encoding::utf8_percent_encode(group, percent_encoding::NON_ALPHANUMERIC);
    let response = state
        .http_client
        .get(format!(
            "{}/api/relay/groups/{encoded_group}",
            authority.trim_end_matches('/')
        ))
        .header("X-Relay-Secret", secret)
        .send()
        .await
        .map_err(|_| ())?;
    if response.status() == reqwest::StatusCode::NOT_FOUND {
        return Ok(None);
    }
    if !response.status().is_success() {
        return Err(());
    }
    let info: RemoteTicketGroupInfo = response.json().await.map_err(|_| ())?;
    state.group_cache.lock().await.insert(
        group.to_owned(),
        (Instant::now() + Duration::from_secs(30), info.clone()),
    );
    Ok(Some(info))
}

fn read_remote_ticket(token: &str, signing_key: &str) -> Option<RemoteTicketPayload> {
    use base64::Engine;
    use hmac::Mac;
    type HmacSha256 = hmac::Hmac<sha2::Sha256>;
    if token.len() > 16_384 {
        return None;
    }
    let (body_part, signature_part) = token.trim().split_once('.')?;
    if body_part.is_empty() || signature_part.is_empty() {
        return None;
    }
    let decode = |part: &str| {
        base64::engine::general_purpose::URL_SAFE_NO_PAD
            .decode(part)
            .or_else(|_| base64::engine::general_purpose::URL_SAFE.decode(part))
            .ok()
    };
    let signature = decode(signature_part)?;
    let body = decode(body_part)?;
    let mut mac = HmacSha256::new_from_slice(signing_key.as_bytes()).ok()?;
    mac.update(body_part.as_bytes());
    mac.verify_slice(&signature).ok()?;
    let payload: RemoteTicketPayload = serde_json::from_slice(&body).ok()?;
    let now = SystemTime::now().duration_since(UNIX_EPOCH).ok()?.as_secs() as i64;
    (!payload.oid.trim().is_empty() && payload.exp > now).then_some(payload)
}

fn remote_ticket_from_headers(headers: &HeaderMap) -> Option<String> {
    headers
        .get("x-relay-ticket")
        .and_then(|value| value.to_str().ok())
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .map(str::to_owned)
        .or_else(|| cookie_value(headers, "rwv-relay-ticket"))
}

fn remote_ticket_allows_session(state: &AppState, headers: &HeaderMap, group: &str) -> bool {
    if !state.authorization_enabled {
        return true;
    }
    let (Some(ticket), Some(secret)) = (
        remote_ticket_from_headers(headers),
        state.ticket_secret.as_deref(),
    ) else {
        return false;
    };
    read_remote_ticket(&ticket, secret)
        .is_some_and(|payload| payload.groups.iter().any(|allowed| allowed == group))
}

async fn browser_call_allowed(
    state: &AppState,
    metadata: &tonic::metadata::MetadataMap,
    session: &Session,
    owner_token: Option<&str>,
    client_id: Option<&str>,
    client_key: Option<&str>,
) -> bool {
    if !state.authorization_enabled {
        return true;
    }
    if let Some(owner_token) = owner_token {
        let expected = session.owner_token.read().await;
        if secret_matches(&expected, owner_token) {
            return true;
        }
    }
    if let Some(cookie) = cookie_value_from_metadata(metadata, &format!("rbwv-owner-{}", session.id)) {
        let expected = session.owner_token.read().await;
        if secret_matches(&expected, &cookie) {
            return true;
        }
    }
    if let (Some(client_id), Some(client_key)) = (client_id, client_key) {
        let owner_id = session.owner_client_id.read().await.clone();
        if owner_id == client_id
            && session
                .clients
                .lock()
                .await
                .get(client_id)
                .is_some_and(|client| client.key == client_key)
        {
            return true;
        }
    }
    let Some(ticket) = remote_ticket_from_metadata(metadata) else {
        return false;
    };
    let Some(payload) = state
        .ticket_secret
        .as_deref()
        .and_then(|secret| read_remote_ticket(&ticket, secret))
    else {
        return false;
    };
    payload.groups.iter().any(|group| group == &session.group)
}

fn remote_ticket_is_authenticated(state: &AppState, headers: &HeaderMap) -> bool {
    if !state.authorization_enabled {
        return true;
    }
    let (Some(ticket), Some(secret)) = (
        remote_ticket_from_headers(headers),
        state.ticket_secret.as_deref(),
    ) else {
        return false;
    };
    read_remote_ticket(&ticket, secret).is_some()
}

fn ticket_challenge(state: &AppState, headers: &HeaderMap, return_url: &str) -> Response<Body> {
    let Some(login_url) = state
        .ticket_login_url
        .as_deref()
        .filter(|url| !url.is_empty())
    else {
        return text_response(StatusCode::UNAUTHORIZED, "Sign in to continue.");
    };
    let scheme = headers
        .get("x-forwarded-proto")
        .and_then(|value| value.to_str().ok())
        .unwrap_or("http");
    let host = headers
        .get("x-forwarded-host")
        .or_else(|| headers.get(header::HOST))
        .and_then(|value| value.to_str().ok());
    let original = host.map_or_else(
        || return_url.to_owned(),
        |host| format!("{scheme}://{host}{return_url}"),
    );
    let encoded = url::form_urlencoded::byte_serialize(original.as_bytes()).collect::<String>();
    let separator = if login_url.contains('?') { '&' } else { '?' };
    redirect(&format!("{login_url}{separator}returnUrl={encoded}"))
}

fn session_access_denied(
    state: &AppState,
    headers: &HeaderMap,
    return_url: &str,
) -> Response<Body> {
    if remote_ticket_is_authenticated(state, headers) {
        text_response(
            StatusCode::FORBIDDEN,
            "You do not have access to this session.",
        )
    } else {
        ticket_challenge(state, headers, return_url)
    }
}

async fn authorize_agent_enrollment(
    state: &AppState,
    key: &str,
    machine_id: &str,
    agent_token: &str,
) -> Result<(String, Option<String>), Status> {
    let (Some(authority), Some(secret)) = (&state.ticket_authority, &state.ticket_secret) else {
        return Err(Status::failed_precondition(
            "RemoteTicket authorization is not configured",
        ));
    };
    let response = state
        .http_client
        .post(format!(
            "{}/api/relay/agents/authorize",
            authority.trim_end_matches('/')
        ))
        .header("X-Relay-Secret", secret)
        .json(&TicketAuthorizeRequest {
            enrollment_key: Some(key),
            ticket: None,
            agent_id: Some(machine_id),
            agent_token: Some(agent_token),
        })
        .send()
        .await
        .map_err(|_| Status::unavailable("The relay authority could not be reached."))?;
    if !response.status().is_success() {
        return Err(Status::permission_denied(
            "The relay authority could not be reached.",
        ));
    }
    let result: TicketAuthorizeResponse = response
        .json()
        .await
        .map_err(|_| Status::unavailable("The relay authority could not be reached."))?;
    if !result.accepted {
        return Err(Status::permission_denied(
            result
                .denial_reason
                .as_deref()
                .unwrap_or("The enrollment key was not accepted"),
        ));
    }
    Ok((result.group, result.issued_agent_token))
}

fn has_valid_admin_key(state: &AppState, supplied: Option<&str>) -> bool {
    state
        .admin_key
        .as_deref()
        .zip(supplied)
        .is_some_and(|(expected, supplied)| {
            constant_time_eq(expected.as_bytes(), supplied.as_bytes())
        })
}

async fn authorize_agent_admin(
    state: &AppState,
    metadata: &tonic::metadata::MetadataMap,
    mutation: bool,
) -> Result<AgentAdminAccess, Status> {
    let valid = has_valid_admin_key(
        state,
        metadata
            .get("x-admin-key")
            .and_then(|value| value.to_str().ok()),
    );
    if state.authorization_enabled {
        if valid {
            return Ok(AgentAdminAccess {
                admin_key_valid: true,
                group_scope: None,
                user_name: None,
            });
        }
        let ticket = remote_ticket_from_metadata(metadata);
        let Some(ticket) = ticket else {
            return Err(Status::unauthenticated("Sign in to continue."));
        };
        let (Some(authority), Some(secret)) = (&state.ticket_authority, &state.ticket_secret)
        else {
            return Err(Status::failed_precondition(
                "RemoteTicket authorization is not configured",
            ));
        };
        let response = state
            .http_client
            .post(format!(
                "{}/api/relay/agents/authorize",
                authority.trim_end_matches('/')
            ))
            .header("X-Relay-Secret", secret)
            .json(&TicketAuthorizeRequest {
                enrollment_key: None,
                ticket: Some(&ticket),
                agent_id: None,
                agent_token: None,
            })
            .send()
            .await
            .map_err(|_| Status::unavailable("The relay authority could not be reached."))?;
        if !response.status().is_success() {
            return Err(Status::permission_denied(
                "The relay authority could not be reached.",
            ));
        }
        let result: TicketAuthorizeResponse = response
            .json()
            .await
            .map_err(|_| Status::unavailable("The relay authority could not be reached."))?;
        if !result.accepted {
            return Err(Status::permission_denied(
                result.denial_reason.as_deref().unwrap_or("Access denied"),
            ));
        }
        let unattended = result.unattended_authorized.unwrap_or_else(|| {
            result.role.as_deref().is_none_or(|role| {
                ["owner", "tech", "admin", "operator"]
                    .iter()
                    .any(|allowed| role.eq_ignore_ascii_case(allowed))
            })
        });
        let privileged_role = result.role.as_deref().is_some_and(|role| {
            role.eq_ignore_ascii_case("service") || role.eq_ignore_ascii_case("admin")
        });
        if mutation && !unattended && !privileged_role {
            if !result.group.is_empty() || state.admin_key.is_some() {
                return Err(Status::permission_denied("Admin key required"));
            }
        }
        let user_name = read_remote_ticket(&ticket, secret)
            .map(|payload| payload.name.trim().to_owned())
            .filter(|name| !name.is_empty());
        return Ok(AgentAdminAccess {
            admin_key_valid: unattended,
            group_scope: (!result.group.is_empty()).then_some(result.group),
            user_name,
        });
    }
    if mutation && state.admin_key.is_some() && !valid {
        return Err(Status::permission_denied("Admin key required"));
    }
    Ok(AgentAdminAccess {
        admin_key_valid: valid,
        ..Default::default()
    })
}

fn cookie_value_from_string(cookie_header: &str, name: &str) -> Option<String> {
    cookie_header.split(';').find_map(|pair| {
        let (key, value) = pair.trim().split_once('=')?;
        key.eq_ignore_ascii_case(name)
            .then(|| value.trim().to_owned())
    })
}

fn cookie_value_from_metadata(
    metadata: &tonic::metadata::MetadataMap,
    name: &str,
) -> Option<String> {
    metadata
        .get_all("cookie")
        .iter()
        .filter_map(|value| value.to_str().ok())
        .find_map(|cookies| cookie_value_from_string(cookies, name))
}

fn remote_ticket_from_metadata(metadata: &tonic::metadata::MetadataMap) -> Option<String> {
    metadata
        .get("x-relay-ticket")
        .and_then(|value| value.to_str().ok())
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .map(str::to_owned)
        .or_else(|| cookie_value_from_metadata(metadata, "rwv-relay-ticket"))
}

async fn agent_list_snapshot(state: &AppState, group_scope: Option<&str>) -> agent::AgentList {
    let agents = state.agents.read().await;
    let mut agents = agents
        .values()
        .filter(|record| {
            group_scope.is_none_or(|group| record.info.group.eq_ignore_ascii_case(group))
        })
        .map(|record| record.info.clone())
        .collect::<Vec<_>>();
    agents.sort_by(|left, right| {
        right
            .online
            .cmp(&left.online)
            .then_with(|| {
                left.machine_name
                    .to_lowercase()
                    .cmp(&right.machine_name.to_lowercase())
            })
            .then_with(|| {
                left.machine_id
                    .to_lowercase()
                    .cmp(&right.machine_id.to_lowercase())
            })
    });
    agent::AgentList { agents }
}

/// The computer with this id, when the caller may see it.
async fn find_agent(
    state: &AppState,
    machine_id: &str,
    group_scope: Option<&str>,
) -> Result<(agent::AgentInfo, mpsc::Sender<agent::HubCommand>), &'static str> {
    if machine_id.trim().is_empty() {
        return Err(NO_AGENT_ERROR);
    }
    state
        .agents
        .read()
        .await
        .get(machine_id)
        .filter(|record| {
            group_scope.is_none_or(|group| record.info.group.eq_ignore_ascii_case(group))
        })
        .map(|record| (record.info.clone(), record.commands.clone()))
        .ok_or(UNKNOWN_AGENT_ERROR)
}

#[tonic::async_trait]
impl agent::agent_admin_server::AgentAdmin for AgentAdminService {
    type WatchAgentsStream = AgentListOutbound;
    type WatchLaunchStream = LaunchOutbound;
    type WatchUpdateRpcdStream = UpdateOutbound;
    type WatchUninstallRpcdStream = UninstallOutbound;
    type WatchMetricsStream = MetricsOutbound;
    type WatchAlertsStream = AlertsOutbound;
    type WatchActionsStream = ActionsOutbound;

    async fn get_agents(
        &self,
        request: Request<()>,
    ) -> Result<GrpcResponse<agent::AgentList>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), false).await?;
        Ok(GrpcResponse::new(
            agent_list_snapshot(&self.state, access.group_scope.as_deref()).await,
        ))
    }

    async fn watch_agents(
        &self,
        request: Request<()>,
    ) -> Result<GrpcResponse<Self::WatchAgentsStream>, Status> {
        let metadata = request.metadata().clone();
        let access = authorize_agent_admin(&self.state, &metadata, false).await?;
        let mut events = self.state.agent_events.subscribe();
        let state = self.state.clone();
        let group_scope = access.group_scope;
        let (tx, rx) = mpsc::channel(4);
        tokio::spawn(async move {
            let mut interval = tokio::time::interval(Duration::from_secs(15));
            if tx
                .send(Ok(agent_list_snapshot(&state, group_scope.as_deref()).await))
                .await
                .is_err()
            {
                return;
            }
            interval.tick().await;
            loop {
                tokio::select! {
                    _ = tx.closed() => break,
                    _ = interval.tick() => {
                        if state.authorization_enabled
                            && authorize_agent_admin(&state, &metadata, false).await.is_err()
                        {
                            let _ = tx.send(Err(Status::unauthenticated("Sign in to continue."))).await;
                            break;
                        }
                    },
                    event = events.recv() => match event {
                        Ok(()) | Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => {},
                        Err(tokio::sync::broadcast::error::RecvError::Closed) => break,
                    }
                }
                if tx
                    .send(Ok(agent_list_snapshot(&state, group_scope.as_deref()).await))
                    .await
                    .is_err()
                {
                    break;
                }
            }
        });
        Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx))))
    }

    async fn start_session(
        &self,
        request: Request<agent::StartSessionRequest>,
    ) -> Result<GrpcResponse<agent::StartSessionResponse>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let caller = actions::Caller::new(&self.state, request.metadata(), &access);
        let admin_key_valid = access.admin_key_valid;
        let request = request.into_inner();
        let refuse = |error: &str| {
            Ok(GrpcResponse::new(agent::StartSessionResponse {
                error: error.into(),
                ..Default::default()
            }))
        };
        let (info, commands) = match find_agent(
            &self.state,
            &request.machine_id,
            access.group_scope.as_deref(),
        )
        .await
        {
            Ok(found) => found,
            Err(error) => return refuse(error),
        };
        if !info.online {
            return refuse(OFFLINE_ERROR);
        }
        if info.session_running {
            return refuse("A session is already running");
        }
        let Some(base_url) = self.state.public_base_url.clone() else {
            return Err(Status::failed_precondition(
                "PUBLIC_BASE_URL must be configured to start an agent session",
            ));
        };
        let require_consent = !admin_key_valid || !request.unattended || info.consent_ceiling != 1;
        let request_id = Uuid::new_v4().to_string();
        let session_id = Uuid::new_v4().to_string();
        let mut conditions = request.conditions;
        if let Some(value) = conditions.as_mut() {
            value.min_idle_minutes = value.min_idle_minutes.clamp(0, 240);
            value.window_start_minute = value.window_start_minute.clamp(0, 1439);
            value.window_end_minute = value.window_end_minute.clamp(0, 1439);
            if !value.require_ac_power
                && value.min_idle_minutes == 0
                && value.window_start_minute == value.window_end_minute
            {
                conditions = None;
            }
        }
        let hidden = request.hidden && !require_consent;
        let requester = caller.requester(&request.requester);
        let launch = agent::LaunchCommand {
            request_id: request_id.clone(),
            session_id: session_id.clone(),
            server_url: base_url.clone(),
            requester: requester.clone(),
            require_consent,
            group: info.group.clone(),
            hidden,
            conditions: if hidden { conditions } else { None },
        };
        {
            let mut launches = self.state.launches.lock().await;
            let already_starting = launches.values().any(|launch| {
                launch.machine_id.eq_ignore_ascii_case(&request.machine_id)
                    && !launch_watch_terminal(launch.progress.stage)
                    && SystemTime::now()
                        .duration_since(launch.updated)
                        .unwrap_or_default()
                        < Duration::from_secs(180)
            });
            if already_starting {
                return refuse("A start is already in progress for that computer");
            }
            launches.insert(
                &request_id,
                AgentLaunch {
                    machine_id: info.machine_id,
                    progress: agent::LaunchProgress {
                        request_id: request_id.clone(),
                        stage: agent::LaunchStage::StageQueued as i32,
                        detail: "Sent to the computer".into(),
                        session_id: session_id.clone(),
                        percent: 0,
                    },
                    updated: SystemTime::now(),
                    started_by: caller.user_id.clone(),
                    requester: requester.clone(),
                },
            );
        }
        if !caller.user_id.is_empty() {
            let mut controllers = self.state.session_controllers.lock().await;
            let now = Instant::now();
            controllers.retain(|_, (at, _)| now.duration_since(*at) < Duration::from_secs(600));
            controllers.insert(session_id.clone(), (now, caller.user_id.clone()));
        }
        self.state.launch_events.send(()).ok();
        if commands
            .send(agent::HubCommand {
                body: Some(agent::hub_command::Body::Launch(launch)),
            })
            .await
            .is_err()
        {
            self.state.launches.lock().await.remove(&request_id);
            return refuse(OFFLINE_ERROR);
        }
        let detail = if require_consent {
            "Asked the person at the PC"
        } else {
            "Unattended"
        };
        actions::record(
            &self.state,
            &request.machine_id,
            actions::SESSION_STARTED,
            &caller.user_id,
            &requester,
            detail,
            "",
        )
        .await;
        Ok(GrpcResponse::new(agent::StartSessionResponse {
            accepted: true,
            request_id,
            session_id: session_id.clone(),
            app_url: format!("{base_url}/mirror/{session_id}"),
            error: String::new(),
        }))
    }

    async fn watch_launch(
        &self,
        request: Request<agent::WatchLaunchRequest>,
    ) -> Result<GrpcResponse<Self::WatchLaunchStream>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), false).await?;
        let request_id = request.into_inner().request_id;
        let mut events = self.state.launch_events.subscribe();
        let (machine_id, initial) = self
            .state
            .launches
            .lock()
            .await
            .get(&request_id)
            .map(|launch| (launch.machine_id.clone(), launch.progress.clone()))
            .ok_or_else(|| Status::not_found(UNKNOWN_LAUNCH_ERROR))?;
        find_agent(&self.state, &machine_id, access.group_scope.as_deref())
            .await
            .map_err(|_| Status::not_found(UNKNOWN_LAUNCH_ERROR))?;
        let (tx, rx) = mpsc::channel(8);
        let state = self.state.clone();
        tokio::spawn(async move {
            if tx.send(Ok(initial.clone())).await.is_err() || launch_watch_terminal(initial.stage) {
                return;
            }
            loop {
                tokio::select! {
                    _ = tx.closed() => break,
                    event = events.recv() => match event {
                        Ok(()) | Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => {},
                        Err(tokio::sync::broadcast::error::RecvError::Closed) => break,
                    }
                }
                let Some(progress) = state
                    .launches
                    .lock()
                    .await
                    .get(&request_id)
                    .map(|launch| launch.progress.clone())
                else {
                    break;
                };
                if tx.send(Ok(progress.clone())).await.is_err()
                    || launch_watch_terminal(progress.stage)
                {
                    break;
                }
            }
        });
        Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx))))
    }

    async fn cancel_launch(
        &self,
        request: Request<agent::CancelCommand>,
    ) -> Result<GrpcResponse<()>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let caller = actions::Caller::new(&self.state, request.metadata(), &access);
        let request_id = request.into_inner().request_id;
        let (machine_id, stage) = self
            .state
            .launches
            .lock()
            .await
            .get(&request_id)
            .map(|launch| (launch.machine_id.clone(), launch.progress.stage))
            .ok_or_else(|| Status::not_found(UNKNOWN_LAUNCH_ERROR))?;
        let (_, command_tx) =
            find_agent(&self.state, &machine_id, access.group_scope.as_deref())
                .await
                .map_err(|_| Status::not_found(UNKNOWN_LAUNCH_ERROR))?;
        if launch_is_final(stage) {
            return Ok(GrpcResponse::new(()));
        }
        if command_tx
            .send(agent::HubCommand {
                body: Some(agent::hub_command::Body::Cancel(agent::CancelCommand {
                    request_id,
                })),
            })
            .await
            .is_err()
        {
            return Err(Status::failed_precondition("That computer is offline"));
        }
        actions::record(
            &self.state,
            &machine_id,
            actions::SESSION_START_CANCELLED,
            &caller.user_id,
            &caller.requester(""),
            "",
            "",
        )
        .await;
        Ok(GrpcResponse::new(()))
    }

    async fn end_session(
        &self,
        request: Request<agent::EndSessionRequest>,
    ) -> Result<GrpcResponse<agent::EndSessionResponse>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let caller = actions::Caller::new(&self.state, request.metadata(), &access);
        let request = request.into_inner();
        let machine_id = request.machine_id;
        let Ok((info, command_tx)) =
            find_agent(&self.state, &machine_id, access.group_scope.as_deref()).await
        else {
            return Ok(GrpcResponse::new(agent::EndSessionResponse {
                outcome: agent::EndSessionOutcome::EndSessionNotFound as i32,
                ..Default::default()
            }));
        };
        let launches = self.state.launches.lock().await;
        let launch = launches
            .values()
            .filter(|launch| {
                launch.machine_id.eq_ignore_ascii_case(&machine_id)
                    && !launch_is_final(launch.progress.stage)
            })
            .max_by_key(|launch| launch.updated)
            .map(|launch| launch.progress.clone());
        let Some(launch) = launch else {
            return Ok(GrpcResponse::new(agent::EndSessionResponse {
                outcome: if info.session_running { 3 } else { 2 },
                ..Default::default()
            }));
        };
        if !info.online {
            return Ok(GrpcResponse::new(agent::EndSessionResponse {
                outcome: 4,
                request_id: launch.request_id,
                ..Default::default()
            }));
        }
        let request_id = launch.request_id.clone();
        let session_id = launch.session_id.clone();
        drop(launches);
        if !session_id.is_empty() {
            shutdown_session(&self.state, &session_id).await;
        }
        command_tx
            .send(agent::HubCommand {
                body: Some(agent::hub_command::Body::Cancel(agent::CancelCommand {
                    request_id: request_id.clone(),
                })),
            })
            .await
            .map_err(|_| Status::failed_precondition("That computer is offline"))?;
        actions::record(
            &self.state,
            &machine_id,
            actions::SESSION_ENDED,
            &caller.user_id,
            &caller.requester(&request.requester),
            "",
            "",
        )
        .await;
        Ok(GrpcResponse::new(agent::EndSessionResponse {
            outcome: 1,
            request_id,
            ..Default::default()
        }))
    }

    async fn publish_release(
        &self,
        request: Request<agent::ReleaseAvailableCommand>,
    ) -> Result<GrpcResponse<()>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), false).await?;
        let key_valid = access.admin_key_valid;
        let request = request.into_inner();
        if access.group_scope.is_some() {
            return Err(Status::permission_denied(
                "Global admin access is required to publish releases.",
            ));
        }
        if self.state.admin_key.is_some() && !key_valid {
            return Err(Status::permission_denied("Admin key required"));
        }
        if request.stable_version.trim().is_empty() && request.prerelease_version.trim().is_empty()
        {
            return Ok(GrpcResponse::new(()));
        }
        let latest = {
            let mut latest = self.state.latest_release.write().await;
            *latest = Some(agent::ReleaseAvailableCommand {
                stable_version: if request.stable_version.trim().is_empty() {
                    latest
                        .as_ref()
                        .map(|v| v.stable_version.clone())
                        .unwrap_or_default()
                } else {
                    request.stable_version.trim().into()
                },
                prerelease_version: if request.prerelease_version.trim().is_empty() {
                    latest
                        .as_ref()
                        .map(|v| v.prerelease_version.clone())
                        .unwrap_or_default()
                } else {
                    request.prerelease_version.trim().into()
                },
            });
            latest.clone().unwrap()
        };
        let command_senders = self
            .state
            .agents
            .read()
            .await
            .values()
            .filter(|record| record.info.online)
            .map(|record| record.commands.clone())
            .collect::<Vec<_>>();
        for commands in command_senders {
            let _ = commands
                .send(agent::HubCommand {
                    body: Some(agent::hub_command::Body::ReleaseAvailable(latest.clone())),
                })
                .await;
        }
        Ok(GrpcResponse::new(()))
    }

    async fn update_rpcd(
        &self,
        request: Request<agent::UpdateRpcdAdminRequest>,
    ) -> Result<GrpcResponse<agent::UpdateRpcdProgress>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let caller = actions::Caller::new(&self.state, request.metadata(), &access);
        let admin_key_valid = access.admin_key_valid;
        if self.state.admin_key.is_none() && !(self.state.authorization_enabled && admin_key_valid)
        {
            return Err(Status::permission_denied(
                "RPCD updates need an admin key. Set AGENT_ADMIN_KEY on the relay, or sign in through a shop.",
            ));
        }
        if !admin_key_valid {
            return Err(Status::permission_denied("Admin key required"));
        }
        let request = request.into_inner();
        let (info, command_tx) = find_agent(
            &self.state,
            &request.machine_id,
            access.group_scope.as_deref(),
        )
        .await
        .map_err(Status::not_found)?;
        if !info.online {
            return Err(Status::failed_precondition(OFFLINE_ERROR));
        }
        let machine_id = info.machine_id;
        let machine_name = info.machine_name;
        let request_id = Uuid::new_v4().to_string();
        let (ack_tx, ack_rx) = oneshot::channel();
        {
            let mut updates = self.state.update_state.lock().await;
            // A caller that gave up has dropped its receiver, so it no longer counts as waiting.
            if updates
                .pending
                .get(&machine_id)
                .is_some_and(|pending| !pending.sender.is_closed())
            {
                return Ok(GrpcResponse::new(agent::UpdateRpcdProgress {
                    stage: "refused".into(),
                    terminal: true,
                    detail: "An RPCD update is already in progress.".into(),
                    error: "An RPCD update is already in progress.".into(),
                    ..Default::default()
                }));
            }
            let ignore_request_id = updates.latest_by_machine.get(&machine_id).cloned();
            updates.pending.insert(
                &machine_id,
                PendingUpdateAck {
                    request_id: request_id.clone(),
                    ignore_request_id,
                    sender: ack_tx,
                },
            );
        }
        let command = agent::HubCommand {
            body: Some(agent::hub_command::Body::UpdateRpcd(
                agent::UpdateRpcdCommand {
                    request_id: request_id.clone(),
                    channel: request.channel.trim().into(),
                    version: request.version.trim().into(),
                    approved: request.approved,
                    approved_by: request.approved_by.trim().into(),
                },
            )),
        };
        if command_tx.try_send(command).is_err() {
            self.state
                .update_state
                .lock()
                .await
                .remove_pending_if(&machine_id, &request_id);
            return Err(Status::failed_precondition("That computer is offline"));
        }
        match tokio::time::timeout(AGENT_ACK_TIMEOUT, ack_rx).await {
            Ok(Ok(progress)) => {
                let detail = actions::install_detail(
                    &[&request.channel, &request.version],
                    " ",
                    &progress.stage,
                );
                actions::record(
                    &self.state,
                    &machine_id,
                    actions::UPDATE_REQUESTED,
                    &caller.user_id,
                    &caller.requester(""),
                    &detail,
                    &request.approved_by,
                )
                .await;
                Ok(GrpcResponse::new(progress))
            }
            Ok(Err(_)) | Err(_) => {
                self.state
                    .update_state
                    .lock()
                    .await
                    .remove_pending_if(&machine_id, &request_id);
                tracing::warn!(machine_id = %machine_id, machine_name = %machine_name, "RPCD update command was not acknowledged");
                Err(Status::failed_precondition(
                    agent::UpdateRpcdProgress::TOO_OLD_ERROR,
                ))
            }
        }
    }
    async fn watch_update_rpcd(
        &self,
        request: Request<agent::UpdateRpcdWatchRequest>,
    ) -> Result<GrpcResponse<Self::WatchUpdateRpcdStream>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        if self.state.admin_key.is_none()
            && !(self.state.authorization_enabled && access.admin_key_valid)
        {
            return Err(Status::permission_denied(
                "RPCD updates need an admin key. Set AGENT_ADMIN_KEY on the relay, or sign in through a shop.",
            ));
        }
        if !access.admin_key_valid {
            return Err(Status::permission_denied("Admin key required"));
        }
        let request = request.into_inner();
        let requested_id = request.request_id.trim().to_owned();
        let (info, command_tx) = find_agent(
            &self.state,
            &request.machine_id,
            access.group_scope.as_deref(),
        )
        .await
        .map_err(Status::not_found)?;
        let watch = {
            let updates = self.state.update_state.lock().await;
            if updates
                .updates
                .get(&requested_id)
                .is_some_and(|entry| !entry.machine_id.eq_ignore_ascii_case(&info.machine_id))
            {
                return Err(Status::not_found(UNKNOWN_AGENT_ERROR));
            }
            ProgressWatch {
                initial: updates.stored(&info.machine_id, &requested_id).cloned(),
                events: self.state.update_events.subscribe(),
                machine_id: info.machine_id,
                request_id: requested_id.clone(),
            }
        };
        if !info.online && watch.initial.is_none() {
            return Err(Status::failed_precondition(OFFLINE_ERROR));
        }
        if info.online {
            let _ = command_tx.try_send(agent::HubCommand {
                body: Some(agent::hub_command::Body::UpdateRpcdStatus(
                    agent::UpdateRpcdStatusCommand {
                        request_id: requested_id,
                    },
                )),
            });
        }
        let (tx, rx) = mpsc::channel(16);
        tokio::spawn(watch.run(self.state.clone(), tx, AGENT_ACK_TIMEOUT));
        Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx))))
    }

    async fn cancel_update_rpcd(
        &self,
        request: Request<agent::UpdateRpcdWatchRequest>,
    ) -> Result<GrpcResponse<agent::CancelUpdateRpcdResponse>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let caller = actions::Caller::new(&self.state, request.metadata(), &access);
        let request = request.into_inner();
        let response = try_send_agent_command(
            &self.state,
            &request.machine_id,
            access.group_scope.as_deref(),
            agent::HubCommand {
                body: Some(agent::hub_command::Body::CancelUpdateRpcd(
                    agent::CancelUpdateRpcdCommand {
                        request_id: request.request_id.trim().into(),
                    },
                )),
            },
        )
        .await;
        if response.sent {
            actions::record(
                &self.state,
                &request.machine_id,
                actions::UPDATE_CANCELLED,
                &caller.user_id,
                &caller.requester(""),
                "",
                "",
            )
            .await;
        }
        Ok(GrpcResponse::new(agent::CancelUpdateRpcdResponse {
            sent: response.sent,
            error: response.error,
        }))
    }

    async fn uninstall_rpcd(
        &self,
        request: Request<agent::UninstallRpcdAdminRequest>,
    ) -> Result<GrpcResponse<agent::UninstallRpcdProgress>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let caller = actions::Caller::new(&self.state, request.metadata(), &access);
        let admin_key_valid = access.admin_key_valid;
        if self.state.admin_key.is_none() && !(self.state.authorization_enabled && admin_key_valid)
        {
            return Err(Status::permission_denied(
                "RPCD uninstalls need an admin key. Set AGENT_ADMIN_KEY on the relay, or sign in through a shop.",
            ));
        }
        if !admin_key_valid {
            return Err(Status::permission_denied("Admin key required"));
        }
        let request = request.into_inner();
        let (info, command_tx) = find_agent(
            &self.state,
            &request.machine_id,
            access.group_scope.as_deref(),
        )
        .await
        .map_err(Status::not_found)?;
        if !info.online {
            return Err(Status::failed_precondition(OFFLINE_ERROR));
        }
        let machine_id = info.machine_id;
        let machine_name = info.machine_name;
        let request_id = Uuid::new_v4().to_string();
        let (ack_tx, ack_rx) = oneshot::channel();
        {
            let mut uninstalls = self.state.uninstall_state.lock().await;
            // A caller that gave up has dropped its receiver, so it no longer counts as waiting.
            if uninstalls
                .pending
                .get(&machine_id)
                .is_some_and(|pending| !pending.sender.is_closed())
            {
                return Ok(GrpcResponse::new(agent::UninstallRpcdProgress {
                    stage: "refused".into(),
                    terminal: true,
                    detail: "An RPCD uninstall is already in progress.".into(),
                    error: "An RPCD uninstall is already in progress.".into(),
                    remove_app: request.remove_app,
                    remove_agent: request.remove_agent,
                    remove_saved_state: request.remove_saved_state,
                    ..Default::default()
                }));
            }
            let ignore_request_id = uninstalls.latest_by_machine.get(&machine_id).cloned();
            uninstalls.pending.insert(
                &machine_id,
                PendingUninstallAck {
                    request_id: request_id.clone(),
                    ignore_request_id,
                    sender: ack_tx,
                },
            );
        }
        let command = agent::HubCommand {
            body: Some(agent::hub_command::Body::UninstallRpcd(
                agent::UninstallRpcdCommand {
                    request_id: request_id.clone(),
                    remove_app: request.remove_app,
                    remove_agent: request.remove_agent,
                    remove_saved_state: request.remove_saved_state,
                    approved: request.approved,
                    approved_by: request.approved_by.trim().into(),
                },
            )),
        };
        if command_tx.try_send(command).is_err() {
            self.state
                .uninstall_state
                .lock()
                .await
                .remove_pending_if(&machine_id, &request_id);
            return Err(Status::failed_precondition("That computer is offline"));
        }
        match tokio::time::timeout(AGENT_ACK_TIMEOUT, ack_rx).await {
            Ok(Ok(progress)) => {
                let part = |chosen: bool, name: &'static str| if chosen { name } else { "" };
                let detail = actions::install_detail(
                    &[
                        part(request.remove_app, "app"),
                        part(request.remove_agent, "agent"),
                        part(request.remove_saved_state, "saved state"),
                    ],
                    ", ",
                    &progress.stage,
                );
                actions::record(
                    &self.state,
                    &machine_id,
                    actions::UNINSTALL_REQUESTED,
                    &caller.user_id,
                    &caller.requester(""),
                    &detail,
                    &request.approved_by,
                )
                .await;
                Ok(GrpcResponse::new(progress))
            }
            Ok(Err(_)) | Err(_) => {
                self.state
                    .uninstall_state
                    .lock()
                    .await
                    .remove_pending_if(&machine_id, &request_id);
                tracing::warn!(machine_id = %machine_id, machine_name = %machine_name, "RPCD uninstall command was not acknowledged");
                Err(Status::failed_precondition(
                    agent::UninstallRpcdProgress::TOO_OLD_ERROR,
                ))
            }
        }
    }

    async fn watch_uninstall_rpcd(
        &self,
        request: Request<agent::UninstallRpcdWatchRequest>,
    ) -> Result<GrpcResponse<Self::WatchUninstallRpcdStream>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        if self.state.admin_key.is_none()
            && !(self.state.authorization_enabled && access.admin_key_valid)
        {
            return Err(Status::permission_denied(
                "RPCD uninstalls need an admin key. Set AGENT_ADMIN_KEY on the relay, or sign in through a shop.",
            ));
        }
        if !access.admin_key_valid {
            return Err(Status::permission_denied("Admin key required"));
        }
        let request = request.into_inner();
        let requested_id = request.request_id.trim().to_owned();
        let (info, command_tx) = find_agent(
            &self.state,
            &request.machine_id,
            access.group_scope.as_deref(),
        )
        .await
        .map_err(Status::not_found)?;
        let watch = {
            let uninstalls = self.state.uninstall_state.lock().await;
            if uninstalls
                .uninstalls
                .get(&requested_id)
                .is_some_and(|entry| !entry.machine_id.eq_ignore_ascii_case(&info.machine_id))
            {
                return Err(Status::not_found(UNKNOWN_AGENT_ERROR));
            }
            ProgressWatch {
                initial: uninstalls.stored(&info.machine_id, &requested_id).cloned(),
                events: self.state.uninstall_events.subscribe(),
                machine_id: info.machine_id,
                request_id: requested_id.clone(),
            }
        };
        if !info.online && watch.initial.is_none() {
            return Err(Status::failed_precondition(OFFLINE_ERROR));
        }
        if info.online {
            let _ = command_tx.try_send(agent::HubCommand {
                body: Some(agent::hub_command::Body::UninstallRpcdStatus(
                    agent::UninstallRpcdStatusCommand {
                        request_id: requested_id,
                    },
                )),
            });
        }
        let (tx, rx) = mpsc::channel(16);
        tokio::spawn(watch.run(self.state.clone(), tx, AGENT_ACK_TIMEOUT));
        Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx))))
    }

    async fn cancel_uninstall_rpcd(
        &self,
        request: Request<agent::UninstallRpcdWatchRequest>,
    ) -> Result<GrpcResponse<agent::CancelUninstallRpcdResponse>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let caller = actions::Caller::new(&self.state, request.metadata(), &access);
        let request = request.into_inner();
        let response = try_send_agent_command(
            &self.state,
            &request.machine_id,
            access.group_scope.as_deref(),
            agent::HubCommand {
                body: Some(agent::hub_command::Body::CancelUninstallRpcd(
                    agent::CancelUninstallRpcdCommand {
                        request_id: request.request_id.trim().into(),
                    },
                )),
            },
        )
        .await;
        if response.sent {
            actions::record(
                &self.state,
                &request.machine_id,
                actions::UNINSTALL_CANCELLED,
                &caller.user_id,
                &caller.requester(""),
                "",
                "",
            )
            .await;
        }
        Ok(GrpcResponse::new(agent::CancelUninstallRpcdResponse {
            sent: response.sent,
            error: response.error,
        }))
    }
    async fn watch_metrics(
        &self,
        request: Request<()>,
    ) -> Result<GrpcResponse<Self::WatchMetricsStream>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let group_scope = access.group_scope;
        let mut events = self.state.metrics_events.subscribe();
        let (tx, rx) = mpsc::channel(32);
        tokio::spawn(async move {
            loop {
                tokio::select! {
                    _ = tx.closed() => break,
                    event = events.recv() => match event {
                        Ok(upload) if group_scope.as_deref().is_none_or(|group| upload.group.eq_ignore_ascii_case(group)) => if tx.send(Ok(upload)).await.is_err() { break; },
                        Ok(_) => {},
                        Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => continue,
                        Err(tokio::sync::broadcast::error::RecvError::Closed) => break,
                    }
                }
            }
        });
        Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx))))
    }
    async fn ack_metrics(
        &self,
        request: Request<agent::MetricsAckRequest>,
    ) -> Result<GrpcResponse<()>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let request = request.into_inner();
        if request.through_seq > 0 {
            let command = agent::HubCommand {
                body: Some(agent::hub_command::Body::MetricsAck(
                    agent::MetricsAckCommand {
                        through_seq: request.through_seq,
                    },
                )),
            };
            try_send_agent_command(&self.state, &request.machine_id, access.group_scope.as_deref(), command).await;
        }
        Ok(GrpcResponse::new(()))
    }
    async fn set_metrics_schedule(
        &self,
        request: Request<agent::MetricsScheduleRequest>,
    ) -> Result<GrpcResponse<agent::MetricsCommandResponse>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let request = request.into_inner();
        let Some(mut schedule) = request.schedule else {
            return Err(Status::invalid_argument("schedule is required"));
        };
        if schedule.revision <= 0 {
            return Ok(GrpcResponse::new(agent::MetricsCommandResponse {
                sent: false,
                error: "revision must be positive".into(),
            }));
        }
        schedule.check_ids = clean_names(schedule.check_ids, 16);
        let response = try_send_agent_command(
            &self.state,
            &request.machine_id,
            access.group_scope.as_deref(),
            agent::HubCommand {
                body: Some(agent::hub_command::Body::MetricsSchedule(schedule)),
            },
        )
        .await;
        Ok(GrpcResponse::new(response))
    }
    async fn collect_metrics(
        &self,
        request: Request<agent::CollectMetricsRequest>,
    ) -> Result<GrpcResponse<agent::MetricsCommandResponse>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let request = request.into_inner();
        let command = agent::HubCommand {
            body: Some(agent::hub_command::Body::CollectMetrics(
                agent::CollectMetricsCommand {
                    request_id: Uuid::new_v4().to_string(),
                },
            )),
        };
        Ok(GrpcResponse::new(
            try_send_agent_command(&self.state, &request.machine_id, access.group_scope.as_deref(), command).await,
        ))
    }
    async fn use_recording(
        &self,
        request: Request<agent::UseRecordingRequest>,
    ) -> Result<GrpcResponse<agent::MetricsCommandResponse>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let request = request.into_inner();
        let refuse = |error: &str| {
            Ok(GrpcResponse::new(agent::MetricsCommandResponse {
                error: error.into(),
                ..Default::default()
            }))
        };
        let url = request.download_url.trim();
        if !url.starts_with("https://") || url.len() <= "https://".len() || url.len() > 2048 {
            return refuse("download_url must be an https link");
        }
        let hash = request.sha256.trim().to_ascii_lowercase();
        if hash.len() != 64 || !hash.chars().all(|c| c.is_ascii_hexdigit()) {
            return refuse("sha256 must be 64 hex characters");
        }
        let name = request.name.trim();
        if name.is_empty()
            || name.len() > 100
            || name.trim_matches('.').is_empty()
            || !name
                .chars()
                .all(|c| c.is_ascii_alphanumeric() || c == '.' || c == '_' || c == '-')
        {
            return refuse("name must be 1-100 letters, digits, '.', '_' or '-'");
        }
        match find_agent(
            &self.state,
            &request.machine_id,
            access.group_scope.as_deref(),
        )
        .await
        {
            Ok((info, _)) if info.simulated => {}
            Ok(_) => return refuse("Not a simulated computer"),
            Err(error) => return refuse(error),
        }
        let command = agent::HubCommand {
            body: Some(agent::hub_command::Body::UseRecording(
                agent::UseRecordingCommand {
                    request_id: Uuid::new_v4().to_string(),
                    download_url: url.to_owned(),
                    sha256: hash,
                    name: name.to_owned(),
                },
            )),
        };
        Ok(GrpcResponse::new(
            try_send_agent_command(&self.state, &request.machine_id, access.group_scope.as_deref(), command).await,
        ))
    }

    async fn sync_shop_config(
        &self,
        request: Request<agent::SyncShopConfigRequest>,
    ) -> Result<GrpcResponse<agent::SyncShopConfigResponse>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let revision = request.into_inner().test_plan_revision;
        let command = agent::HubCommand {
            body: Some(agent::hub_command::Body::SyncShopConfig(
                agent::SyncShopConfigCommand {
                    test_plan_revision: revision,
                },
            )),
        };
        let group_scope = access.group_scope.as_deref();
        let agents = self.state.agents.read().await;
        let mut notified: i32 = 0;
        for record in agents.values() {
            if !record.info.online {
                continue;
            }
            if !group_scope.is_none_or(|group| record.info.group.eq_ignore_ascii_case(group)) {
                continue;
            }
            if record.commands.try_send(command.clone()).is_ok() {
                notified += 1;
            }
        }
        Ok(GrpcResponse::new(agent::SyncShopConfigResponse { notified }))
    }
    async fn watch_alerts(
        &self,
        request: Request<()>,
    ) -> Result<GrpcResponse<Self::WatchAlertsStream>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let group_scope = access.group_scope;
        let mut events = self.state.alert_events.subscribe();
        let (tx, rx) = mpsc::channel(32);
        tokio::spawn(async move {
            loop {
                tokio::select! {
                    _ = tx.closed() => break,
                    event = events.recv() => match event {
                        Ok(upload) if group_scope.as_deref().is_none_or(|group| upload.group.eq_ignore_ascii_case(group)) => if tx.send(Ok(upload)).await.is_err() { break; },
                        Ok(_) => {},
                        Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => continue,
                        Err(tokio::sync::broadcast::error::RecvError::Closed) => break,
                    }
                }
            }
        });
        Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx))))
    }
    async fn watch_actions(
        &self,
        request: Request<()>,
    ) -> Result<GrpcResponse<Self::WatchActionsStream>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        // Names who did what, which the admin site shows to a shop's owner only, so a shop's own ticket cannot read it here.
        if access.group_scope.is_some() {
            return Err(Status::permission_denied(
                "Technician actions are for the admin site only",
            ));
        }
        let actions = ReceiverStream::new(self.state.actions.subscribe());
        Ok(GrpcResponse::new(Box::pin(actions.map(Ok))))
    }
    async fn ack_alerts(
        &self,
        request: Request<agent::AlertsAckRequest>,
    ) -> Result<GrpcResponse<()>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let request = request.into_inner();
        if request.through_seq > 0 {
            let command = agent::HubCommand {
                body: Some(agent::hub_command::Body::AlertsAck(
                    agent::AlertsAckCommand {
                        through_seq: request.through_seq,
                    },
                )),
            };
            try_send_agent_command(&self.state, &request.machine_id, access.group_scope.as_deref(), command).await;
        }
        Ok(GrpcResponse::new(()))
    }
    async fn set_alert_settings(
        &self,
        request: Request<agent::AlertSettingsRequest>,
    ) -> Result<GrpcResponse<agent::MetricsCommandResponse>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let request = request.into_inner();
        let Some(mut settings) = request.settings else {
            return Err(Status::invalid_argument("settings is required"));
        };
        if settings.revision <= 0 {
            return Ok(GrpcResponse::new(agent::MetricsCommandResponse {
                sent: false,
                error: "revision must be positive".into(),
            }));
        }
        settings.disabled_kinds = clean_names(settings.disabled_kinds, 32);
        settings.low_disk_free_gb = finite_positive(settings.low_disk_free_gb);
        settings.low_disk_free_percent = finite_positive(settings.low_disk_free_percent);
        settings.memory_commit_percent = finite_positive(settings.memory_commit_percent);
        let response = try_send_agent_command(
            &self.state,
            &request.machine_id,
            access.group_scope.as_deref(),
            agent::HubCommand {
                body: Some(agent::hub_command::Body::AlertSettings(settings)),
            },
        )
        .await;
        Ok(GrpcResponse::new(response))
    }
    async fn set_alert_state(
        &self,
        request: Request<agent::AlertStateRequest>,
    ) -> Result<GrpcResponse<agent::MetricsCommandResponse>, Status> {
        let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
        let request = request.into_inner();
        if request.alert_id.trim().is_empty() {
            return Ok(GrpcResponse::new(agent::MetricsCommandResponse {
                sent: false,
                error: "alert_id is required".into(),
            }));
        }
        if request.state != 1 && request.state != 2 {
            return Ok(GrpcResponse::new(agent::MetricsCommandResponse {
                sent: false,
                error: "state must be handled or cleared".into(),
            }));
        }
        let command = agent::HubCommand {
            body: Some(agent::hub_command::Body::AlertState(
                agent::AlertStateCommand {
                    alert_id: request.alert_id.trim().chars().take(64).collect(),
                    state: request.state,
                },
            )),
        };
        Ok(GrpcResponse::new(
            try_send_agent_command(&self.state, &request.machine_id, access.group_scope.as_deref(), command).await,
        ))
    }
}

/// Sends to an online computer the caller may see. Never queued for an offline one: Admin sends these again.
async fn try_send_agent_command(
    state: &AppState,
    machine_id: &str,
    group_scope: Option<&str>,
    command: agent::HubCommand,
) -> agent::MetricsCommandResponse {
    let sent = match find_agent(state, machine_id, group_scope).await {
        Err(error) => Err(error),
        Ok((info, commands)) if info.online => {
            commands.try_send(command).map_err(|_| OFFLINE_ERROR)
        }
        Ok(_) => Err(OFFLINE_ERROR),
    };
    agent::MetricsCommandResponse {
        sent: sent.is_ok(),
        error: sent.err().unwrap_or_default().into(),
    }
}

/// The first `max` characters.
fn cut(text: &str, max: usize) -> String {
    text.chars().take(max).collect()
}

/// Trimmed, non-empty names without repeats (ignoring case), each at most 64 characters.
fn clean_names(names: Vec<String>, max: usize) -> Vec<String> {
    let mut kept: Vec<String> = Vec::new();
    for name in names {
        let name = cut(name.trim(), 64);
        if !name.is_empty() && !kept.iter().any(|k| k.eq_ignore_ascii_case(&name)) {
            kept.push(name);
            if kept.len() == max {
                break;
            }
        }
    }
    kept
}

/// Keeps an agent's run within the limits of the C# relay. The text in it is the PC's.
fn trim_run(run: agent::MetricsRun) -> agent::MetricsRun {
    agent::MetricsRun {
        run_id: cut(&run.run_id, 64),
        check_id: cut(&run.check_id, 64),
        instance_id: cut(&run.instance_id, 128),
        instance_label: cut(&run.instance_label, 128),
        outcome: cut(&run.outcome, 32),
        summary: cut(&run.summary, 300),
        app_version: cut(&run.app_version, 64),
        metrics: run
            .metrics
            .into_iter()
            .filter(|m| !m.id.trim().is_empty() && m.value.is_finite())
            .take(16)
            .map(|m| agent::MetricValue {
                id: cut(&m.id, 64),
                label: cut(&m.label, 64),
                unit: cut(&m.unit, 16),
                ..m
            })
            .collect(),
        ..run
    }
}

/// Keeps an agent's alert within the limits of the C# relay. The text in it is the PC's.
fn trim_alert(mut alert: agent::AgentAlert) -> agent::AgentAlert {
    // The newest source events are at the end.
    let old_events = alert.source_events.len().saturating_sub(4);
    agent::AgentAlert {
        alert_id: cut(&alert.alert_id, 64),
        kind: cut(&alert.kind, 64),
        instance_id: cut(&alert.instance_id, 128),
        instance_label: cut(&alert.instance_label, 128),
        count: alert.count.max(1),
        summary: cut(&alert.summary, 300),
        app_version: cut(&alert.app_version, 64),
        facts: alert
            .facts
            .into_iter()
            .filter(|fact| !fact.name.trim().is_empty())
            .take(8)
            .map(|fact| agent::AlertFact {
                name: cut(&fact.name, 64),
                value: cut(&fact.value, 128),
            })
            .collect(),
        source_events: alert
            .source_events
            .split_off(old_events)
            .into_iter()
            .map(|event| agent::AlertSourceEvent {
                channel: cut(&event.channel, 64),
                provider: cut(&event.provider, 128),
                ..event
            })
            .collect(),
        related_checks: clean_names(alert.related_checks, 4),
        ..alert
    }
}

fn finite_positive(value: f64) -> f64 {
    if value.is_finite() && value > 0.0 {
        value
    } else {
        0.0
    }
}

fn launch_is_final(stage: i32) -> bool {
    matches!(stage, 7 | 8 | 9 | 10 | 11)
}

fn launch_watch_terminal(stage: i32) -> bool {
    matches!(stage, 6 | 7 | 8 | 9 | 10 | 11)
}

fn update_is_terminal(progress: &agent::UpdateRpcdProgress) -> bool {
    progress.terminal
        || matches!(
            progress.stage.as_str(),
            "refused" | "already_up_to_date" | "succeeded" | "failed" | "cancelled"
        )
}

fn uninstall_is_terminal(progress: &agent::UninstallRpcdProgress) -> bool {
    progress.terminal
        || matches!(
            progress.stage.as_str(),
            "refused" | "succeeded" | "failed" | "cancelled"
        )
}

impl WatchedProgress for agent::UpdateRpcdProgress {
    const TOO_OLD_ERROR: &'static str = "This agent cannot install RPCD updates.";

    fn request_id(&self) -> &str {
        &self.request_id
    }

    fn is_terminal(&self) -> bool {
        update_is_terminal(self)
    }

    async fn stored(state: &AppState, machine_id: &str, request_id: &str) -> Option<Self> {
        let updates = state.update_state.lock().await;
        updates.stored(machine_id, request_id).cloned()
    }
}

impl WatchedProgress for agent::UninstallRpcdProgress {
    const TOO_OLD_ERROR: &'static str = "This agent cannot uninstall RPCD remotely.";

    fn request_id(&self) -> &str {
        &self.request_id
    }

    fn is_terminal(&self) -> bool {
        uninstall_is_terminal(self)
    }

    async fn stored(state: &AppState, machine_id: &str, request_id: &str) -> Option<Self> {
        let uninstalls = state.uninstall_state.lock().await;
        uninstalls.stored(machine_id, request_id).cloned()
    }
}

async fn sweep_agent_state(state: AppState) {
    let now = SystemTime::now();
    let mut agents_changed = false;
    let mut timed_out_machines = Vec::new();
    {
        let mut agents = state.agents.write().await;
        agents.retain(|record| {
            let last_seen = record
                .info
                .last_seen
                .as_ref()
                .and_then(|timestamp| {
                    UNIX_EPOCH.checked_add(Duration::new(
                        timestamp.seconds.max(0) as u64,
                        timestamp.nanos.max(0) as u32,
                    ))
                })
                .unwrap_or(now);
            let silence = now.duration_since(last_seen).unwrap_or_default();
            if record.info.online && silence >= Duration::from_secs(90) {
                record.info.online = false;
                let _ = record.disconnect.send(true);
                timed_out_machines.push(record.info.machine_id.clone());
                agents_changed = true;
                return true;
            }
            if !record.info.online && silence >= Duration::from_secs(7 * 24 * 60 * 60) {
                agents_changed = true;
                return false;
            }
            true
        });
    }
    for machine_id in timed_out_machines {
        complete_uninstall_on_disconnect(&state, &machine_id).await;
        fail_launches_on_disconnect(&state, &machine_id).await;
    }
    if agents_changed {
        let _ = state.agent_events.send(());
    }
    {
        let mut launches = state.launches.lock().await;
        launches.retain(|launch| {
            now.duration_since(launch.updated).unwrap_or_default()
                < FORGET_REQUEST_AFTER
        });
    }
    state.update_state.lock().await.forget_expired(now);
    state.uninstall_state.lock().await.forget_expired(now);
}

async fn record_update_progress(
    state: &AppState,
    machine_id: &str,
    progress: agent::UpdateRpcdProgress,
) {
    let now = SystemTime::now();
    let mut updates = state.update_state.lock().await;
    updates.forget_expired(now);
    // Published while the lock is held, so that watchers get snapshots in the order they were stored.
    let publish = |progress: agent::UpdateRpcdProgress, latest: bool| {
        let _ = state.update_events.send(ProgressEvent {
            machine_id: machine_id.to_owned(),
            progress,
            latest,
        });
    };
    // The answer to a status poll when nothing was requested. It must not replace a real request.
    if progress.request_id.is_empty() {
        publish(progress, true);
        return;
    }
    if let Some(existing) = updates.updates.get(&progress.request_id) {
        if !existing.machine_id.eq_ignore_ascii_case(machine_id)
            || update_is_terminal(&existing.progress)
        {
            return;
        }
    }
    let latest_id = updates.latest_by_machine.get(machine_id).cloned();
    let first_snapshot = updates
        .updates
        .get(&progress.request_id)
        .is_none_or(|existing| existing.progress.stage.is_empty());
    let makes_latest = first_snapshot
        || latest_id.as_deref().is_none_or(|latest| {
            latest.eq_ignore_ascii_case(&progress.request_id)
                || !updates.updates.contains_key(latest)
        });
    updates.updates.insert(
        &progress.request_id,
        AgentUpdate {
            machine_id: machine_id.to_owned(),
            progress: progress.clone(),
            updated: now,
        },
    );
    if makes_latest {
        updates
            .latest_by_machine
            .insert(machine_id, progress.request_id.clone());
    }
    if !progress.stage.eq_ignore_ascii_case("idle") {
        let answers = updates.pending.get(machine_id).is_some_and(|pending| {
            pending
                .ignore_request_id
                .as_deref()
                .is_none_or(|ignored| !ignored.eq_ignore_ascii_case(&progress.request_id))
        });
        if answers && let Some(pending) = updates.pending.remove(machine_id) {
            let _ = pending.sender.send(progress.clone());
        }
    }
    publish(progress, makes_latest);
}

async fn record_uninstall_progress(
    state: &AppState,
    machine_id: &str,
    progress: agent::UninstallRpcdProgress,
) {
    let now = SystemTime::now();
    let mut uninstalls = state.uninstall_state.lock().await;
    uninstalls.forget_expired(now);
    // Published while the lock is held, so that watchers get snapshots in the order they were stored.
    let publish = |progress: agent::UninstallRpcdProgress, latest: bool| {
        let _ = state.uninstall_events.send(ProgressEvent {
            machine_id: machine_id.to_owned(),
            progress,
            latest,
        });
    };
    // The answer to a status poll when nothing was requested. It must not replace a real request.
    if progress.request_id.is_empty() {
        publish(progress, true);
        return;
    }
    if let Some(existing) = uninstalls.uninstalls.get(&progress.request_id) {
        if !existing.machine_id.eq_ignore_ascii_case(machine_id)
            || uninstall_is_terminal(&existing.progress)
        {
            return;
        }
    }
    let latest_id = uninstalls.latest_by_machine.get(machine_id).cloned();
    let first_snapshot = uninstalls
        .uninstalls
        .get(&progress.request_id)
        .is_none_or(|existing| existing.progress.stage.is_empty());
    let makes_latest = first_snapshot
        || latest_id.as_deref().is_none_or(|latest| {
            latest.eq_ignore_ascii_case(&progress.request_id)
                || !uninstalls.uninstalls.contains_key(latest)
        });
    uninstalls.uninstalls.insert(
        &progress.request_id,
        AgentUninstall {
            machine_id: machine_id.to_owned(),
            progress: progress.clone(),
            updated: now,
        },
    );
    if makes_latest {
        uninstalls
            .latest_by_machine
            .insert(machine_id, progress.request_id.clone());
    }
    if !progress.stage.eq_ignore_ascii_case("idle") {
        let answers = uninstalls.pending.get(machine_id).is_some_and(|pending| {
            pending
                .ignore_request_id
                .as_deref()
                .is_none_or(|ignored| !ignored.eq_ignore_ascii_case(&progress.request_id))
        });
        if answers && let Some(pending) = uninstalls.pending.remove(machine_id) {
            let _ = pending.sender.send(progress.clone());
        }
    }
    publish(progress, makes_latest);
}

#[tonic::async_trait]
impl agent::agent_hub_server::AgentHub for AgentHubService {
    type ConnectStream = AgentHubOutbound;

    async fn connect(
        &self,
        request: Request<Streaming<agent::AgentMessage>>,
    ) -> Result<GrpcResponse<Self::ConnectStream>, Status> {
        let ip_address = request
            .remote_addr()
            .map(|address| address.ip().to_string())
            .unwrap_or_default();
        let mut inbound = request.into_inner();
        let first = inbound
            .message()
            .await?
            .ok_or_else(|| Status::invalid_argument("The first message must be AgentHello"))?;
        let Some(agent::agent_message::Body::Hello(hello)) = first.body else {
            return Err(Status::invalid_argument(
                "The first message must be AgentHello",
            ));
        };
        if hello.machine_id.trim().is_empty() {
            return Err(Status::invalid_argument(
                "AgentHello.machine_id is required",
            ));
        }
        let (enrollment_group, issued_agent_token) = if self.state.authorization_enabled {
            authorize_agent_enrollment(
                &self.state,
                &hello.enrollment_key,
                &hello.machine_id,
                &hello.agent_token,
            )
            .await?
        } else if !self.state.enrollment_keys.is_empty() {
            let supplied = hello.enrollment_key.as_bytes();
            let accepted = self
                .state
                .enrollment_keys
                .iter()
                .any(|key| constant_time_eq(supplied, key.as_bytes()));
            if !accepted {
                return Err(Status::permission_denied(
                    "The enrollment key was not accepted",
                ));
            }
            (String::new(), None)
        } else if self.state.require_agent_keys {
            return Err(Status::permission_denied(
                "Agent enrollment keys are not configured",
            ));
        } else {
            (String::new(), None)
        };

        let id = self
            .state
            .agent_connection_id
            .fetch_add(1, std::sync::atomic::Ordering::Relaxed)
            + 1;
        let (command_tx, mut command_rx) = mpsc::channel(64);
        let (disconnect_tx, mut disconnect_rx) = tokio::sync::watch::channel(false);
        let authority_issued_token = issued_agent_token
            .as_deref()
            .is_some_and(|t| !t.trim().is_empty());
        let original_agent_token = hello.agent_token.trim().to_owned();
        let agent_token = issued_agent_token
            .map(|t| t.trim().to_owned())
            .filter(|t| !t.is_empty())
            .unwrap_or_else(|| original_agent_token.clone());
        let token_hash: Option<[u8; 32]> = if agent_token.is_empty() {
            None
        } else {
            Some(sha2::Sha256::digest(agent_token.as_bytes()).into())
        };
        let now = SystemTime::now();
        let now_timestamp = timestamp_from_system_time(now);
        let info = agent::AgentInfo {
            machine_id: hello.machine_id.clone(),
            group: enrollment_group.clone(),
            machine_name: hello.machine_name,
            os_version: hello.os_version,
            signed_in_user: hello.signed_in_user,
            agent_version: hello.agent_version,
            cached_app_version: hello.cached_app_version,
            online: true,
            last_seen: Some(now_timestamp),
            consent_ceiling: hello.consent_ceiling,
            lifetime: hello.lifetime,
            boot_time: hello.boot_time,
            metrics_schedule_revision: hello.metrics_schedule_revision,
            alert_settings_revision: hello.alert_settings_revision,
            test_plan_revision: hello.test_plan_revision,
            utc_offset_minutes: hello.utc_offset_minutes,
            power_source: hello.power_source,
            os_architecture: normalize_agent_architecture(&hello.os_architecture),
            simulated: hello.simulated,
            simulated_recording: hello.simulated_recording.trim().chars().take(100).collect(),
            ip_address,
            ..Default::default()
        };
        {
            let mut agents = self.state.agents.write().await;
            if let Some(existing) = agents.get(&hello.machine_id) {
                if !existing.info.group.is_empty()
                    && !existing.info.group.eq_ignore_ascii_case(&enrollment_group)
                    && (existing.info.online || !authority_issued_token)
                {
                    return Err(Status::permission_denied(
                        "That computer is already registered to another shop.",
                    ));
                }
                // A newly issued token means the authority has already decided this connect
                // (first enrollment, a replacement token, or a reset), so the token remembered
                // here is out of date and must not refuse it.
                if !authority_issued_token {
                    if let Some(saved) = existing.token_hash {
                        let matches = token_hash
                            .as_ref()
                            .is_some_and(|presented| constant_time_eq(&saved, presented));
                        if !matches {
                            return Err(Status::permission_denied(
                                "The agent token for this computer is invalid",
                            ));
                        }
                    }
                }
                let _ = existing.disconnect.send(true);
            }
            agents.insert(
                &hello.machine_id,
                AgentRecord {
                    info,
                    commands: command_tx.clone(),
                    token_hash,
                    connection_id: id,
                    disconnect: disconnect_tx,
                },
            );
        }
        if authority_issued_token && original_agent_token != agent_token {
            let _ = command_tx
                .send(agent::HubCommand {
                    body: Some(agent::hub_command::Body::AssignAgentToken(
                        agent::AssignAgentTokenCommand { agent_token },
                    )),
                })
                .await;
        }
        // If an RPCD update was in progress when the agent restarted, poll its final status immediately.
        let open_update_id = {
            let updates = self.state.update_state.lock().await;
            updates
                .latest_by_machine
                .get(&hello.machine_id)
                .and_then(|req_id| updates.updates.get(req_id))
                .filter(|entry| !update_is_terminal(&entry.progress))
                .map(|entry| entry.progress.request_id.clone())
        };
        if let Some(request_id) = open_update_id {
            let _ = command_tx
                .send(agent::HubCommand {
                    body: Some(agent::hub_command::Body::UpdateRpcdStatus(
                        agent::UpdateRpcdStatusCommand { request_id },
                    )),
                })
                .await;
        }
        if let Some(release) = self.state.latest_release.read().await.clone() {
            let _ = command_tx
                .send(agent::HubCommand {
                    body: Some(agent::hub_command::Body::ReleaseAvailable(release)),
                })
                .await;
        }
        let _ = self.state.agent_events.send(());

        let (tx, rx) = mpsc::channel(32);
        let state = self.state.clone();
        let machine_id = hello.machine_id;
        tokio::spawn(async move {
            loop {
                tokio::select! {
                    changed = disconnect_rx.changed() => {
                        if changed.is_err() || *disconnect_rx.borrow() { break; }
                    }
                    message = inbound.message() => match message {
                        Ok(Some(message)) => {
                            let body = message.body;
                            match body {
                                Some(agent::agent_message::Body::Heartbeat(heartbeat)) => {
                                    let mut changed = false;
                                    let mut fix = None;
                                    {
                                        let mut agents = state.agents.write().await;
                                        if let Some(record) = agents.get_mut(&machine_id).filter(|record| record.connection_id == id) {
                                            if actions::starts_fix(&record.info, &heartbeat) {
                                                fix = Some((heartbeat.session_id.clone(), heartbeat.activity_summary.clone()));
                                            }
                                            changed = record.info.signed_in_user != heartbeat.signed_in_user
                                                || record.info.session_running != heartbeat.session_running
                                                || record.info.session_id != heartbeat.session_id
                                                || record.info.cached_app_version != heartbeat.cached_app_version
                                                || record.info.metrics_schedule_revision != heartbeat.metrics_schedule_revision
                                                || record.info.alert_settings_revision != heartbeat.alert_settings_revision
                                                || record.info.test_plan_revision != heartbeat.test_plan_revision
                                                || record.info.utc_offset_minutes != heartbeat.utc_offset_minutes
                                                || record.info.power_source != heartbeat.power_source
                                                || record.info.activity_summary != heartbeat.activity_summary
                                                || record.info.activity_kind != heartbeat.activity_kind;
                                            record.info.signed_in_user = heartbeat.signed_in_user;
                                            record.info.session_running = heartbeat.session_running;
                                            record.info.session_id = heartbeat.session_id;
                                            record.info.cached_app_version = heartbeat.cached_app_version;
                                            record.info.metrics_schedule_revision = heartbeat.metrics_schedule_revision;
                                            record.info.alert_settings_revision = heartbeat.alert_settings_revision;
                                            record.info.test_plan_revision = heartbeat.test_plan_revision;
                                            record.info.utc_offset_minutes = heartbeat.utc_offset_minutes;
                                            record.info.power_source = heartbeat.power_source;
                                            record.info.activity_summary = heartbeat.activity_summary;
                                            record.info.activity_kind = heartbeat.activity_kind;
                                            record.info.last_seen = Some(timestamp_from_system_time(SystemTime::now()));
                                        }
                                    }
                                    if let Some((session_id, summary)) = fix {
                                        actions::record_fix(&state, &machine_id, &session_id, &summary).await;
                                    }
                                    if changed {
                                        let _ = state.agent_events.send(());
                                    }
                                }
                                Some(agent::agent_message::Body::Hello(_)) => {
                                    warn!(machine_id = %machine_id, "agent sent a second AgentHello; ignored");
                                }
                                Some(agent::agent_message::Body::Progress(mut progress)) => {
                                    let mut launch_updated = false;
                                    {
                                        let mut launches = state.launches.lock().await;
                                        if let Some(launch) = launches.get_mut(&progress.request_id) {
                                            if launch.machine_id.eq_ignore_ascii_case(&machine_id)
                                                && !launch_is_final(launch.progress.stage)
                                            {
                                                if progress.session_id.is_empty() {
                                                    progress.session_id = launch.progress.session_id.clone();
                                                }
                                                launch.progress = progress.clone();
                                                launch.updated = SystemTime::now();
                                                launch_updated = true;
                                            }
                                        } else if !progress.request_id.trim().is_empty() {
                                            launches.insert(
                                                &progress.request_id,
                                                AgentLaunch {
                                                    machine_id: machine_id.clone(),
                                                    progress: progress.clone(),
                                                    updated: SystemTime::now(),
                                                    started_by: String::new(),
                                                    requester: String::new(),
                                                },
                                            );
                                            launch_updated = true;
                                        }
                                    }
                                    if launch_updated {
                                        let _ = state.launch_events.send(());
                                        let mut agent_changed = false;
                                        {
                                            let mut agents = state.agents.write().await;
                                            if let Some(record) = agents.get_mut(&machine_id).filter(|r| r.connection_id == id) {
                                                record.info.last_seen = Some(timestamp_from_system_time(SystemTime::now()));
                                                if progress.stage == agent::LaunchStage::StageReady as i32 {
                                                    record.info.session_running = true;
                                                    if !progress.session_id.is_empty() {
                                                        record.info.session_id = progress.session_id.clone();
                                                    }
                                                    agent_changed = true;
                                                } else if progress.stage == agent::LaunchStage::StageEnded as i32 {
                                                    record.info.session_running = false;
                                                    record.info.session_id.clear();
                                                    agent_changed = true;
                                                }
                                            }
                                        }
                                        if agent_changed {
                                            let _ = state.agent_events.send(());
                                        }
                                    }
                                }
                                Some(agent::agent_message::Body::Metrics(batch)) => {
                                    let info = state.agents.read().await.get(&machine_id).filter(|r| r.connection_id == id).map(|record| record.info.clone());
                                    if let Some(info) = info {
                                        let runs = batch
                                            .runs
                                            .into_iter()
                                            .filter(|run| !run.run_id.trim().is_empty() && run.seq > 0)
                                            .take(50)
                                            .map(trim_run)
                                            .collect::<Vec<_>>();
                                        if !runs.is_empty() {
                                            let _ = state.metrics_events.send(agent::MetricsUpload {
                                                machine_id: info.machine_id,
                                                machine_name: info.machine_name,
                                                group: info.group,
                                                runs,
                                            });
                                        }
                                    }
                                }
                                Some(agent::agent_message::Body::Alerts(batch)) => {
                                    let info = state.agents.read().await.get(&machine_id).filter(|r| r.connection_id == id).map(|record| record.info.clone());
                                    if let Some(info) = info {
                                        let alerts = batch
                                            .alerts
                                            .into_iter()
                                            .filter(|alert| !alert.alert_id.trim().is_empty() && alert.seq > 0 && !alert.kind.trim().is_empty())
                                            .take(50)
                                            .map(trim_alert)
                                            .collect::<Vec<_>>();
                                        if !alerts.is_empty() {
                                            let _ = state.alert_events.send(agent::AlertUpload {
                                                machine_id: info.machine_id,
                                                machine_name: info.machine_name,
                                                group: info.group,
                                                alerts,
                                            });
                                        }
                                    }
                                }
                                Some(agent::agent_message::Body::UpdateRpcd(progress)) => {
                                    record_update_progress(&state, &machine_id, progress).await;
                                    if let Some(record) = state.agents.write().await.get_mut(&machine_id) {
                                        if record.connection_id == id {
                                            record.info.last_seen = Some(timestamp_from_system_time(SystemTime::now()));
                                        }
                                    }
                                    let _ = state.agent_events.send(());
                                }
                                Some(agent::agent_message::Body::UninstallRpcd(progress)) => {
                                    record_uninstall_progress(&state, &machine_id, progress).await;
                                    if let Some(record) = state.agents.write().await.get_mut(&machine_id) {
                                        if record.connection_id == id {
                                            record.info.last_seen = Some(timestamp_from_system_time(SystemTime::now()));
                                        }
                                    }
                                    let _ = state.agent_events.send(());
                                }
                                None => {}
                            }
                        }
                        Ok(None) | Err(_) => break,
                    },
                    command = command_rx.recv() => match command {
                        Some(command) => if tx.send(Ok(command)).await.is_err() { break; },
                        None => break,
                    }
                }
            }
            let mut disconnected = false;
            {
                let mut agents = state.agents.write().await;
                if let Some(record) = agents
                    .get_mut(&machine_id)
                    .filter(|record| record.connection_id == id)
                {
                    record.info.online = false;
                    record.info.last_seen = Some(timestamp_from_system_time(SystemTime::now()));
                    let _ = state.agent_events.send(());
                    disconnected = true;
                }
            }
            if disconnected {
                complete_uninstall_on_disconnect(&state, &machine_id).await;
                fail_launches_on_disconnect(&state, &machine_id).await;
            }
        });
        Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx))))
    }
}

async fn record_shutdown_reason(state: &AppState, id: &str, reason: &str) {
    let mut reasons = state.shutdown_reasons.lock().await;
    let now = Instant::now();
    reasons.retain(|_, (at, _)| now.duration_since(*at) < Duration::from_secs(900));
    reasons.insert(id.to_owned(), (now, reason.to_owned()));
}

async fn shutdown_session(state: &AppState, id: &str) {
    shutdown_session_inner(state, id, None, "shutdown").await;
}

async fn shutdown_session_if_current(
    state: &AppState,
    id: &str,
    expected: &Arc<Session>,
    reason: &str,
) {
    shutdown_session_inner(state, id, Some(expected), reason).await;
}

async fn shutdown_session_inner(
    state: &AppState,
    id: &str,
    expected: Option<&Arc<Session>>,
    reason: &str,
) {
    let removed = {
        let mut sessions = state.sessions.write().await;
        if let Some(expected) = expected {
            if sessions
                .get(id)
                .is_some_and(|current| Arc::ptr_eq(current, expected))
            {
                sessions.remove(id)
            } else {
                None
            }
        } else {
            sessions.remove(id)
        }
    };
    let Some(session) = removed else {
        return;
    };
    // In a task of its own: a caller that hangs up part way (the app does, as it exits) must not leave the session
    // half closed. It is already out of the list, so no later shutdown would finish the job.
    let state = state.clone();
    let id = id.to_owned();
    let reason = reason.to_owned();
    let _ = tokio::spawn(async move {
        record_shutdown_reason(&state, &id, &reason).await;
        if !session
            .restart_requested
            .load(std::sync::atomic::Ordering::Acquire)
        {
            // Bounded: an app that no longer reads its messages must not keep the browsers waiting.
            let _ = tokio::time::timeout(
                SHUTDOWN_NOTICE_TIMEOUT,
                session.create_tx.send(Ok(WebMessageResponse {
                    response: "shutdown:".into(),
                    url: String::new(),
                    cookies: String::new(),
                })),
            )
            .await;
        }
        let _ = session.closed_tx.send_replace(true);
        let _ = state.client_events.send(());
    })
    .await;
}

async fn fail_launches_on_disconnect(state: &AppState, machine_id: &str) {
    let mut changed = false;
    {
        let mut launches = state.launches.lock().await;
        for launch in launches.values_mut() {
            if launch.machine_id.eq_ignore_ascii_case(machine_id)
                && !launch_is_final(launch.progress.stage)
                && launch.progress.stage != agent::LaunchStage::StageReady as i32
            {
                launch.progress.stage = agent::LaunchStage::StageFailed as i32;
                launch.progress.detail = "The computer disconnected".into();
                launch.updated = SystemTime::now();
                changed = true;
            }
        }
    }
    if changed {
        let _ = state.launch_events.send(());
    }
}

async fn complete_uninstall_on_disconnect(state: &AppState, machine_id: &str) {
    let completed = {
        let uninstalls = state.uninstall_state.lock().await;
        let Some(request_id) = uninstalls.latest_by_machine.get(machine_id) else {
            return;
        };
        let Some(entry) = uninstalls.uninstalls.get(request_id) else {
            return;
        };
        let latest = &entry.progress;
        if uninstall_is_terminal(latest)
            || !latest.stage.eq_ignore_ascii_case("uninstalling")
            || !latest.remove_agent
        {
            return;
        }
        let mut completed = latest.clone();
        completed.stage = "succeeded".into();
        completed.terminal = true;
        completed.detail = "Uninstall completed and the agent disconnected.".into();
        completed.error = String::new();
        completed
    };
    record_uninstall_progress(state, machine_id, completed).await;
}

fn timestamp_from_system_time(time: SystemTime) -> prost_types::Timestamp {
    let since_epoch = time.duration_since(UNIX_EPOCH).unwrap_or_default();
    prost_types::Timestamp {
        seconds: since_epoch.as_secs().min(i64::MAX as u64) as i64,
        nanos: since_epoch.subsec_nanos() as i32,
    }
}

fn constant_time_eq(left: &[u8], right: &[u8]) -> bool {
    let mut difference = left.len() ^ right.len();
    let length = left.len().max(right.len());
    for index in 0..length {
        difference |= usize::from(*left.get(index).unwrap_or(&0) ^ *right.get(index).unwrap_or(&0));
    }
    difference == 0
}

fn secret_matches(expected: &str, presented: &str) -> bool {
    !expected.is_empty() && constant_time_eq(expected.as_bytes(), presented.as_bytes())
}

fn normalize_agent_architecture(value: &str) -> String {
    match value.trim().to_ascii_lowercase().as_str() {
        "x64" | "arm64" | "x86" => value.trim().to_ascii_lowercase(),
        _ => String::new(),
    }
}

#[derive(Clone)]
struct EventLog(Arc<std::sync::Mutex<VecDeque<(SystemTime, Vec<String>)>>>);

struct EventLogLayer(EventLog);

#[derive(Default)]
struct EventFields(Vec<String>);

#[derive(Clone, Copy, Default)]
struct ProcessMetrics {
    working_set: i64,
    peak_working_set: i64,
    threads: i32,
    handles: i32,
    total_processor_time: f64,
}

#[cfg(windows)]
fn process_metrics() -> ProcessMetrics {
    #[repr(C)]
    #[derive(Default)]
    struct FileTime {
        low: u32,
        high: u32,
    }

    #[repr(C)]
    #[derive(Default)]
    struct ProcessMemoryCounters {
        cb: u32,
        page_fault_count: u32,
        peak_working_set_size: usize,
        working_set_size: usize,
        quota_peak_paged_pool_usage: usize,
        quota_paged_pool_usage: usize,
        quota_peak_non_paged_pool_usage: usize,
        quota_non_paged_pool_usage: usize,
        pagefile_usage: usize,
        peak_pagefile_usage: usize,
    }

    #[repr(C)]
    struct ThreadEntry32 {
        size: u32,
        usage: u32,
        thread_id: u32,
        owner_process_id: u32,
        base_priority: i32,
        delta_priority: i32,
        flags: u32,
    }

    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetCurrentProcess() -> *mut std::ffi::c_void;
        fn GetProcessTimes(
            process: *mut std::ffi::c_void,
            creation: *mut FileTime,
            exit: *mut FileTime,
            kernel: *mut FileTime,
            user: *mut FileTime,
        ) -> i32;
        fn GetProcessHandleCount(process: *mut std::ffi::c_void, count: *mut u32) -> i32;
        fn CreateToolhelp32Snapshot(flags: u32, process_id: u32) -> *mut std::ffi::c_void;
        fn Thread32First(snapshot: *mut std::ffi::c_void, entry: *mut ThreadEntry32) -> i32;
        fn Thread32Next(snapshot: *mut std::ffi::c_void, entry: *mut ThreadEntry32) -> i32;
        fn CloseHandle(handle: *mut std::ffi::c_void) -> i32;
    }

    #[link(name = "psapi")]
    unsafe extern "system" {
        fn GetProcessMemoryInfo(
            process: *mut std::ffi::c_void,
            counters: *mut ProcessMemoryCounters,
            size: u32,
        ) -> i32;
    }

    let mut metrics = ProcessMetrics::default();
    unsafe {
        let process = GetCurrentProcess();
        let mut memory = ProcessMemoryCounters {
            cb: std::mem::size_of::<ProcessMemoryCounters>() as u32,
            ..Default::default()
        };
        let memory_size = memory.cb;
        if GetProcessMemoryInfo(process, &mut memory, memory_size) != 0 {
            metrics.working_set = memory.working_set_size.min(i64::MAX as usize) as i64;
            metrics.peak_working_set = memory.peak_working_set_size.min(i64::MAX as usize) as i64;
        }
        let mut handles = 0u32;
        if GetProcessHandleCount(process, &mut handles) != 0 {
            metrics.handles = handles.min(i32::MAX as u32) as i32;
        }
        let mut creation = FileTime::default();
        let mut exit = FileTime::default();
        let mut kernel = FileTime::default();
        let mut user = FileTime::default();
        if GetProcessTimes(process, &mut creation, &mut exit, &mut kernel, &mut user) != 0 {
            let ticks = |time: &FileTime| ((time.high as u64) << 32) | time.low as u64;
            metrics.total_processor_time = (ticks(&kernel) + ticks(&user)) as f64 / 10_000_000.0;
        }
    }
    unsafe {
        const TH32CS_SNAPTHREAD: u32 = 0x00000004;
        let snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if snapshot as isize != -1 {
            let mut entry = ThreadEntry32 {
                size: std::mem::size_of::<ThreadEntry32>() as u32,
                usage: 0,
                thread_id: 0,
                owner_process_id: 0,
                base_priority: 0,
                delta_priority: 0,
                flags: 0,
            };
            if Thread32First(snapshot, &mut entry) != 0 {
                loop {
                    if entry.owner_process_id == std::process::id() {
                        metrics.threads = metrics.threads.saturating_add(1);
                    }
                    if Thread32Next(snapshot, &mut entry) == 0 {
                        break;
                    }
                }
            }
            CloseHandle(snapshot);
        }
    }
    metrics
}

#[cfg(not(windows))]
fn process_metrics() -> ProcessMetrics {
    let Ok(mut system) = sysinfo::System::new_all() else {
        return ProcessMetrics::default();
    };
    system.refresh_all();
    let Some(process) = system.process(sysinfo::Pid::from_u32(std::process::id())) else {
        return ProcessMetrics::default();
    };
    let peak_working_set = std::fs::read_to_string("/proc/self/status")
        .ok()
        .and_then(|status| {
            status.lines().find_map(|line| {
                line.strip_prefix("VmHWM:")?
                    .split_whitespace()
                    .next()?
                    .parse::<i64>()
                    .ok()
                    .map(|kb| kb.saturating_mul(1024))
            })
        })
        .unwrap_or(0);
    ProcessMetrics {
        working_set: process.memory().min(i64::MAX as u64) as i64,
        peak_working_set,
        threads: process
            .tasks()
            .map(|tasks| tasks.len() as i32)
            .unwrap_or_default(),
        handles: process
            .open_files()
            .unwrap_or_default()
            .min(i32::MAX as usize) as i32,
        total_processor_time: 0.0,
    }
}

impl tracing::field::Visit for EventFields {
    fn record_debug(&mut self, field: &tracing::field::Field, value: &dyn std::fmt::Debug) {
        self.0.push(format!("{}={value:?}", field.name()));
    }
}

impl<S> Layer<S> for EventLogLayer
where
    S: Subscriber + for<'lookup> LookupSpan<'lookup>,
{
    fn on_event(&self, event: &TraceEvent<'_>, _context: Context<'_, S>) {
        if *event.metadata().level() > tracing::Level::WARN {
            return;
        }
        let mut fields = EventFields::default();
        event.record(&mut fields);
        let mut messages = vec![format!(
            "Category: {} [{}]",
            event.metadata().target(),
            event.metadata().level()
        )];
        messages.extend(fields.0);
        let mut entries = self.0.0.lock().expect("event log mutex poisoned");
        entries.push_back((SystemTime::now(), messages));
        while entries.len() > 500 {
            entries.pop_front();
        }
    }
}

struct WebViewService {
    state: AppState,
}

#[tonic::async_trait]
impl WebViewIpc for WebViewService {
    type CreateWebViewStream = CreateOutbound;
    type RequestClientFileReadStream = Outbound;
    type PingStream = PingOutbound;

    async fn create_web_view(
        &self,
        request: Request<CreateWebViewRequest>,
    ) -> Result<GrpcResponse<Self::CreateWebViewStream>, Status> {
        let request = request.into_inner();
        let Ok(id) = Uuid::parse_str(&request.id) else {
            return Ok(GrpcResponse::new(Box::pin(tokio_stream::iter([Ok(
                WebMessageResponse {
                    response: "createFailed:".into(),
                    url: String::new(),
                    cookies: String::new(),
                },
            )]))));
        };
        let id = id.to_string();
        let group = request.group.clone();
        if self.state.sessions.read().await.contains_key(&id) {
            return Ok(GrpcResponse::new(Box::pin(tokio_stream::iter([Ok(
                WebMessageResponse {
                    response: "createFailed:".into(),
                    url: String::new(),
                    cookies: String::new(),
                },
            )]))));
        }
        let mut group_session_limit: Option<i64> = None;
        if self.state.authorization_enabled {
            let active_count = self
                .state
                .sessions
                .read()
                .await
                .values()
                .filter(|session| session.group.eq_ignore_ascii_case(&group))
                .count();
            match remote_ticket_group(&self.state, &group).await {
                Err(()) => {
                    return Ok(GrpcResponse::new(Box::pin(tokio_stream::iter([Ok(
                        WebMessageResponse {
                            response: "createFailed:authority_unreachable".into(),
                            url: String::new(),
                            cookies: String::new(),
                        },
                    )]))));
                }
                Ok(None) if !self.state.allow_unregistered_groups => {
                    return Ok(GrpcResponse::new(Box::pin(tokio_stream::iter([Ok(
                        WebMessageResponse {
                            response: "createFailed:group_inactive".into(),
                            url: String::new(),
                            cookies: String::new(),
                        },
                    )]))));
                }
                Ok(Some(info)) if !info.active && !self.state.allow_unregistered_groups => {
                    return Ok(GrpcResponse::new(Box::pin(tokio_stream::iter([Ok(
                        WebMessageResponse {
                            response: "createFailed:group_inactive".into(),
                            url: String::new(),
                            cookies: String::new(),
                        },
                    )]))));
                }
                Ok(Some(info))
                    if info.active
                        && active_count as i64 >= i64::from(info.max_concurrent_sessions) =>
                {
                    return Ok(GrpcResponse::new(Box::pin(tokio_stream::iter([Ok(
                        WebMessageResponse {
                            response: "createFailed:session_limit_reached".into(),
                            url: String::new(),
                            cookies: String::new(),
                        },
                    )]))));
                }
                Ok(Some(info)) if info.active => {
                    group_session_limit = Some(i64::from(info.max_concurrent_sessions));
                }
                _ => {}
            }
        }
        let pinned_controller = {
            let mut controllers = self.state.session_controllers.lock().await;
            let now = Instant::now();
            controllers.retain(|_, (at, _)| now.duration_since(*at) < Duration::from_secs(600));
            controllers.get(&id).map(|(_, uid)| uid.clone())
        };
        let (tx, rx) = mpsc::channel(32);
        let (browser_messages, _) = tokio::sync::broadcast::channel(1024);
        let session = Arc::new(Session {
            id: id.clone(),
            html_host_path: RwLock::new(request.html_host_path),
            markup: request.markup,
            process_name: request.process_name,
            host_name: request.host_name,
            pid: request.pid,
            group,
            app_key: request.app_key,
            owner_token: RwLock::new(if request.owner_key.is_empty() {
                String::new()
            } else {
                Uuid::new_v4().simple().to_string()
            }),
            owner_key: request.owner_key,
            voice: VoiceRoom::create(&request.voice_host_key),
            owner_holds_app: std::sync::atomic::AtomicBool::new(false),
            owner_page_served: std::sync::atomic::AtomicBool::new(false),
            page_served: std::sync::atomic::AtomicBool::new(false),
            enable_mirrors: request.enable_mirrors,
            participant_events: request.participant_events,
            local_page_events: request.local_page_events,
            create_tx: tx.clone(),
            browser_messages,
            message_history: Mutex::new(Vec::new()),
            latest_scroll: Mutex::new(None),
            clients: Mutex::new(HashMap::new()),
            next_join_order: std::sync::atomic::AtomicU64::new(1),
            owner_client_id: RwLock::new(String::new()),
            primary_client_id: RwLock::new(String::new()),
            owner_control_initialized: std::sync::atomic::AtomicBool::new(false),
            restart_requested: std::sync::atomic::AtomicBool::new(false),
            restart_requested_notify: tokio::sync::Notify::new(),
            refresh_armed: std::sync::atomic::AtomicBool::new(false),
            captured_cookies: RwLock::new("{}".to_owned()),
            controller_user_id: RwLock::new(pinned_controller),
            closed_tx: tokio::sync::watch::channel(false).0,
            lent_by: RwLock::new(String::new()),
            control_change: Mutex::new(()),
            sequence: Mutex::new((1, BTreeMap::new())),
            in_use: std::sync::atomic::AtomicBool::new(false),
            file_tx: RwLock::new(None),
            pending: Mutex::new(HashMap::new()),
            file_cache: Mutex::new(HashMap::new()),
            started: Instant::now(),
            total_files_read: std::sync::atomic::AtomicI32::new(0),
            total_bytes_read: std::sync::atomic::AtomicI64::new(0),
            ping_active: std::sync::atomic::AtomicBool::new(false),
            app_replies: Mutex::new(HashMap::new()),
        });
        {
            let mut sessions = self.state.sessions.write().await;
            if sessions.contains_key(&id) {
                drop(sessions);
                let _ = tx
                    .send(Ok(WebMessageResponse {
                        response: "createFailed:".into(),
                        url: String::new(),
                        cookies: String::new(),
                    }))
                    .await;
                return Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx))));
            }
            if let Some(limit) = group_session_limit {
                let active_count = sessions
                    .values()
                    .filter(|existing| existing.group.eq_ignore_ascii_case(&session.group))
                    .count();
                if active_count as i64 >= limit {
                    drop(sessions);
                    let _ = tx
                        .send(Ok(WebMessageResponse {
                            response: "createFailed:session_limit_reached".into(),
                            url: String::new(),
                            cookies: String::new(),
                        }))
                        .await;
                    return Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx))));
                }
            }
            sessions.insert(id.clone(), session.clone());
        }
        let _ = self.state.client_events.send(());
        tx.send(Ok(WebMessageResponse {
            response: "created:".into(),
            url: String::new(),
            cookies: String::new(),
        }))
        .await
        .map_err(|_| Status::cancelled("session registration was cancelled"))?;

        info!(session_id = %id, "session registered");
        Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx))))
    }

    async fn request_client_file_read(
        &self,
        request: Request<Streaming<ClientFileReadResponse>>,
    ) -> Result<GrpcResponse<Self::RequestClientFileReadStream>, Status> {
        let app_key = request
            .metadata()
            .get("x-app-key")
            .and_then(|v| v.to_str().ok())
            .map(str::to_owned);
        let mut inbound = request.into_inner();
        let init_message = inbound
            .message()
            .await?
            .ok_or_else(|| Status::invalid_argument("Init message not received"))?;
        let Some(FileClientResponse::Init(init)) = init_message.response else {
            return Err(Status::invalid_argument("First message must be Init"));
        };
        let id = Uuid::parse_str(&init_message.client_id)
            .map_err(|_| Status::invalid_argument("ClientId must be a GUID"))?
            .to_string();
        let session = wait_for_session(&self.state, &id, Duration::from_secs(60))
            .await
            .ok_or_else(|| Status::not_found("Session not found"))?;
        if !session.app_key.is_empty()
            && !app_key.as_deref().is_some_and(|supplied| {
                constant_time_eq(supplied.as_bytes(), session.app_key.as_bytes())
            })
        {
            return Err(Status::permission_denied("Not this session's app"));
        }
        *session.html_host_path.write().await = init.html_host_path;
        let (tx, rx) = mpsc::channel(128);
        *session.file_tx.write().await = Some(tx.clone());
        self.state
            .grpc_streams
            .fetch_add(1, std::sync::atomic::Ordering::Relaxed);

        let session_reader = session.clone();
        let state_close = self.state.clone();
        tokio::spawn(async move {
            let mut closed_rx = session_reader.closed_tx.subscribe();
            loop {
                if *closed_rx.borrow() {
                    break;
                }
                tokio::select! {
                    changed = closed_rx.changed() => {
                        if changed.is_err() || *closed_rx.borrow() {
                            break;
                        }
                    }
                    msg = inbound.message() => match msg {
                        Ok(Some(response)) => process_client_response(&session_reader, response).await,
                        Ok(None) => break,
                        Err(error) => {
                            if *session_reader.closed_tx.borrow() || is_benign_stream_disconnect(&error) {
                                debug!(session_id = %session_reader.id, %error, "file stream closed by peer");
                            } else {
                                warn!(session_id = %session_reader.id, %error, "file stream read failed");
                            }
                            break;
                        }
                    }
                }
            }
            shutdown_session_if_current(
                &state_close,
                &session_reader.id,
                &session_reader,
                "file-stream-closed",
            )
            .await;
            *session_reader.file_tx.write().await = None;
            session_reader.pending.lock().await.clear();
            info!(session_id = %session_reader.id, "file stream disconnected");
        });

        Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx).map(Ok))))
    }

    async fn send_message(
        &self,
        request: Request<SendMessageRequest>,
    ) -> Result<GrpcResponse<SendMessageResponse>, Status> {
        let app_key = request
            .metadata()
            .get("x-app-key")
            .and_then(|v| v.to_str().ok())
            .map(str::to_owned);
        let request = request.into_inner();
        let session = self.state.sessions.read().await.get(&request.id).cloned();
        let Some(session) = session else {
            return Ok(GrpcResponse::new(SendMessageResponse {
                id: request.id,
                success: false,
            }));
        };
        if !session.app_key.is_empty() && app_key.as_deref() != Some(session.app_key.as_str()) {
            return Err(Status::permission_denied("Not this session's app"));
        }
        // The app's answer to an app message is for the relay (AppMessageIPC.Send), never for the session's browsers.
        if let Some(reply) = request.message.strip_prefix(APP_REPLY_PREFIX) {
            deliver_app_reply(&session, reply).await;
            return Ok(GrpcResponse::new(SendMessageResponse {
                id: request.id,
                success: true,
            }));
        }
        let message = StringRequest {
            id: request.id.clone(),
            request: request.message,
        };
        {
            let mut history = session.message_history.lock().await;
            if session.enable_mirrors {
                if !message.request.starts_with("EndInvokeDotNet") {
                    history.push(message.clone());
                }
                let _ = session.browser_messages.send(message);
            } else if session.browser_messages.receiver_count() == 0 {
                // Buffer startup messages that arrive before the primary browser opens ReceiveMessage.
                history.push(message);
            } else {
                let _ = session.browser_messages.send(message);
            }
        }
        Ok(GrpcResponse::new(SendMessageResponse {
            id: request.id,
            success: true,
        }))
    }

    async fn shutdown(
        &self,
        request: Request<IdMessageRequest>,
    ) -> Result<GrpcResponse<()>, Status> {
        let app_key = request
            .metadata()
            .get("x-app-key")
            .and_then(|v| v.to_str().ok())
            .map(str::to_owned);
        let id = request.into_inner().id;
        let session = self.state.sessions.read().await.get(&id).cloned();
        if let Some(session) = session {
            if !session.app_key.is_empty() && app_key.as_deref() != Some(session.app_key.as_str()) {
                return Err(Status::permission_denied("Not this session's app"));
            }
            shutdown_session_if_current(&self.state, &id, &session, "app-shutdown").await;
        }
        Ok(GrpcResponse::new(()))
    }

    async fn get_ids(
        &self,
        _request: Request<()>,
    ) -> Result<GrpcResponse<IdArrayResponse>, Status> {
        if self.state.authorization_enabled {
            return Err(Status::permission_denied(
                "Session listing is disabled when authorization is enabled.",
            ));
        }
        let mut ids = IdArrayResponse::default();
        ids.responses
            .extend(self.state.sessions.read().await.keys().cloned());
        Ok(GrpcResponse::new(ids))
    }

    async fn ping(
        &self,
        request: Request<Streaming<PingMessageRequest>>,
    ) -> Result<GrpcResponse<Self::PingStream>, Status> {
        let app_key = request
            .metadata()
            .get("x-app-key")
            .and_then(|value| value.to_str().ok())
            .map(ToOwned::to_owned);
        let mut inbound = request.into_inner();
        let (tx, rx) = mpsc::channel(8);
        let state = self.state.clone();
        tokio::spawn(async move {
            let mut bound_id: Option<String> = None;
            let mut bound_session: Option<Arc<Session>> = None;
            let mut closed_rx: Option<tokio::sync::watch::Receiver<bool>> = None;
            let ping_timeout = Duration::from_secs(60);
            loop {
                let next_msg = tokio::time::timeout(ping_timeout, inbound.message()).await;
                let message = match next_msg {
                    Ok(Ok(Some(message))) => message,
                    Err(_) => {
                        if let Some(ref id) = bound_id {
                            let _ = tx
                                .send(Ok(PingMessageResponse {
                                    id: id.clone(),
                                    cancelled: true,
                                }))
                                .await;
                        }
                        break;
                    }
                    Ok(Ok(None)) | Ok(Err(_)) => break,
                };
                if let Some(ref existing) = bound_id {
                    if existing != &message.id {
                        let _ = tx
                            .send(Err(Status::permission_denied(
                                "Ping stream is bound to a different session.",
                            )))
                            .await;
                        break;
                    }
                } else {
                    let Some(session) =
                        wait_for_session(&state, &message.id, Duration::from_secs(60)).await
                    else {
                        let _ = tx
                            .send(Err(Status::not_found("Session not found.")))
                            .await;
                        break;
                    };
                    if !session.app_key.is_empty()
                        && !app_key.as_deref().is_some_and(|supplied| {
                            constant_time_eq(supplied.as_bytes(), session.app_key.as_bytes())
                        })
                    {
                        let _ = tx
                            .send(Err(Status::permission_denied("Invalid app key.")))
                            .await;
                        break;
                    }
                    if message.initialize {
                        session
                            .ping_active
                            .store(true, std::sync::atomic::Ordering::Relaxed);
                    }
                    closed_rx = Some(session.closed_tx.subscribe());
                    bound_session = Some(session);
                    bound_id = Some(message.id.clone());
                }
                if let Some(ref mut rx_closed) = closed_rx {
                    if *rx_closed.borrow() {
                        break;
                    }
                    let interval = state.ping_interval;
                    tokio::select! {
                        _ = tokio::time::sleep(interval) => {}
                        _ = rx_closed.changed() => {
                            break;
                        }
                    }
                }
                let response = PingMessageResponse {
                    id: message.id,
                    cancelled: false,
                };
                if tx.send(Ok(response)).await.is_err() {
                    break;
                }
            }
            if let (Some(id), Some(session)) = (bound_id, bound_session) {
                session
                    .ping_active
                    .store(false, std::sync::atomic::Ordering::Relaxed);
                shutdown_session_if_current(&state, &id, &session, "ping-ended").await;
            }
        });
        Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx))))
    }
}

/// An id a browser sent, fit for the log: anyone can call, so text that is not a GUID is left out.
fn logged_id(id: &str) -> String {
    if id.len() < 20 { return id.to_owned(); }
    Uuid::parse_str(id).map_or_else(|_| "(not a GUID)".into(), |id| id.to_string())
}

/// Why a browser's page stays blank or read-only. Information, not a warning: callers who are not signed in must not be
/// able to push real warnings out of the relay's event log.
fn log_stream_refused(session_id: &str, client_id: &str, reason: &str) {
    info!(session_id = %logged_id(session_id), client_id = %logged_id(client_id), reason, "browser stream refused");
}

struct BrowserService {
    state: AppState,
}

#[tonic::async_trait]
impl BrowserIpc for BrowserService {
    type ReceiveMessageStream = BrowserOutbound;

    async fn receive_message(
        &self,
        request: Request<ReceiveMessageRequest>,
    ) -> Result<GrpcResponse<Self::ReceiveMessageStream>, Status> {
        let metadata = request.metadata().clone();
        let request = request.into_inner();
        let session = wait_for_session(&self.state, &request.id, Duration::from_secs(60))
            .await
            .ok_or_else(|| {
                log_stream_refused(&request.id, &request.client_id, "session not found");
                Status::not_found("Session not found")
            })?;
        if !browser_call_allowed(
            &self.state,
            &metadata,
            &session,
            Some(&request.owner_token),
            None,
            None,
        )
        .await
        {
            // The reason only: never the ticket, the owner token or the client key.
            let reason = if remote_ticket_from_metadata(&metadata).is_none() {
                "no sign-in ticket"
            } else {
                "the sign-in ticket is not valid for this session's group"
            };
            log_stream_refused(&session.id, &request.client_id, reason);
            return Err(Status::permission_denied(
                "Sign in to a group that may open this session.",
            ));
        }
        if request.client_id.trim().is_empty() {
            log_stream_refused(&session.id, "", "no client id");
            return Err(Status::invalid_argument("ClientId cannot be empty"));
        }
        let signed_in_name = remote_ticket_from_metadata(&metadata)
            .and_then(|ticket| {
                self.state
                    .ticket_secret
                    .as_deref()
                    .and_then(|secret| read_remote_ticket(&ticket, secret))
            })
            .map(|payload| payload.name)
            .unwrap_or_default();
        {
            let mut clients = session.clients.lock().await;
            if clients
                .get(&request.client_id)
                .is_some_and(|c| c.key != request.client_key)
            {
                log_stream_refused(&session.id, &request.client_id, "the client id is in use with another key");
                let (_tx, rx) = mpsc::channel(1);
                return Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx))));
            }
            let entry = clients
                .entry(request.client_id.clone())
                .or_insert_with(|| BrowserClient {
                    key: request.client_key.clone(),
                    owner: false,
                    join_order: session
                        .next_join_order
                        .fetch_add(1, std::sync::atomic::Ordering::Relaxed),
                    user_name: signed_in_name.clone(),
                    active_streams: 0,
                });
            entry.active_streams += 1;
            if entry.user_name.is_empty() && !signed_in_name.is_empty() {
                entry.user_name = signed_in_name;
            }
        }
        let is_owner = request.is_owner
            && (session.owner_key.is_empty() || {
                let expected = session.owner_token.read().await;
                secret_matches(&expected, &request.owner_token)
            });
        if is_owner {
            *session.owner_client_id.write().await = request.client_id.clone();
            if let Some(client) = session.clients.lock().await.get_mut(&request.client_id) {
                client.owner = true;
            }
        }
        info!(
            session_id = %session.id,
            client_id = %logged_id(&request.client_id),
            owner = is_owner,
            "browser stream opened"
        );
        let (history, mut messages) = {
            let mut history = session.message_history.lock().await;
            let mut snapshot = if session.enable_mirrors {
                history.clone()
            } else {
                // Drain any startup messages buffered before the primary browser subscribed.
                std::mem::take(&mut *history)
            };
            if session.enable_mirrors {
                if let Some(scroll) = session.latest_scroll.lock().await.clone() {
                    snapshot.push(scroll);
                }
            }
            (snapshot, session.browser_messages.subscribe())
        };
        let mut closed_rx = session.closed_tx.subscribe();
        {
            let _control = session.control_change.lock().await;
            let current_primary = session.primary_client_id.read().await.clone();
            if is_owner
                && !session
                    .owner_control_initialized
                    .swap(true, std::sync::atomic::Ordering::AcqRel)
            {
                if current_primary.is_empty() || current_primary == request.client_id {
                    *session.primary_client_id.write().await = request.client_id.clone();
                    broadcast_primary_changed(&session, &request.client_id).await;
                } else {
                    set_primary(&session, &request.client_id).await;
                }
            }
        }
        broadcast_participants(&session).await;
        let (tx, rx) = mpsc::channel(256);
        let state_for_stream = self.state.clone();
        let stream_id = request.id.clone();
        let client_id = request.client_id.clone();
        let session_for_stream = session.clone();
        tokio::spawn(async move {
            let mut closed = *closed_rx.borrow();
            for message in history {
                if closed {
                    break;
                }
                let primary = session_for_stream.primary_client_id.read().await;
                let is_primary = *primary == client_id || primary.is_empty();
                drop(primary);
                if !is_primary && (!session_for_stream.enable_mirrors || message.request.contains("EndInvokeDotNet")) {
                    continue;
                }
                if tx.send(Ok(message)).await.is_err() {
                    closed = true;
                    break;
                }
            }
            while !closed {
                tokio::select! {
                    _ = tx.closed() => break,
                    changed = closed_rx.changed() => {
                        if changed.is_err() || *closed_rx.borrow() {
                            break;
                        }
                    }
                    message = messages.recv() => match message {
                        Ok(message) => {
                            let primary = session_for_stream.primary_client_id.read().await;
                            let is_primary = *primary == client_id || primary.is_empty();
                            drop(primary);
                            let is_control_event = message.request.starts_with("primaryChanged:")
                                || message.request.starts_with("participants:")
                                || message.request.starts_with("restarting:");
                            if !is_primary && !is_control_event && (!session_for_stream.enable_mirrors || message.request.contains("EndInvokeDotNet")) {
                                continue;
                            }
                            if tx.send(Ok(message)).await.is_err() {
                                break;
                            }
                        }
                        Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => continue,
                        Err(_) => break,
                    }
                }
            }
            let remaining_streams = {
                let mut clients = session_for_stream.clients.lock().await;
                if let Some(entry) = clients.get_mut(&client_id) {
                    entry.active_streams = entry.active_streams.saturating_sub(1);
                    entry.active_streams
                } else {
                    0
                }
            };
            info!(
                session_id = %session_for_stream.id,
                client_id = %logged_id(&client_id),
                remaining_streams,
                "browser stream closed"
            );
            if remaining_streams > 0 {
                return;
            }
            if !session_continues_without(&session_for_stream, &client_id).await {
                // On a browser reload, Chromium closes the gRPC-Web stream concurrently with
                // issuing GET /{id}/...; give nested_refresh/root_page a brief window to set
                // restart_requested and send "refreshed:" before we send "shutdown:".
                if !session_for_stream
                    .restart_requested
                    .load(std::sync::atomic::Ordering::Acquire)
                {
                    let mut closed_rx = session_for_stream.closed_tx.subscribe();
                    let _ = tokio::time::timeout(PRIMARY_STREAM_RESTART_HANDOFF, async {
                        tokio::select! {
                            _ = session_for_stream.restart_requested_notify.notified() => {}
                            _ = closed_rx.wait_for(|closed| *closed) => {}
                        }
                    })
                    .await;
                }
                // Asked again after the wait: the owner, or this same browser, may have come back meanwhile.
                if !session_for_stream
                    .restart_requested
                    .load(std::sync::atomic::Ordering::Acquire)
                    && !session_continues_without(&session_for_stream, &client_id).await
                {
                    shutdown_session_if_current(
                        &state_for_stream,
                        &stream_id,
                        &session_for_stream,
                        "primary-disconnected",
                    )
                    .await;
                }
            }
            broadcast_participants(&session_for_stream).await;
        });
        Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx))))
    }

    async fn send_message(
        &self,
        request: Request<SendSequenceMessageRequest>,
    ) -> Result<GrpcResponse<SendMessageResponse>, Status> {
        let remote_ip = request
            .remote_addr()
            .map(|addr| addr.ip().to_string())
            .unwrap_or_else(|| "127.0.0.1".into());
        let metadata = request.metadata().clone();
        let request = request.into_inner();
        let session = if request.is_primary && request.sequence == 1 {
            wait_for_session(&self.state, &request.id, Duration::from_secs(60)).await
        } else {
            self.state.sessions.read().await.get(&request.id).cloned()
        };
        let Some(session) = session else {
            return Ok(GrpcResponse::new(SendMessageResponse {
                id: request.id,
                success: false,
            }));
        };
        let ticket_payload = remote_ticket_from_metadata(&metadata).and_then(|ticket| {
            self.state
                .ticket_secret
                .as_deref()
                .and_then(|secret| read_remote_ticket(&ticket, secret))
        });
        if request.is_primary && session.primary_client_id.read().await.is_empty() {
            if request.client_id.trim().is_empty()
                || !browser_call_allowed(&self.state, &metadata, &session, None, None, None).await
            {
                return Ok(GrpcResponse::new(SendMessageResponse {
                    id: request.id,
                    success: false,
                }));
            }
            let pinned_controller = session.controller_user_id.read().await.clone();
            if let Some(ref pinned_uid) = pinned_controller {
                let owner_cookie_valid = cookie_value_from_metadata(
                    &metadata,
                    &format!("rbwv-owner-{}", session.id),
                )
                .is_some_and(|cookie| {
                    let expected = session.owner_token.try_read();
                    expected.is_ok_and(|tok| secret_matches(&tok, &cookie))
                });
                let caller_matches = ticket_payload
                    .as_ref()
                    .is_some_and(|p| p.oid == *pinned_uid);
                if !caller_matches && !owner_cookie_valid {
                    return Ok(GrpcResponse::new(SendMessageResponse {
                        id: request.id,
                        success: false,
                    }));
                }
            }
            let _control = session.control_change.lock().await;
            if session.primary_client_id.read().await.is_empty() {
                let mut clients = session.clients.lock().await;
                if clients
                    .get(&request.client_id)
                    .is_some_and(|client| client.key != request.client_key)
                {
                    return Ok(GrpcResponse::new(SendMessageResponse {
                        id: request.id,
                        success: false,
                    }));
                }
                let display_name = ticket_payload
                    .as_ref()
                    .map(|p| p.name.clone())
                    .unwrap_or_default();
                let entry = clients
                    .entry(request.client_id.clone())
                    .or_insert_with(|| BrowserClient {
                        key: request.client_key.clone(),
                        owner: false,
                        join_order: session
                            .next_join_order
                            .fetch_add(1, std::sync::atomic::Ordering::Relaxed),
                        user_name: display_name.clone(),
                        active_streams: 0,
                    });
                if entry.user_name.is_empty() && !display_name.is_empty() {
                    entry.user_name = display_name;
                }
                drop(clients);
                *session.primary_client_id.write().await = request.client_id.clone();
                if let Some(ref payload) = ticket_payload {
                    if !payload.oid.trim().is_empty() {
                        *session.controller_user_id.write().await = Some(payload.oid.clone());
                        let mut controllers = self.state.session_controllers.lock().await;
                        let now = Instant::now();
                        controllers
                            .retain(|_, (at, _)| now.duration_since(*at) < Duration::from_secs(600));
                        controllers.insert(session.id.clone(), (now, payload.oid.clone()));
                    }
                }
                broadcast_participants(&session).await;
            }
        }
        let primary = session.primary_client_id.read().await.clone();
        if primary != request.client_id {
            return Ok(GrpcResponse::new(SendMessageResponse {
                id: request.id,
                success: true,
            }));
        }
        let client_valid = session
            .clients
            .lock()
            .await
            .get(&request.client_id)
            .is_some_and(|client| client.key == request.client_key);
        if !client_valid {
            return Ok(GrpcResponse::new(SendMessageResponse {
                id: request.id,
                success: false,
            }));
        }
        let mut sequence = session.sequence.lock().await;
        if *session.primary_client_id.read().await != request.client_id {
            return Ok(GrpcResponse::new(SendMessageResponse {
                id: request.id,
                success: true,
            }));
        }
        if request.sequence < sequence.0 {
            return Ok(GrpcResponse::new(SendMessageResponse {
                id: request.id,
                success: true,
            }));
        }
        if request.sequence > sequence.0 {
            sequence
                .1
                .entry(request.sequence)
                .or_insert(request.clone());
            return Ok(GrpcResponse::new(SendMessageResponse {
                id: request.id,
                success: true,
            }));
        }
        let id = request.id.clone();
        let mut next = Some(request);
        while let Some(mut message) = next {
            if message.message.starts_with("mirror-scroll:") {
                let scroll = StringRequest {
                    id: id.clone(),
                    request: message.message,
                };
                if session.enable_mirrors {
                    *session.latest_scroll.lock().await = Some(scroll.clone());
                }
                let _ = session.browser_messages.send(scroll);
            } else {
                if message.message == "connected:" {
                    let display_name = session
                        .clients
                        .lock()
                        .await
                        .get(&message.client_id)
                        .map(|c| c.user_name.clone())
                        .filter(|n| !n.is_empty())
                        .or_else(|| ticket_payload.as_ref().map(|p| p.name.clone()))
                        .unwrap_or_default();
                    message.message = format!("connected:{remote_ip}|{display_name}");
                    let captured = session.captured_cookies.read().await.clone();
                    if !captured.trim().is_empty() && captured.trim().starts_with('{') {
                        message.cookies = captured;
                    } else if self.state.authorization_enabled && !message.cookies.is_empty() {
                        let filtered = filter_cookies_for_client(&message.cookies);
                        message.cookies = if filtered.starts_with('{') {
                            filtered
                        } else {
                            "{}".to_owned()
                        };
                    } else if message.cookies.trim().is_empty() {
                        message.cookies = "{}".to_owned();
                    }
                }
                if session
                    .create_tx
                    .send(Ok(WebMessageResponse {
                        response: message.message,
                        url: message.url,
                        cookies: message.cookies,
                    }))
                    .await
                    .is_err()
                {
                    return Ok(GrpcResponse::new(SendMessageResponse {
                        id,
                        success: false,
                    }));
                }
            }
            sequence.0 = sequence.0.wrapping_add(1);
            let next_sequence = sequence.0;
            next = sequence.1.remove(&next_sequence);
        }
        Ok(GrpcResponse::new(SendMessageResponse { id, success: true }))
    }

    async fn set_primary(
        &self,
        request: Request<SetPrimaryRequest>,
    ) -> Result<GrpcResponse<()>, Status> {
        let metadata = request.metadata().clone();
        let request = request.into_inner();
        let Some(session) = self.state.sessions.read().await.get(&request.id).cloned() else {
            return Ok(GrpcResponse::new(()));
        };
        if !browser_call_allowed(
            &self.state,
            &metadata,
            &session,
            None,
            Some(&request.client_id),
            Some(&request.client_key),
        )
        .await
        {
            warn!(
                id = %request.id,
                requester = %request.client_id,
                target = %request.target,
                "SetPrimary refused: not authorized for this session"
            );
            return Ok(GrpcResponse::new(()));
        }
        let valid = session
            .clients
            .lock()
            .await
            .get(&request.client_id)
            .is_some_and(|client| client.key == request.client_key);
        let owner = session.owner_client_id.read().await.clone();
        let current = session.primary_client_id.read().await.clone();
        let lent_by = session.lent_by.read().await.clone();
        let allowed = valid
            && (request.client_id == current
                || (request.client_id == owner && request.target == owner)
                || (request.client_id == lent_by
                    && request.target == lent_by
                    && current == owner
                    && !owner.is_empty()));
        let target_connected = session.clients.lock().await.contains_key(&request.target);
        if !allowed {
            info!(
                id = %request.id,
                requester = %request.client_id,
                target = %request.target,
                current = %current,
                owner = %owner,
                valid = valid,
                "SetPrimary denied"
            );
            return Ok(GrpcResponse::new(()));
        }
        if !target_connected {
            info!(
                id = %request.id,
                target = %request.target,
                "SetPrimary target not attached"
            );
            return Ok(GrpcResponse::new(()));
        }
        if request.target != current {
            let _control = session.control_change.lock().await;
            let current = session.primary_client_id.read().await.clone();
            let owner = session.owner_client_id.read().await.clone();
            let lent_by = session.lent_by.read().await.clone();
            let target_active = session
                .clients
                .lock()
                .await
                .get(&request.target)
                .is_some_and(|c| c.active_streams > 0);
            let still_allowed = valid
                && target_active
                && (request.client_id == current
                    || (request.client_id == owner && request.target == owner)
                    || (request.client_id == lent_by
                        && request.target == lent_by
                        && current == owner
                        && !owner.is_empty()));
            if still_allowed && request.target != current {
                *session.lent_by.write().await = if request.client_id == current
                    && request.client_id != owner
                    && request.target == owner
                {
                    request.client_id.clone()
                } else {
                    String::new()
                };
                set_primary(&session, &request.target).await;
                broadcast_participants(&session).await;
                info!(
                    id = %request.id,
                    requester = %request.client_id,
                    target = %request.target,
                    "SetPrimary transferred control"
                );
            }
        }
        Ok(GrpcResponse::new(()))
    }

    async fn restart(&self, request: Request<RestartRequest>) -> Result<GrpcResponse<()>, Status> {
        let metadata = request.metadata().clone();
        let request = request.into_inner();
        let Some(session) = self.state.sessions.read().await.get(&request.id).cloned() else {
            return Ok(GrpcResponse::new(()));
        };
        if !browser_call_allowed(
            &self.state,
            &metadata,
            &session,
            None,
            Some(&request.client_id),
            Some(&request.client_key),
        )
        .await
        {
            return Ok(GrpcResponse::new(()));
        }
        let valid = session
            .clients
            .lock()
            .await
            .get(&request.client_id)
            .is_some_and(|client| client.key == request.client_key);
        let owner = session.owner_client_id.read().await.clone();
        let primary = session.primary_client_id.read().await.clone();
        if valid
            && (request.client_id == owner || request.client_id == primary)
            && !session
                .restart_requested
                .swap(true, std::sync::atomic::Ordering::AcqRel)
        {
            session.restart_requested_notify.notify_one();
            let _ = session.browser_messages.send(StringRequest {
                id: request.id.clone(),
                request: "restarting:".into(),
            });
            let _ = session
                .create_tx
                .send(Ok(WebMessageResponse {
                    response: "refreshed:".into(),
                    url: String::new(),
                    cookies: String::new(),
                }))
                .await;
            let sessions = self.state.sessions.clone();
            let client_events = self.state.client_events.clone();
            let session_id = request.id.clone();
            let restarting_session = session.clone();
            tokio::spawn(async move {
                let mut closed_rx = restarting_session.closed_tx.subscribe();
                let wait = async {
                    while !*closed_rx.borrow() {
                        if closed_rx.changed().await.is_err() {
                            break;
                        }
                    }
                };
                if tokio::time::timeout(Duration::from_secs(30), wait)
                    .await
                    .is_err()
                {
                    let mut sessions = sessions.write().await;
                    let removed = if sessions
                        .get(&session_id)
                        .is_some_and(|current| Arc::ptr_eq(current, &restarting_session))
                    {
                        sessions.remove(&session_id);
                        true
                    } else {
                        false
                    };
                    drop(sessions);
                    let _ = restarting_session.closed_tx.send(true);
                    if removed {
                        let _ = client_events.send(());
                    }
                }
            });
        }
        Ok(GrpcResponse::new(()))
    }
}

async fn broadcast_participants(session: &Session) {
    let owner = session.owner_client_id.read().await.clone();
    let primary = session.primary_client_id.read().await.clone();
    let lent_by = session.lent_by.read().await.clone();
    let clients = session.clients.lock().await;
    let mut ordered = clients.iter().collect::<Vec<_>>();
    ordered.sort_by_key(|(_, client)| client.join_order);
    let participants = ordered
        .into_iter()
        .map(|(id, client)| {
            let mut participant = serde_json::json!({
                "id": id,
                "owner": client.owner || id == &owner,
                "primary": id == &primary,
                "name": client.user_name
            });
            if id == &lent_by && !lent_by.is_empty() && primary == owner {
                participant["lender"] = serde_json::json!(true);
            }
            participant
        })
        .collect::<Vec<_>>();
    drop(clients);
    let roster = format!(
        "participants:{}",
        serde_json::to_string(&participants).unwrap_or_else(|_| "[]".into())
    );
    let _ = session.browser_messages.send(StringRequest {
        id: session.id.clone(),
        request: roster.clone(),
    });
    if session.participant_events {
        let _ = session.create_tx.try_send(Ok(WebMessageResponse {
            response: roster,
            url: String::new(),
            cookies: String::new(),
        }));
    }
}

async fn broadcast_primary_changed(session: &Session, target: &str) {
    let _ = session.browser_messages.send(StringRequest {
        id: session.id.clone(),
        request: format!("primaryChanged:{target}"),
    });
}

async fn set_primary(session: &Session, target: &str) {
    *session.primary_client_id.write().await = target.to_owned();
    *session.sequence.lock().await = (1, BTreeMap::new());
    broadcast_primary_changed(session, target).await;
}

/// Whether the session goes on after a browser's last stream closed: it has ended already, the browser is back, someone else
/// holds control, or the connected owner is given control back here. A browser that is really gone leaves the roster.
/// Decided under the control-change lock, so a hand-off in progress finishes first.
async fn session_continues_without(session: &Session, client_id: &str) -> bool {
    let _control = session.control_change.lock().await;
    if *session.closed_tx.borrow() {
        return true;
    }
    let is_primary = *session.primary_client_id.read().await == client_id;
    let owner = session.owner_client_id.read().await.clone();
    {
        let mut clients = session.clients.lock().await;
        if clients
            .get(client_id)
            .is_some_and(|client| client.active_streams > 0)
        {
            return true;
        }
        let owner_takes_over = owner != client_id
            && clients
                .get(&owner)
                .is_some_and(|client| client.active_streams > 0);
        if is_primary && !owner_takes_over {
            return false;
        }
        if owner != client_id {
            clients.remove(client_id);
        }
    }
    if is_primary {
        session.lent_by.write().await.clear();
        set_primary(session, &owner).await;
    }
    true
}

async fn process_client_response(session: &Session, response: ClientFileReadResponse) {
    if response.client_id != session.id {
        return;
    }
    let Some(kind) = response.response else {
        return;
    };
    match kind {
        FileClientResponse::Metadata(metadata) => {
            let mut pending = session.pending.lock().await;
            if let Some(Pending::Metadata(sender)) = pending.remove(&response.request_id) {
                session
                    .total_files_read
                    .fetch_add(1, std::sync::atomic::Ordering::Relaxed);
                let _ = sender.send(metadata);
            }
        }
        FileClientResponse::FileData(FileData { file_chunk }) => {
            let sender = {
                let mut pending = session.pending.lock().await;
                if file_chunk.is_empty() {
                    match pending.remove(&response.request_id) {
                        Some(Pending::FileData(sender)) => Some(sender),
                        _ => None,
                    }
                } else {
                    match pending.get(&response.request_id) {
                        Some(Pending::FileData(sender)) => Some(sender.clone()),
                        _ => None,
                    }
                }
            };
            if let Some(sender) = sender {
                if !file_chunk.is_empty() {
                    session
                        .total_bytes_read
                        .fetch_add(file_chunk.len() as i64, std::sync::atomic::Ordering::Relaxed);
                }
                let _ = sender.send(Bytes::from(file_chunk)).await;
            }
        }
        FileClientResponse::Init(_) => {}
    }
}

// ---- App messages (AppMessageIPC) ----
// A caller (the admin site, a bot, a test) asks a connected app to do something and gets one reply. The request goes down the app's
// CreateWebView stream as "appMessage:" + AppMessageEnvelope (protobuf JSON); the app answers with WebViewIPC.SendMessage
// "appReply:" + AppReplyEnvelope, which the relay keeps for itself. Nobody needs control of the session. Mirrors the C# relay's
// AppMessageService and AppMessageWire.

const APP_MESSAGE_PREFIX: &str = "appMessage:";
const APP_REPLY_PREFIX: &str = "appReply:";
const APP_MESSAGE_MAX_PAYLOAD: usize = 1024 * 1024;
const APP_MESSAGE_MAX_NAME: usize = 128;
const APP_MESSAGE_MAX_PENDING: usize = 64;
const APP_MESSAGE_DEFAULT_TIMEOUT: Duration = Duration::from_secs(30);
const APP_MESSAGE_MAX_TIMEOUT: Duration = Duration::from_secs(300);

/// The envelope the app reads after "appMessage:" (protobuf JSON names, as Google.Protobuf's JsonFormatter writes them).
#[derive(serde::Serialize)]
#[serde(rename_all = "camelCase")]
struct AppMessageEnvelope<'a> {
    correlation_id: &'a str,
    name: &'a str,
    #[serde(skip_serializing_if = "str::is_empty")]
    caller: &'a str,
    #[serde(skip_serializing_if = "str::is_empty")]
    payload: &'a str,
}

/// The app's answer after "appReply:". JsonFormatter leaves out default values, so every field may be missing.
#[derive(serde::Deserialize, Default, Debug, Clone, PartialEq)]
#[serde(default)]
struct AppReplyEnvelope {
    #[serde(rename = "correlationId", alias = "correlation_id")]
    correlation_id: String,
    ok: bool,
    payload: String,
    error: String,
    message: String,
}

fn app_message_name_is_valid(name: &str) -> bool {
    !name.is_empty() && name.len() <= APP_MESSAGE_MAX_NAME && name.chars().all(|c| c > ' ' && c <= '~')
}

fn app_message_failed(error: &str, message: &str) -> AppMessageReply {
    AppMessageReply {
        ok: false,
        payload: String::new(),
        error: error.to_owned(),
        message: message.to_owned(),
    }
}

fn app_message_timeout(timeout_ms: u32) -> Duration {
    if timeout_ms == 0 {
        APP_MESSAGE_DEFAULT_TIMEOUT
    } else {
        Duration::from_millis(u64::from(timeout_ms)).min(APP_MESSAGE_MAX_TIMEOUT)
    }
}

/// Hands the app's reply to the caller waiting on its correlation id. Replies nobody waits for (late, or unreadable) are dropped.
async fn deliver_app_reply(session: &Session, json: &str) {
    let Ok(reply) = serde_json::from_str::<AppReplyEnvelope>(json) else {
        warn!(session_id = %session.id, "app reply could not be read");
        return;
    };
    if let Some(waiter) = session.app_replies.lock().await.remove(&reply.correlation_id) {
        let _ = waiter.send(reply);
    }
}

/// Who is asking, as the app will be told, or None when they may not use the session. Without authorization every call gets
/// through (as the browser calls do). Otherwise: a relay ticket for the session's group (the rule for its pages), or a caller the
/// relay authority scopes to that group, or an unscoped caller it lets run unattended sessions (service, admin key).
async fn app_message_caller(state: &AppState, metadata: &tonic::metadata::MetadataMap, session: &Session) -> Option<String> {
    if !state.authorization_enabled {
        return Some(String::new());
    }
    if let (Some(ticket), Some(secret)) = (remote_ticket_from_metadata(metadata), state.ticket_secret.as_deref()) {
        if let Some(payload) = read_remote_ticket(&ticket, secret) {
            if payload.groups.iter().any(|group| group == &session.group) {
                return Some(payload.name.trim().to_owned());
            }
        }
    }
    let access = authorize_agent_admin(state, metadata, false).await.ok()?;
    let allowed = match access.group_scope.as_deref() {
        Some(group) => group.eq_ignore_ascii_case(&session.group),
        None => access.admin_key_valid,
    };
    allowed.then(|| access.user_name.unwrap_or_else(|| "service".to_owned()))
}

struct AppMessageService {
    state: AppState,
}

#[tonic::async_trait]
impl AppMessageIpc for AppMessageService {
    async fn send(&self, request: Request<AppMessageRequest>) -> Result<GrpcResponse<AppMessageReply>, Status> {
        let metadata = request.metadata().clone();
        let request = request.into_inner();
        if request.id.trim().is_empty() || !app_message_name_is_valid(&request.name) {
            return Ok(GrpcResponse::new(app_message_failed("invalid_argument", "A session id and a message name are required.")));
        }
        if request.payload.len() > APP_MESSAGE_MAX_PAYLOAD {
            return Ok(GrpcResponse::new(app_message_failed(
                "too_large",
                &format!("The payload is over {APP_MESSAGE_MAX_PAYLOAD} characters."),
            )));
        }
        let session = self.state.sessions.read().await.get(&request.id).cloned();
        let Some(session) = session else {
            return Ok(GrpcResponse::new(app_message_failed("not_found", "No session has that id.")));
        };
        let Some(caller) = app_message_caller(&self.state, &metadata, &session).await else {
            warn!(session_id = %request.id, name = %request.name, "app message refused: the caller may not use this session");
            return Ok(GrpcResponse::new(app_message_failed("not_allowed", "You may not use this session.")));
        };
        if *session.closed_tx.borrow() {
            return Ok(GrpcResponse::new(app_message_failed("app_disconnected", "The app is not connected.")));
        }

        struct PendingAppReplyGuard {
            session: Arc<Session>,
            correlation_id: String,
        }

        impl Drop for PendingAppReplyGuard {
            fn drop(&mut self) {
                if let Ok(mut waiting) = self.session.app_replies.try_lock() {
                    waiting.remove(&self.correlation_id);
                }
            }
        }

        let correlation_id = Uuid::new_v4().simple().to_string();
        let (tx, rx) = oneshot::channel();
        {
            let mut waiting = session.app_replies.lock().await;
            waiting.retain(|_, sender| !sender.is_closed());
            if waiting.len() >= APP_MESSAGE_MAX_PENDING {
                return Ok(GrpcResponse::new(app_message_failed(
                    "too_many_requests",
                    &format!("{APP_MESSAGE_MAX_PENDING} messages are already waiting on this app."),
                )));
            }
            waiting.insert(correlation_id.clone(), tx);
        }
        let _pending_guard = PendingAppReplyGuard {
            session: session.clone(),
            correlation_id: correlation_id.clone(),
        };

        let envelope = AppMessageEnvelope {
            correlation_id: &correlation_id,
            name: &request.name,
            caller: &caller,
            payload: &request.payload,
        };
        let line = format!("{APP_MESSAGE_PREFIX}{}", serde_json::to_string(&envelope).unwrap_or_default());
        let timeout = app_message_timeout(request.timeout_ms);
        let sent = session
            .create_tx
            .send(Ok(WebMessageResponse {
                response: line,
                url: String::new(),
                cookies: String::new(),
            }))
            .await;
        let reply = if sent.is_err() {
            app_message_failed("app_disconnected", "The app's connection ended before it answered.")
        } else {
            let mut closed = session.closed_tx.subscribe();
            tokio::select! {
                answer = tokio::time::timeout(timeout, rx) => match answer {
                    Ok(Ok(reply)) => AppMessageReply { ok: reply.ok, payload: reply.payload, error: reply.error, message: reply.message },
                    Ok(Err(_)) => app_message_failed("app_disconnected", "The app's connection ended before it answered."),
                    Err(_) => {
                        info!(session_id = %request.id, name = %request.name, "app message timed out");
                        app_message_failed("timeout", &format!("The app did not answer within {} s.", timeout.as_secs_f64()))
                    }
                },
                _ = closed.wait_for(|closed| *closed) => app_message_failed("app_disconnected", "The app's connection ended before it answered."),
            }
        };
        session.app_replies.lock().await.remove(&correlation_id);
        Ok(GrpcResponse::new(reply))
    }
}

struct ClientService {
    state: AppState,
}

#[derive(Clone)]
struct RelayCallerScope {
    all: bool,
    groups: Vec<String>,
}

impl RelayCallerScope {
    fn sees(&self, group: &str) -> bool {
        self.all
            || self
                .groups
                .iter()
                .any(|allowed| allowed.eq_ignore_ascii_case(group))
    }
}

async fn resolve_relay_caller_scope(
    state: &AppState,
    metadata: &tonic::metadata::MetadataMap,
) -> Result<RelayCallerScope, Status> {
    if !state.authorization_enabled
        || has_valid_admin_key(
            state,
            metadata
                .get("x-admin-key")
                .and_then(|value| value.to_str().ok()),
        )
    {
        return Ok(RelayCallerScope {
            all: true,
            groups: vec!["hp".into(), "test".into()],
        });
    }
    let Some(ticket) = remote_ticket_from_metadata(metadata) else {
        return Err(Status::unauthenticated("Sign in to continue."));
    };
    let Some(payload) = state
        .ticket_secret
        .as_deref()
        .and_then(|secret| read_remote_ticket(&ticket, secret))
    else {
        return Err(Status::unauthenticated("Sign in to continue."));
    };
    if let (Some(authority), Some(secret)) = (&state.ticket_authority, &state.ticket_secret) {
        let request = state
            .http_client
            .post(format!(
                "{}/api/relay/agents/authorize",
                authority.trim_end_matches('/')
            ))
            .header("X-Relay-Secret", secret)
            .json(&TicketAuthorizeRequest {
                enrollment_key: None,
                ticket: Some(&ticket),
                agent_id: None,
                agent_token: None,
            })
            .send()
            .await;
        if let Ok(response) = request {
            if response.status().is_success() {
                if let Ok(access) = response.json::<TicketAuthorizeResponse>().await {
                    if access.accepted {
                        let unattended = access.unattended_authorized.unwrap_or_else(|| {
                            access.role.as_deref().is_none_or(|role| {
                                ["owner", "tech", "admin", "operator"]
                                    .iter()
                                    .any(|allowed| role.eq_ignore_ascii_case(allowed))
                            })
                        });
                        if access.group.is_empty() && unattended {
                            return Ok(RelayCallerScope {
                                all: true,
                                groups: payload.groups,
                            });
                        }
                        if !access.group.is_empty() {
                            return Ok(RelayCallerScope {
                                all: false,
                                groups: vec![access.group],
                            });
                        }
                    }
                }
            }
        }
    }
    Ok(RelayCallerScope {
        all: false,
        groups: payload.groups,
    })
}

fn client_list(
    sessions: &HashMap<String, Arc<Session>>,
    scope: &RelayCallerScope,
) -> ClientResponseList {
    let client_responses = sessions
        .values()
        .filter(|session| scope.sees(&session.group))
        .map(|session| ClientResponse {
            id: session.id.clone(),
            markup: session.markup.clone(),
            url: format!("/{}", session.id),
            state: if session.in_use.load(std::sync::atomic::Ordering::Relaxed) {
                ClientState::Connected as i32
            } else {
                ClientState::ShuttingDown as i32
            },
            group: session.group.clone(),
        })
        .collect();
    ClientResponseList { client_responses }
}

#[tonic::async_trait]
impl ClientIpc for ClientService {
    type GetClientsStream = ClientListOutbound;

    async fn get_clients(
        &self,
        request: Request<UserMessageRequest>,
    ) -> Result<GrpcResponse<Self::GetClientsStream>, Status> {
        let mut scope = resolve_relay_caller_scope(&self.state, request.metadata()).await?;
        if !self.state.authorization_enabled {
            scope.all = false;
        }
        // NoAuthorization's MockUserService grants these two groups to every caller.
        let mut events = self.state.client_events.subscribe();
        let initial = {
            let sessions = self.state.sessions.read().await;
            client_list(&sessions, &scope)
        };
        let (tx, rx) = mpsc::channel(8);
        let state = self.state.clone();
        tokio::spawn(async move {
            if tx.send(Ok(initial)).await.is_err() {
                return;
            }
            loop {
                tokio::select! {
                    _ = tx.closed() => break,
                    event = events.recv() => match event {
                        Ok(()) | Err(tokio::sync::broadcast::error::RecvError::Lagged(_)) => {
                            let sessions = state.sessions.read().await;
                            if tx.send(Ok(client_list(&sessions, &scope))).await.is_err() { break; }
                        }
                        Err(tokio::sync::broadcast::error::RecvError::Closed) => break,
                    }
                }
            }
        });
        Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx))))
    }

    async fn get_user_groups(
        &self,
        request: Request<UserRequest>,
    ) -> Result<GrpcResponse<UserResponse>, Status> {
        let scope = resolve_relay_caller_scope(&self.state, request.metadata()).await?;
        Ok(GrpcResponse::new(UserResponse {
            groups: scope.groups,
        }))
    }

    async fn get_server_status(
        &self,
        request: Request<()>,
    ) -> Result<GrpcResponse<ServerResponse>, Status> {
        let scope = resolve_relay_caller_scope(&self.state, request.metadata()).await?;
        if !scope.all && scope.groups.is_empty() {
            return Err(Status::permission_denied(
                "Sign in to see the relay's status.",
            ));
        }
        let sessions = self.state.sessions.read().await;
        let mut connection_responses = Vec::new();
        for session in sessions.values().filter(|s| scope.sees(&s.group)) {
            let mut task_responses = vec![
                TaskResponse {
                    name: "Browser".into(),
                    status: 3,
                },
                TaskResponse {
                    name: "Client".into(),
                    status: 3,
                },
            ];
            if !session.clients.lock().await.is_empty() {
                task_responses.push(TaskResponse {
                    name: "ProcessMessages".into(),
                    status: 3,
                });
            }
            if session.file_tx.read().await.is_some() {
                task_responses.push(TaskResponse {
                    name: "FileReader".into(),
                    status: 3,
                });
            }
            if session
                .ping_active
                .load(std::sync::atomic::Ordering::Relaxed)
            {
                task_responses.push(TaskResponse {
                    name: "Ping".into(),
                    status: 3,
                });
            }
            connection_responses.push(ConnectionResponse {
                id: session.id.clone(),
                task_responses,
                in_use: session.in_use.load(std::sync::atomic::Ordering::Relaxed),
                host_name: session.host_name.clone(),
                user_name: String::new(),
                time_connected: session.started.elapsed().as_secs_f64(),
                total_files_read: session
                    .total_files_read
                    .load(std::sync::atomic::Ordering::Relaxed),
                total_bytes_read: session
                    .total_bytes_read
                    .load(std::sync::atomic::Ordering::Relaxed),
                ..Default::default()
            });
        }
        let metrics = {
            let mut cached = self
                .state
                .process_metrics
                .lock()
                .expect("process metrics mutex poisoned");
            if cached.0.elapsed() >= Duration::from_secs(1) {
                *cached = (Instant::now(), process_metrics());
            }
            cached.1
        };
        let process_uptime = self.state.started.elapsed().as_secs_f64();
        Ok(GrpcResponse::new(ServerResponse {
            connection_responses,
            working_set: metrics.working_set,
            peak_working_set: metrics.peak_working_set,
            threads: metrics.threads,
            handles: metrics.handles,
            total_processor_time: metrics.total_processor_time,
            up_time: process_uptime,
            client_cache_enabled: self
                .state
                .client_cache
                .load(std::sync::atomic::Ordering::Relaxed),
            server_cache_enabled: self
                .state
                .server_cache
                .load(std::sync::atomic::Ordering::Relaxed),
            server_version: {
                let commit = option_env!("RELAY_GIT_COMMIT").unwrap_or("unknown");
                let short = &commit[..commit.len().min(7)];
                if short.is_empty() || short == "unknown" {
                    format!("Rust {}", env!("CARGO_PKG_VERSION"))
                } else {
                    format!("Rust {}+{}", env!("CARGO_PKG_VERSION"), short)
                }
            },
            ..Default::default()
        }))
    }

    async fn get_logged_events(
        &self,
        request: Request<()>,
    ) -> Result<GrpcResponse<LoggedEventResponse>, Status> {
        let scope = resolve_relay_caller_scope(&self.state, request.metadata()).await?;
        if !scope.all {
            return Err(Status::permission_denied(
                "Only a relay operator may do this.",
            ));
        }
        let entries = self
            .state
            .event_log
            .lock()
            .expect("event log mutex poisoned");
        Ok(GrpcResponse::new(LoggedEventResponse {
            event_responses: entries
                .iter()
                .rev()
                .map(|(time, messages)| {
                    let since_epoch = time.duration_since(UNIX_EPOCH).unwrap_or_default();
                    webview::EventResponse {
                        timestamp: Some(prost_types::Timestamp {
                            seconds: since_epoch.as_secs() as i64,
                            nanos: since_epoch.subsec_nanos() as i32,
                        }),
                        messages: messages.clone(),
                    }
                })
                .collect(),
        }))
    }

    async fn set_cache(&self, request: Request<CacheRequest>) -> Result<GrpcResponse<()>, Status> {
        let scope = resolve_relay_caller_scope(&self.state, request.metadata()).await?;
        if !scope.all {
            return Err(Status::permission_denied(
                "Only a relay operator may do this.",
            ));
        }
        let request = request.into_inner();
        let mut changed = false;
        if let Some(enabled) = request.enable_server_cache {
            self.state
                .server_cache
                .store(enabled, std::sync::atomic::Ordering::Relaxed);
            changed = true;
        }
        if let Some(enabled) = request.enable_client_cache {
            self.state
                .client_cache
                .store(enabled, std::sync::atomic::Ordering::Relaxed);
            changed = true;
        }
        if changed && let Some(path) = &self.state.cache_settings_path {
            let _guard = self
                .state
                .cache_settings_lock
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner());
            let server_enabled = self
                .state
                .server_cache
                .load(std::sync::atomic::Ordering::Relaxed);
            let client_enabled = self
                .state
                .client_cache
                .load(std::sync::atomic::Ordering::Relaxed);
            if let Err(err) = save_persisted_cache_settings(path, server_enabled, client_enabled) {
                warn!(
                    path = %path.display(),
                    error = %err,
                    "failed to persist relay cache settings"
                );
            } else {
                info!(
                    path = %path.display(),
                    server_cache = server_enabled,
                    client_cache = client_enabled,
                    "persisted relay cache settings"
                );
            }
        }
        Ok(GrpcResponse::new(()))
    }
}

fn resolve_cache_settings_path_from(
    explicit: Option<&str>,
    data_dir: Option<&str>,
    railway_volume: Option<&str>,
    default_data_dir_exists: bool,
) -> Option<std::path::PathBuf> {
    if let Some(raw) = explicit.map(str::trim).filter(|s| !s.is_empty()) {
        if raw.eq_ignore_ascii_case("none") || raw.eq_ignore_ascii_case("off") {
            return None;
        }
        return Some(std::path::PathBuf::from(raw));
    }
    if let Some(dir) = data_dir
        .or(railway_volume)
        .map(str::trim)
        .filter(|s| !s.is_empty())
    {
        return Some(Path::new(dir).join("cache-settings.json"));
    }
    if default_data_dir_exists {
        return Some(std::path::PathBuf::from("/data/cache-settings.json"));
    }
    None
}

fn resolve_cache_settings_path() -> Option<std::path::PathBuf> {
    let explicit = env::var("REMOTEWEBVIEW_CACHE_SETTINGS_PATH")
        .or_else(|_| env::var("RemoteFilesOptions__CacheSettingsPath"))
        .ok();
    let data_dir = env::var("REMOTEWEBVIEW_DATA_DIR").ok();
    let railway_volume = env::var("RAILWAY_VOLUME_MOUNT_PATH").ok();
    resolve_cache_settings_path_from(
        explicit.as_deref(),
        data_dir.as_deref(),
        railway_volume.as_deref(),
        Path::new("/data").is_dir(),
    )
}

fn load_persisted_cache_settings(
    path: &Path,
    default_server: bool,
    default_client: bool,
) -> (bool, bool) {
    let raw = match std::fs::read_to_string(path) {
        Ok(content) => content,
        Err(err) if err.kind() == std::io::ErrorKind::NotFound => {
            return (default_server, default_client);
        }
        Err(err) => {
            warn!(
                path = %path.display(),
                error = %err,
                "failed to read persisted relay cache settings; using defaults"
            );
            return (default_server, default_client);
        }
    };
    let parsed: serde_json::Value = match serde_json::from_str(&raw) {
        Ok(v) => v,
        Err(err) => {
            warn!(
                path = %path.display(),
                error = %err,
                "failed to parse persisted relay cache settings; using defaults"
            );
            return (default_server, default_client);
        }
    };
    let server = parsed
        .get("useServerCache")
        .and_then(serde_json::Value::as_bool)
        .unwrap_or(default_server);
    let client = parsed
        .get("useClientCache")
        .and_then(serde_json::Value::as_bool)
        .unwrap_or(default_client);
    info!(
        path = %path.display(),
        server_cache = server,
        client_cache = client,
        "loaded persisted relay cache settings"
    );
    (server, client)
}

fn save_persisted_cache_settings(
    path: &Path,
    server_cache: bool,
    client_cache: bool,
) -> std::io::Result<()> {
    if let Some(parent) = path.parent()
        && !parent.as_os_str().is_empty()
    {
        std::fs::create_dir_all(parent)?;
    }
    let payload = serde_json::json!({
        "useServerCache": server_cache,
        "useClientCache": client_cache,
    })
    .to_string();
    let file_name = path
        .file_name()
        .and_then(|n| n.to_str())
        .unwrap_or("cache-settings.json");
    let tmp_path = path.with_file_name(format!("{file_name}.tmp.{}", std::process::id()));
    std::fs::write(&tmp_path, payload.as_bytes())?;
    if let Err(err) = std::fs::rename(&tmp_path, path) {
        #[cfg(windows)]
        {
            if path.exists() {
                let _ = std::fs::remove_file(path);
                if std::fs::rename(&tmp_path, path).is_ok() {
                    return Ok(());
                }
            }
        }
        let _ = std::fs::remove_file(&tmp_path);
        return Err(err);
    }
    Ok(())
}

fn is_sensitive_cookie(name: &str) -> bool {
    let lower = name.trim().to_ascii_lowercase();
    lower.is_empty()
        || lower == "rwv-relay-ticket"
        || lower == "rbwv-test-user"
        || lower.starts_with("rbwv-owner-")
        || lower.starts_with("rbwv-voice-")
        || lower.starts_with("rwv-voice-")
        || lower.starts_with(".aspnetcore.")
        || lower.starts_with("__host-")
        || lower.starts_with("__secure-")
}

fn filter_cookies_for_client(raw: &str) -> String {
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return String::new();
    }
    if trimmed.starts_with('{') {
        if let Ok(map) = serde_json::from_str::<serde_json::Map<String, serde_json::Value>>(trimmed)
        {
            let filtered: serde_json::Map<String, serde_json::Value> = map
                .into_iter()
                .filter(|(k, _)| !is_sensitive_cookie(k))
                .collect();
            return if filtered.is_empty() {
                String::new()
            } else {
                serde_json::to_string(&filtered).unwrap_or_default()
            };
        }
    }
    let kept: Vec<&str> = trimmed
        .split(';')
        .map(str::trim)
        .filter(|pair| {
            !pair.is_empty()
                && pair
                    .split_once('=')
                    .is_some_and(|(name, _)| !is_sensitive_cookie(name))
        })
        .collect();
    kept.join("; ")
}

fn capture_cookies_json(headers: &HeaderMap, filter_sensitive: bool) -> String {
    let mut map = serde_json::Map::new();
    for value in headers.get_all(header::COOKIE) {
        let Ok(raw) = value.to_str() else { continue };
        for pair in raw.split(';') {
            let trimmed = pair.trim();
            if let Some((name, val)) = trimmed.split_once('=') {
                let key = name.trim();
                if key.is_empty() || (filter_sensitive && is_sensitive_cookie(key)) {
                    continue;
                }
                map.insert(key.to_owned(), serde_json::Value::String(val.trim().to_owned()));
            }
        }
    }
    serde_json::to_string(&map).unwrap_or_else(|_| "{}".to_owned())
}

struct FileWatcherService {
    state: AppState,
}

#[tonic::async_trait]
impl FileWatcherIpc for FileWatcherService {
    type WatchFileStream = WatchOutbound;

    async fn watch_file(
        &self,
        request: Request<WatchFileRequest>,
    ) -> Result<GrpcResponse<Self::WatchFileStream>, Status> {
        let is_dev = env::var("ASPNETCORE_ENVIRONMENT")
            .or_else(|_| env::var("DOTNET_ENVIRONMENT"))
            .is_ok_and(|v| v.eq_ignore_ascii_case("Development"));
        let enabled = env::var("FileWatcher__Enabled")
            .or_else(|_| env::var("REMOTEWEBVIEW_FILEWATCHER_ENABLED"))
            .map(|v| v.eq_ignore_ascii_case("true") || v == "1")
            .unwrap_or(is_dev);
        if !enabled {
            return Err(Status::permission_denied("FileWatcher is disabled."));
        }
        if self.state.authorization_enabled {
            let access = authorize_agent_admin(&self.state, request.metadata(), true).await?;
            if access.group_scope.is_some() || !access.admin_key_valid {
                return Err(Status::permission_denied(
                    "Operator access is required to watch files.",
                ));
            }
        }
        let allowed_root = env::var_os("FileWatcher__AllowedRoot")
            .or_else(|| env::var_os("REMOTEWEBVIEW_FILEWATCHER_ALLOWED_ROOT"))
            .filter(|v| !v.is_empty());
        if self.state.authorization_enabled && allowed_root.is_none() {
            return Err(Status::permission_denied(
                "FileWatcher:AllowedRoot must be configured when authorization is enabled.",
            ));
        }

        let requested = request.into_inner().file_path;
        if requested.trim().is_empty() {
            return Err(Status::invalid_argument(
                "FilePath cannot be null or empty.",
            ));
        }
        let path = std::fs::canonicalize(&requested).map_err(|e| {
            if e.kind() == std::io::ErrorKind::NotFound {
                Status::not_found(format!("File {requested} does not exist."))
            } else {
                Status::invalid_argument(format!("Invalid file path: {e}"))
            }
        })?;
        if !path.is_file() {
            return Err(Status::not_found(format!(
                "File {requested} does not exist."
            )));
        }
        if let Some(root) = allowed_root {
            let root = std::fs::canonicalize(root).map_err(|e| {
                Status::failed_precondition(format!("Invalid file watcher root: {e}"))
            })?;
            if !path.starts_with(root) {
                return Err(Status::permission_denied(
                    "FilePath is outside the allowed root directory.",
                ));
            }
        }

        let (tx, rx) = mpsc::channel(8);
        tokio::spawn(async move {
            let (event_tx, mut event_rx) = mpsc::unbounded_channel::<notify::Result<Event>>();
            let mut watcher = match notify::recommended_watcher(move |event| {
                let _ = event_tx.send(event);
            }) {
                Ok(watcher) => watcher,
                Err(error) => {
                    let _ = tx
                        .send(Err(Status::internal(format!(
                            "Could not watch file: {error}"
                        ))))
                        .await;
                    return;
                }
            };
            let directory = path.parent().unwrap_or_else(|| Path::new("."));
            if let Err(error) = watcher.watch(directory, RecursiveMode::NonRecursive) {
                let _ = tx
                    .send(Err(Status::internal(format!(
                        "Could not watch file: {error}"
                    ))))
                    .await;
                return;
            }
            if let Err(error) = stream_watched_file(&tx, &path).await {
                let _ = tx
                    .send(Err(Status::internal(format!(
                        "Could not read file: {error}"
                    ))))
                    .await;
                return;
            }
            loop {
                let event = tokio::select! {
                    _ = tx.closed() => break,
                    event = event_rx.recv() => match event { Some(event) => event, None => break },
                };
                let Ok(event) = event else { continue };
                if !event.paths.iter().any(|changed| changed == &path) {
                    continue;
                }
                tokio::time::sleep(Duration::from_millis(500)).await;
                if tx.is_closed() {
                    break;
                }
                if let Err(error) = stream_watched_file(&tx, &path).await {
                    let _ = tx
                        .send(Err(Status::internal(format!(
                            "Could not read file: {error}"
                        ))))
                        .await;
                    break;
                }
            }
            drop(watcher);
        });
        Ok(GrpcResponse::new(Box::pin(ReceiverStream::new(rx))))
    }
}

async fn stream_watched_file(
    tx: &mpsc::Sender<Result<WatchFileResponse, Status>>,
    path: &Path,
) -> std::io::Result<()> {
    let notification = WatchFileResponse {
        response: Some(WatchResponse::Notification(FileChangedNotification {
            run_arguments: env::var("RUN_ARGS").unwrap_or_default(),
        })),
    };
    if tx.send(Ok(notification)).await.is_err() {
        return Ok(());
    }
    let mut file = tokio::fs::File::open(path).await?;
    let mut buffer = vec![0; 32 * 1024];
    loop {
        use tokio::io::AsyncReadExt;
        let count = file.read(&mut buffer).await?;
        if count == 0 {
            break;
        }
        let chunk = WatchFileResponse {
            response: Some(WatchResponse::Chunk(FileChunk {
                content: buffer[..count].to_vec(),
            })),
        };
        if tx.send(Ok(chunk)).await.is_err() {
            return Ok(());
        }
    }
    let end = WatchFileResponse {
        response: Some(WatchResponse::Chunk(FileChunk {
            content: Vec::new(),
        })),
    };
    let _ = tx.send(Ok(end)).await;
    Ok(())
}

#[tokio::main]
async fn main() -> Result<(), Box<dyn std::error::Error>> {
    let event_log = Arc::new(std::sync::Mutex::new(VecDeque::new()));
    tracing_subscriber::registry()
        .with(EnvFilter::new("warn,remote_webview_server=info"))
        .with(EventLogLayer(EventLog(event_log.clone())))
        .with(tracing_subscriber::fmt::layer())
        .init();
    let tls_acceptor = load_tls_acceptor()?;
    let tls_enabled = tls_acceptor.is_some();
    let scheme = if tls_enabled { "https" } else { "http" };
    let raw_http_addr = env::var("REMOTEWEBVIEW_HTTP_ADDR")
        .ok()
        .map(|v| v.trim().to_owned())
        .filter(|v| !v.is_empty())
        .unwrap_or_else(|| {
            if let Ok(tls_port) = env::var("REMOTEWEBVIEW_TLS_PORT") {
                let p = tls_port.trim();
                if !p.is_empty() {
                    return format!("0.0.0.0:{p}");
                }
            }
            if tls_enabled {
                return "0.0.0.0:8443".into();
            }
            if let Ok(port) = env::var("PORT") {
                let p = port.trim();
                if !p.is_empty() {
                    return format!("0.0.0.0:{p}");
                }
            }
            "127.0.0.1:5001".into()
        });
    let bind_addrs = resolve_bind_addrs(&raw_http_addr)?;
    let primary_http_addr = bind_addrs[0];
    let env_client_cache = env::var("REMOTEWEBVIEW_USE_CLIENT_CACHE")
        .ok()
        .is_some_and(|v| v.eq_ignore_ascii_case("true"));
    let env_server_cache = env::var("REMOTEWEBVIEW_USE_SERVER_CACHE")
        .ok()
        .is_some_and(|v| v.eq_ignore_ascii_case("true"));
    let cache_settings_path = resolve_cache_settings_path();
    let (server_cache, client_cache) = match &cache_settings_path {
        Some(path) => load_persisted_cache_settings(path, env_server_cache, env_client_cache),
        None => (env_server_cache, env_client_cache),
    };
    let cache_timeout = env::var("CACHE_TIMEOUT_SECONDS")
        .ok()
        .and_then(|v| v.parse::<u64>().ok())
        .filter(|v| *v > 0)
        .unwrap_or(600);
    let default_public_uri = if raw_http_addr.trim().to_ascii_lowercase().starts_with("localhost:")
    {
        format!("{scheme}://{}", raw_http_addr.trim())
    } else {
        format!("{scheme}://{primary_http_addr}")
    };
    let public_base_url = env::var("PUBLIC_BASE_URL")
        .ok()
        .or_else(|| env::var("REMOTEWEBVIEW_HTTP_PUBLIC_URI").ok())
        .map(|value| value.trim().trim_end_matches('/').to_owned())
        .filter(|value| !value.is_empty())
        .or_else(|| Some(default_public_uri.clone()));
    let grpc_public_uri = env::var("REMOTEWEBVIEW_GRPC_PUBLIC_URI")
        .ok()
        .map(|v| v.trim().trim_end_matches('/').to_owned())
        .filter(|v| !v.is_empty())
        .unwrap_or_else(|| {
            public_base_url
                .clone()
                .unwrap_or_else(|| default_public_uri.clone())
        });
    let process_metrics = (Instant::now(), process_metrics());
    let enrollment_keys = env::var("AGENT_ENROLLMENT_KEYS")
        .unwrap_or_default()
        .split(',')
        .map(str::trim)
        .filter(|key| !key.is_empty())
        .map(str::to_owned)
        .collect::<Vec<_>>();
    let production = env::var("ASPNETCORE_ENVIRONMENT")
        .or_else(|_| env::var("DOTNET_ENVIRONMENT"))
        .map(|environment| !environment.eq_ignore_ascii_case("development"))
        .unwrap_or(true);
    let admin_key = env::var("AGENT_ADMIN_KEY")
        .ok()
        .map(|value| value.trim().to_owned())
        .filter(|value| !value.is_empty());
    let provider = env::var("Authorization__Provider")
        .or_else(|_| env::var("AUTHORIZATION_PROVIDER"))
        .unwrap_or_else(|_| "None".into());
    let authorization_enabled = provider.eq_ignore_ascii_case("RemoteTicket")
        || env::var("REMOTEWEBVIEW_AUTH_ENABLED")
            .ok()
            .is_some_and(|value| value.eq_ignore_ascii_case("true"));
    if authorization_enabled && !provider.eq_ignore_ascii_case("RemoteTicket") {
        return Err(
            "The Rust relay currently supports Authorization:Provider=RemoteTicket only".into(),
        );
    }
    let ticket_authority = env::var("RelayTicket__AuthorityUrl")
        .or_else(|_| env::var("RELAY_TICKET_AUTHORITY_URL"))
        .ok()
        .map(|value| value.trim().trim_end_matches('/').to_owned())
        .filter(|value| !value.is_empty());
    let ticket_secret = env::var("RelayTicket__SigningKey")
        .or_else(|_| env::var("RELAY_TICKET_SECRET"))
        .ok()
        .map(|value| value.trim().to_owned())
        .filter(|value| !value.is_empty());
    let ticket_login_url = env::var("RelayTicket__LoginUrl")
        .or_else(|_| env::var("RELAY_TICKET_LOGIN_URL"))
        .ok()
        .map(|value| value.trim().to_owned())
        .filter(|value| !value.is_empty());
    let allow_unregistered_groups = env::var("RelayTicket__AllowUnregisteredGroups")
        .ok()
        .is_some_and(|value| value.eq_ignore_ascii_case("true"));
    if authorization_enabled {
        let authority = ticket_authority
            .as_deref()
            .ok_or("RelayTicket:AuthorityUrl is required for RemoteTicket authorization")?;
        let url = reqwest::Url::parse(authority)?;
        if !url.username().is_empty() || url.password().is_some() {
            return Err("RelayTicket:AuthorityUrl must not contain user information".into());
        }
        let private_http = url.scheme() == "http"
            && url.host_str().is_some_and(|host| {
                host.parse::<std::net::IpAddr>()
                    .map(|ip| ip.is_loopback())
                    .unwrap_or_else(|_| {
                        host.eq_ignore_ascii_case("localhost")
                            || !host.contains('.')
                            || host.to_ascii_lowercase().ends_with(".internal")
                    })
            });
        if url.scheme() != "https" && !private_http {
            return Err("RelayTicket:AuthorityUrl must use https (http is allowed only for loopback or private-network hosts)".into());
        }
        if ticket_secret
            .as_deref()
            .is_none_or(|secret| secret.as_bytes().len() < 32)
        {
            return Err(
                "RelayTicket:SigningKey (or RELAY_TICKET_SECRET) must be at least 32 bytes".into(),
            );
        }
    }
    let http_client = reqwest::Client::builder()
        .timeout(Duration::from_secs(15))
        .redirect(reqwest::redirect::Policy::none())
        .build()?;
    let state = AppState {
        sessions: Arc::new(RwLock::new(HashMap::new())),
        client_cache: Arc::new(std::sync::atomic::AtomicBool::new(client_cache)),
        server_cache: Arc::new(std::sync::atomic::AtomicBool::new(server_cache)),
        cache_settings_path,
        cache_settings_lock: Arc::new(std::sync::Mutex::new(())),
        cache_timeout: Duration::from_secs(cache_timeout),
        client_events: tokio::sync::broadcast::channel(256).0,
        started: std::time::Instant::now(),
        grpc_public_uri,
        http_requests: Arc::new(std::sync::atomic::AtomicU64::new(0)),
        grpc_streams: Arc::new(std::sync::atomic::AtomicU64::new(0)),
        event_log,
        process_metrics: Arc::new(std::sync::Mutex::new(process_metrics)),
        agents: Arc::new(RwLock::new(CiMap::default())),
        agent_events: tokio::sync::broadcast::channel(128).0,
        agent_connection_id: Arc::new(std::sync::atomic::AtomicU64::new(0)),
        enrollment_keys,
        require_agent_keys: production,
        admin_key,
        authorization_enabled,
        ticket_authority,
        ticket_secret,
        ticket_login_url,
        allow_unregistered_groups,
        group_cache: Arc::new(Mutex::new(HashMap::new())),
        http_client,
        latest_release: Arc::new(RwLock::new(None)),
        launches: Arc::new(Mutex::new(CiMap::default())),
        launch_events: tokio::sync::broadcast::channel(256).0,
        public_base_url,
        metrics_events: tokio::sync::broadcast::channel(256).0,
        alert_events: tokio::sync::broadcast::channel(256).0,
        actions: Arc::default(),
        update_state: Arc::new(Mutex::new(AgentUpdateState::default())),
        update_events: tokio::sync::broadcast::channel(256).0,
        uninstall_state: Arc::new(Mutex::new(AgentUninstallState::default())),
        uninstall_events: tokio::sync::broadcast::channel(256).0,
        tls_enabled,
        ping_interval: Duration::from_secs(
            env::var("REMOTEWEBVIEW_PING_INTERVAL_SECONDS")
                .or_else(|_| env::var("PingIntervalSeconds"))
                .ok()
                .and_then(|v| v.trim().parse::<u64>().ok())
                .filter(|&v| v > 0)
                .unwrap_or(30),
        ),
        session_controllers: Arc::new(Mutex::new(HashMap::new())),
        shutdown_reasons: Arc::new(Mutex::new(HashMap::new())),
    };
    let maintenance_state = state.clone();
    tokio::spawn(async move {
        let mut interval = tokio::time::interval(Duration::from_secs(5));
        loop {
            interval.tick().await;
            sweep_agent_state(maintenance_state.clone()).await;
        }
    });

    let allowed_origins = http_policy::allowed_origins_from_env();
    if !allowed_origins.is_empty() {
        info!(origins = ?allowed_origins, "CORS is limited to the configured origins");
    }
    let mut grpc_routes_builder = tonic::service::Routes::builder();
    // Every service reads gzip, as the C# relay does. Only AgentAdmin answers with it (to callers that accept it): its
    // lists are worth compressing, while session messages are small and would pay for it in latency and memory.
    grpc_routes_builder
        .add_service(WebViewIpcServer::new(WebViewService {
            state: state.clone(),
        }).accept_compressed(CompressionEncoding::Gzip))
        .add_service(BrowserIpcServer::new(BrowserService {
            state: state.clone(),
        }).accept_compressed(CompressionEncoding::Gzip))
        .add_service(ClientIpcServer::new(ClientService {
            state: state.clone(),
        }).accept_compressed(CompressionEncoding::Gzip))
        .add_service(FileWatcherIpcServer::new(FileWatcherService {
            state: state.clone(),
        }).accept_compressed(CompressionEncoding::Gzip))
        .add_service(AppMessageIpcServer::new(AppMessageService {
            state: state.clone(),
        }).accept_compressed(CompressionEncoding::Gzip))
        .add_service(agent::agent_hub_server::AgentHubServer::new(
            AgentHubService {
                state: state.clone(),
            },
        ).accept_compressed(CompressionEncoding::Gzip))
        .add_service(agent::agent_admin_server::AgentAdminServer::new(
            AgentAdminService {
                state: state.clone(),
            },
        ).accept_compressed(CompressionEncoding::Gzip)
            .send_compressed(CompressionEncoding::Gzip));
    let grpc_router = grpc_routes_builder
        .routes()
        .into_axum_router()
        .layer(tonic_web::GrpcWebLayer::new())
        .layer(http_policy::cors_layer(&allowed_origins));

    let http_app = Router::new()
        .route(
            "/health",
            get(|| async { "OK" }).layer(http_policy::cors_layer(&allowed_origins)),
        )
        .route("/favicon.ico", get(favicon))
        .route("/voice/client.js", get(voice_script))
        .route("/voice/{id}/host", get(voice_host_page))
        .route("/voice/{id}/signal", axum::routing::any(voice_signal))
        .route("/stats", get(stats_page))
        .route("/stats/reset", get(stats_reset))
        .route("/grpcbaseuri", get(grpc_base_uri))
        .route("/metrics", get(metrics))
        .route("/status/{id}", get(status))
        .route("/wait/{id}", get(wait_for_client))
        .route("/app/{id}", get(start_app))
        .route("/mirror/{id}", get(mirror_page))
        .route("/{id}/", get(root_page))
        .route("/{id}", get(root_page))
        .route("/{id}/{*path}", get(serve_file))
        .route("/", get(|| async { "<html><body><h1>RemoteBlazorWebView</h1><p>Peak Software Consulting, LLC</p><a href=\"https://github.com/budcribar/RemoteBlazorWebView\">Project</a></body></html>" }))
        .with_state(state.clone())
        .merge(grpc_router);
    // This relay terminates TLS itself, so nothing in front of it adds HSTS.
    let http_app = if tls_enabled && production {
        http_app.layer(axum::middleware::from_fn(
            |request: axum::extract::Request, next: axum::middleware::Next| async move {
                let host = http_policy::request_host(request.uri(), request.headers());
                let mut response = next.run(request).await;
                http_policy::add_hsts(host.as_deref(), &mut response);
                response
            },
        ))
    } else {
        http_app
    };

    let mut listeners = Vec::new();
    for (index, addr) in bind_addrs.iter().enumerate() {
        match tokio::net::TcpListener::bind(addr).await {
            Ok(listener) => listeners.push(listener),
            Err(err) if index > 0 => {
                warn!(addr = %addr, error = %err, "secondary loopback address unavailable");
            }
            Err(err) => return Err(err.into()),
        }
    }
    let actual_http = listeners[0].local_addr()?;
    let actual_url = format!("{scheme}://{actual_http}/");
    let commit = option_env!("RELAY_GIT_COMMIT").unwrap_or("unknown");
    info!(
        http = %actual_http,
        scheme = %scheme,
        grpc = %actual_url,
        commit = %commit,
        client_cache,
        server_cache,
        "Rust relay listening"
    );
    println!("{{\"http\":\"{actual_url}\",\"grpc\":\"{actual_url}\"}}");

    let (shutdown_tx, shutdown_rx) = tokio::sync::watch::channel(false);
    let active_conns = Arc::new(std::sync::atomic::AtomicUsize::new(0));
    let drain_notify = Arc::new(tokio::sync::Notify::new());
    let mut listener_handles = Vec::new();
    for listener in listeners {
        let app = http_app.clone();
        let acceptor = tls_acceptor.clone();
        let rx = shutdown_rx.clone();
        let conns = active_conns.clone();
        let notify = drain_notify.clone();
        listener_handles.push(tokio::spawn(async move {
            serve_unified_listener(listener, app, acceptor, rx, conns, notify).await;
        }));
    }

    wait_for_shutdown_signal().await;
    info!("Rust relay shutting down, draining active connections");
    let _ = shutdown_tx.send(true);
    {
        let sessions = state.sessions.read().await;
        for session in sessions.values() {
            let _ = session.closed_tx.send(true);
        }
    }
    for handle in listener_handles {
        let _ = tokio::time::timeout(Duration::from_secs(2), handle).await;
    }
    let drain_deadline = tokio::time::Instant::now() + Duration::from_secs(10);
    while active_conns.load(std::sync::atomic::Ordering::Acquire) > 0 {
        let remaining = drain_deadline.saturating_duration_since(tokio::time::Instant::now());
        if remaining.is_zero() {
            warn!(
                remaining_connections = active_conns.load(std::sync::atomic::Ordering::Acquire),
                "graceful shutdown drain timeout reached"
            );
            break;
        }
        let _ = tokio::time::timeout(remaining, drain_notify.notified()).await;
    }
    Ok(())
}

async fn wait_for_shutdown_signal() {
    #[cfg(unix)]
    {
        match tokio::signal::unix::signal(tokio::signal::unix::SignalKind::terminate()) {
            Ok(mut sigterm) => {
                tokio::select! {
                    _ = tokio::signal::ctrl_c() => {}
                    _ = sigterm.recv() => {}
                }
                return;
            }
            Err(_) => {}
        }
    }
    let _ = tokio::signal::ctrl_c().await;
}

fn resolve_bind_addrs(raw: &str) -> Result<Vec<SocketAddr>, Box<dyn std::error::Error>> {
    let trimmed = raw.trim();
    if let Some(port_str) = trimmed
        .strip_prefix("localhost:")
        .or_else(|| trimmed.strip_prefix("LOCALHOST:"))
    {
        let port: u16 = port_str.parse()?;
        return Ok(vec![
            SocketAddr::from(([127, 0, 0, 1], port)),
            SocketAddr::from(([0, 0, 0, 0, 0, 0, 0, 1], port)),
        ]);
    }
    Ok(vec![trimmed.parse::<SocketAddr>()?])
}

fn normalize_pem_env(pem: String) -> Vec<u8> {
    if pem.contains("\\n") && !pem.contains('\n') {
        pem.replace("\\n", "\n").into_bytes()
    } else {
        pem.into_bytes()
    }
}

fn load_tls_acceptor() -> Result<Option<tokio_rustls::TlsAcceptor>, Box<dyn std::error::Error>> {
    let cert_bytes = if let Ok(path) = env::var("REMOTEWEBVIEW_TLS_CERT_PATH") {
        let path = path.trim();
        if path.is_empty() {
            None
        } else {
            Some(std::fs::read(path)?)
        }
    } else if let Ok(pem) = env::var("REMOTEWEBVIEW_TLS_CERT_PEM") {
        if pem.trim().is_empty() {
            None
        } else {
            Some(normalize_pem_env(pem))
        }
    } else {
        None
    };

    let Some(cert_bytes) = cert_bytes else {
        return Ok(None);
    };

    let key_bytes = if let Ok(path) = env::var("REMOTEWEBVIEW_TLS_KEY_PATH") {
        std::fs::read(path.trim())?
    } else if let Ok(pem) = env::var("REMOTEWEBVIEW_TLS_KEY_PEM") {
        normalize_pem_env(pem)
    } else {
        return Err("REMOTEWEBVIEW_TLS_KEY_PATH or REMOTEWEBVIEW_TLS_KEY_PEM is required when TLS cert is set".into());
    };

    let _ = rustls::crypto::ring::default_provider().install_default();
    let mut cert_reader = std::io::BufReader::new(cert_bytes.as_slice());
    let certs: Vec<_> = rustls_pemfile::certs(&mut cert_reader).collect::<Result<_, _>>()?;
    if certs.is_empty() {
        return Err("No certificates found in TLS PEM".into());
    }
    let mut key_reader = std::io::BufReader::new(key_bytes.as_slice());
    let key = rustls_pemfile::private_key(&mut key_reader)?
        .ok_or("No private key found in TLS key PEM")?;

    let mut config = rustls::ServerConfig::builder()
        .with_no_client_auth()
        .with_single_cert(certs, key)?;
    config.alpn_protocols = vec![b"h2".to_vec(), b"http/1.1".to_vec()];
    Ok(Some(tokio_rustls::TlsAcceptor::from(Arc::new(config))))
}

struct ActiveConnGuard {
    active: Arc<std::sync::atomic::AtomicUsize>,
    notify: Arc<tokio::sync::Notify>,
}

impl Drop for ActiveConnGuard {
    fn drop(&mut self) {
        if self
            .active
            .fetch_sub(1, std::sync::atomic::Ordering::AcqRel)
            == 1
        {
            self.notify.notify_waiters();
        }
    }
}

async fn serve_unified_listener(
    listener: tokio::net::TcpListener,
    app: Router,
    tls_acceptor: Option<tokio_rustls::TlsAcceptor>,
    mut shutdown_rx: tokio::sync::watch::Receiver<bool>,
    active_conns: Arc<std::sync::atomic::AtomicUsize>,
    drain_notify: Arc<tokio::sync::Notify>,
) {
    loop {
        let accepted = tokio::select! {
            changed = shutdown_rx.changed() => {
                if changed.is_err() || *shutdown_rx.borrow() {
                    break;
                }
                continue;
            }
            res = listener.accept() => res,
        };
        let (stream, _peer_addr) = match accepted {
            Ok(accepted) => accepted,
            Err(err) => {
                warn!(error = %err, "accept failed");
                continue;
            }
        };
        let _ = stream.set_nodelay(true);
        let app = app.clone();
        let acceptor = tls_acceptor.clone();
        let mut conn_shutdown = shutdown_rx.clone();
        active_conns.fetch_add(1, std::sync::atomic::Ordering::AcqRel);
        let guard = ActiveConnGuard {
            active: active_conns.clone(),
            notify: drain_notify.clone(),
        };
        tokio::spawn(async move {
            let _guard = guard;
            let service = hyper_util::service::TowerToHyperService::new(app);
            let mut builder = hyper_util::server::conn::auto::Builder::new(
                hyper_util::rt::TokioExecutor::new(),
            );
            builder
                .http2()
                .timer(hyper_util::rt::TokioTimer::new())
                .keep_alive_interval(Duration::from_secs(30))
                .keep_alive_timeout(Duration::from_secs(60))
                .enable_connect_protocol();
            if let Some(acceptor) = acceptor {
                match acceptor.accept(stream).await {
                    Ok(tls_stream) => {
                        let io = hyper_util::rt::TokioIo::new(tls_stream);
                        let mut conn = std::pin::pin!(builder.serve_connection_with_upgrades(io, service));
                        tokio::select! {
                            res = conn.as_mut() => {
                                if let Err(err) = res {
                                    tracing::debug!(error = %err, "TLS connection closed");
                                }
                            }
                            _ = conn_shutdown.changed() => {
                                conn.as_mut().graceful_shutdown();
                                let _ = conn.await;
                            }
                        }
                    }
                    Err(err) => {
                        tracing::debug!(error = %err, "TLS handshake failed");
                    }
                }
            } else {
                let io = hyper_util::rt::TokioIo::new(stream);
                let mut conn = std::pin::pin!(builder.serve_connection_with_upgrades(io, service));
                tokio::select! {
                    res = conn.as_mut() => {
                        if let Err(err) = res {
                            tracing::debug!(error = %err, "HTTP connection closed");
                        }
                    }
                    _ = conn_shutdown.changed() => {
                        conn.as_mut().graceful_shutdown();
                        let _ = conn.await;
                    }
                }
            }
        });
    }
}

fn extract_session_id_from_referer(headers: &HeaderMap) -> Option<String> {
    let referer = headers.get(header::REFERER)?.to_str().ok()?;
    let path = if let Some((_, rest)) = referer.split_once("://") {
        rest.split_once('/').map(|(_, p)| p).unwrap_or("")
    } else {
        referer.trim_start_matches('/')
    };
    let path = path.split(['?', '#']).next().unwrap_or("");
    for segment in path.split('/') {
        if let Ok(parsed) = Uuid::parse_str(segment) {
            return Some(parsed.to_string());
        }
    }
    None
}

async fn grpc_base_uri(State(state): State<AppState>, headers: HeaderMap) -> Response<Body> {
    if !remote_ticket_is_authenticated(&state, &headers) {
        return ticket_challenge(&state, &headers, "/grpcbaseuri");
    }
    Json(serde_json::json!({ "grpcBaseUri": state.grpc_public_uri })).into_response()
}

async fn favicon() -> Response<Body> {
    Response::builder()
        .header(header::CONTENT_TYPE, "image/x-icon")
        .header(header::CACHE_CONTROL, "public,max-age=604800")
        .body(Body::from(
            include_bytes!("../../../icons/favicon.ico").as_slice(),
        ))
        .unwrap_or_else(|_| text_response(StatusCode::INTERNAL_SERVER_ERROR, "Favicon unavailable"))
}

async fn voice_script() -> Response<Body> {
    Response::builder()
        .header(header::CONTENT_TYPE, "text/javascript; charset=utf-8")
        .body(Body::from(include_str!(
            "../../../src/RemoteWebViewService.Lib/VoiceClient.js"
        )))
        .unwrap_or_else(|_| {
            text_response(
                StatusCode::INTERNAL_SERVER_ERROR,
                "Voice script unavailable",
            )
        })
}

async fn voice_host_page(
    State(state): State<AppState>,
    AxumPath(id): AxumPath<String>,
) -> Response<Body> {
    let Ok(id) = Uuid::parse_str(&id) else {
        return text_response(StatusCode::NOT_FOUND, "Not found");
    };
    let id = id.to_string();
    let sessions = state.sessions.read().await;
    if sessions.get(&id).is_none_or(|s| s.voice.is_none()) {
        return text_response(StatusCode::NOT_FOUND, "Not found");
    }
    Response::builder().header(header::CONTENT_TYPE, "text/html; charset=utf-8")
        .header(header::CACHE_CONTROL, "no-store")
        .header("content-security-policy", "default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'self'; frame-ancestors 'none'; base-uri 'none'")
        .header("permissions-policy", "microphone=(self), camera=()")
        .body(Body::from(format!("<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>Remote voice call</title><script defer src=\"/voice/client.js\" data-session=\"{id}\" data-host=\"true\"></script><body></body></html>")))
        .unwrap_or_else(|_| text_response(StatusCode::INTERNAL_SERVER_ERROR, "Unable to create voice page"))
}

async fn voice_signal(
    State(state): State<AppState>,
    AxumPath(id): AxumPath<String>,
    uri: http::Uri,
    headers: HeaderMap,
    ws: WebSocketUpgrade,
) -> Response<Body> {
    let Ok(id) = Uuid::parse_str(&id) else {
        return text_response(StatusCode::NOT_FOUND, "Not found");
    };
    let host = headers
        .get("x-forwarded-host")
        .and_then(|h| h.to_str().ok())
        .and_then(|v| v.split(',').next())
        .map(str::trim)
        .filter(|v| !v.is_empty())
        .or_else(|| headers.get(header::HOST).and_then(|h| h.to_str().ok()))
        .or_else(|| uri.authority().map(|a| a.as_str()));
    let Some(host) = host else {
        warn!(session_id = %id, "voice_signal rejected: missing Host/authority");
        return text_response(StatusCode::NOT_FOUND, "Not found");
    };
    let origin = headers.get(header::ORIGIN).and_then(|h| h.to_str().ok());
    let expected_origin = format!("https://{host}");
    if origin.is_none_or(|o| !o.eq_ignore_ascii_case(&expected_origin)) {
        warn!(session_id = %id, origin = ?origin, expected = %expected_origin, "voice_signal rejected: origin mismatch");
        return text_response(StatusCode::NOT_FOUND, "Not found");
    }
    let session = state.sessions.read().await.get(&id.to_string()).cloned();
    let Some(session) = session.filter(|s| s.voice.is_some()) else {
        warn!(session_id = %id, "voice_signal rejected: session missing or voice disabled");
        return text_response(StatusCode::NOT_FOUND, "Not found");
    };
    ws.max_message_size(16 * 1024)
        .on_upgrade(move |socket| async move { voice_socket(socket, session).await })
        .into_response()
}

async fn voice_socket(mut socket: WebSocket, session: Arc<Session>) {
    let Some(room) = session.voice.as_ref() else {
        return;
    };
    let handshake = tokio::time::timeout(Duration::from_secs(5), socket.recv()).await;
    let Some(Ok(Message::Text(key))) = handshake.ok().flatten() else {
        warn!(session_id = %session.id, "voice_socket closed: missing or invalid handshake key");
        return;
    };
    let (tx, mut rx) = mpsc::channel::<String>(64);
    let is_host = match room.join(&key, tx.clone()) {
        Ok(is_host) => is_host,
        Err(reason) => {
            warn!(session_id = %session.id, reason, "voice_socket closed: key rejected by VoiceRoom::join");
            return;
        }
    };
    let stun = env::var("Voice__StunUrl")
        .or_else(|_| env::var("VOICE_STUN_URL"))
        .unwrap_or_default();
    let turn = env::var("Voice__TurnUrl")
        .or_else(|_| env::var("VOICE_TURN_URL"))
        .unwrap_or_default();
    let secret = env::var("Voice__TurnSecret")
        .or_else(|_| env::var("VOICE_TURN_SECRET"))
        .unwrap_or_default();
    let mut servers = Vec::<serde_json::Value>::new();
    if !stun.is_empty() {
        servers.push(serde_json::json!({"urls":stun}));
    }
    if !turn.is_empty() && !secret.is_empty() {
        use hmac::{Hmac, Mac};
        let username = format!(
            "{}:{}",
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap_or_default()
                .as_secs()
                + 7200,
            Uuid::new_v4().simple()
        );
        let credential = Hmac::<sha1::Sha1>::new_from_slice(secret.as_bytes())
            .ok()
            .map(|mut m| {
                m.update(username.as_bytes());
                base64::Engine::encode(
                    &base64::engine::general_purpose::STANDARD,
                    m.finalize().into_bytes(),
                )
            })
            .unwrap_or_default();
        servers.push(serde_json::json!({"urls":turn,"username":username,"credential":credential}));
    }
    let ready = serde_json::json!({"type":"ready","iceServers":servers}).to_string();
    if socket.send(Message::Text(ready.into())).await.is_err() {
        room.leave(is_host, &tx);
        return;
    }
    let mut closed_rx = session.closed_tx.subscribe();
    if *closed_rx.borrow() {
        room.leave(is_host, &tx);
        return;
    }
    loop {
        tokio::select! {
            changed = closed_rx.changed() => {
                if changed.is_err() || *closed_rx.borrow() { break; }
            }
            message = socket.recv() => match message {
                Some(Ok(Message::Text(text))) if text.len() <= 16*1024 => if !room.forward(is_host, &text, &tx) { break; },
                Some(Ok(Message::Ping(payload))) => {
                    if socket.send(Message::Pong(payload)).await.is_err() { break; }
                }
                Some(Ok(Message::Pong(_))) => {}
                _ => break,
            },
            outbound = rx.recv() => match outbound {
                Some(text) => if socket.send(Message::Text(text.into())).await.is_err() { break; },
                None => break,
            }
        }
    }
    room.leave(is_host, &tx);
}

async fn stats_page(State(state): State<AppState>, headers: HeaderMap) -> Response<Body> {
    if !remote_ticket_is_authenticated(&state, &headers) {
        return ticket_challenge(&state, &headers, "/stats");
    }
    let body = format!(
        "<!doctype html><title>Server statistics</title><h1>Server statistics</h1><p>HTTP requests: {}</p><p>gRPC streams: {}</p><p>Active sessions: {}</p>",
        state
            .http_requests
            .load(std::sync::atomic::Ordering::Relaxed),
        state
            .grpc_streams
            .load(std::sync::atomic::Ordering::Relaxed),
        state.sessions.read().await.len()
    );
    Response::builder()
        .header(header::CONTENT_TYPE, "text/html; charset=utf-8")
        .body(Body::from(body))
        .unwrap()
}

async fn stats_reset(State(state): State<AppState>, headers: HeaderMap) -> Response<Body> {
    if !remote_ticket_is_authenticated(&state, &headers) {
        return ticket_challenge(&state, &headers, "/stats/reset");
    }
    state
        .http_requests
        .store(0, std::sync::atomic::Ordering::Relaxed);
    state
        .grpc_streams
        .store(0, std::sync::atomic::Ordering::Relaxed);
    StatusCode::NO_CONTENT.into_response()
}

async fn metrics(State(state): State<AppState>, headers: HeaderMap) -> Response<Body> {
    if !remote_ticket_is_authenticated(&state, &headers) {
        return ticket_challenge(&state, &headers, "/metrics");
    }
    Json(serde_json::json!({
        "httpRequests": state.http_requests.load(std::sync::atomic::Ordering::Relaxed),
        "grpcStreams": state.grpc_streams.load(std::sync::atomic::Ordering::Relaxed),
        "sessions": state.sessions.read().await.len()
    }))
    .into_response()
}

async fn status(
    AxumPath(id): AxumPath<String>,
    State(state): State<AppState>,
) -> Response<Body> {
    let connected = match Uuid::parse_str(&id) {
        Ok(id) => state.sessions.read().await.contains_key(&id.to_string()),
        Err(_) => false,
    };
    Json(serde_json::json!({ "connected": connected })).into_response()
}

async fn wait_for_client(
    AxumPath(id): AxumPath<String>,
    State(state): State<AppState>,
    headers: HeaderMap,
) -> Response<Body> {
    let id = match Uuid::parse_str(&id) {
        Ok(id) => id.to_string(),
        Err(_) => return text_response(StatusCode::BAD_REQUEST, "Invalid session id"),
    };
    let deadline = tokio::time::Instant::now() + Duration::from_secs(30);
    let session = loop {
        if let Some(session) = state.sessions.read().await.get(&id).cloned()
            && session.file_tx.read().await.is_some()
        {
            break Some(session);
        }
        if tokio::time::Instant::now() >= deadline {
            break None;
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
    };
    let Some(session) = session else {
        if !remote_ticket_is_authenticated(&state, &headers) {
            return ticket_challenge(&state, &headers, &format!("/wait/{id}"));
        }
        let html = format!(
            "<div style='color:#a94442;background:#f2dede;padding:16px;border-radius:8px;text-align:center;font:large Verdana'><p>Failed to restart {}.</p><p>Timed out waiting for the app to start again.</p></div>",
            html_escape(&id)
        );
        return Response::builder()
            .status(StatusCode::REQUEST_TIMEOUT)
            .header(header::CONTENT_TYPE, "text/html; charset=utf-8")
            .body(Body::from(html))
            .unwrap_or_else(|_| {
                text_response(
                    StatusCode::REQUEST_TIMEOUT,
                    "Timed out waiting for the app to restart.",
                )
            });
    };
    let owner_cookie = cookie_value(&headers, &format!("rbwv-owner-{id}"));
    let owner_token = session.owner_token.read().await.clone();
    if !owner_cookie
        .as_deref()
        .is_some_and(|value| secret_matches(&owner_token, value))
        && !remote_ticket_allows_session(&state, &headers, &session.group)
    {
        return session_access_denied(&state, &headers, &format!("/wait/{id}"));
    }
    Response::builder()
        .status(StatusCode::OK)
        .header(header::CONTENT_TYPE, "text/plain; charset=utf-8")
        .header(header::CACHE_CONTROL, "no-store")
        .body(Body::from("Wait completed"))
        .unwrap_or_else(|_| text_response(StatusCode::OK, "Wait completed"))
}

async fn wait_for_session(state: &AppState, id: &str, timeout: Duration) -> Option<Arc<Session>> {
    let deadline = tokio::time::Instant::now() + timeout;
    loop {
        if let Some(session) = state.sessions.read().await.get(id).cloned() {
            return Some(session);
        }
        if tokio::time::Instant::now() >= deadline {
            return None;
        }
        tokio::time::sleep(Duration::from_millis(25)).await;
    }
}

async fn start_app(
    State(state): State<AppState>,
    AxumPath(id): AxumPath<String>,
    Query(query): Query<HashMap<String, String>>,
    headers: HeaderMap,
) -> Response<Body> {
    let Ok(id) = Uuid::parse_str(&id) else {
        return text_response(StatusCode::BAD_REQUEST, "Invalid session id");
    };
    let id = id.to_string();
    let session = wait_for_session(&state, &id, Duration::from_secs(60)).await;
    let Some(session) = session else {
        if !remote_ticket_is_authenticated(&state, &headers) {
            return ticket_challenge(&state, &headers, &format!("/app/{id}"));
        }
        return text_response(StatusCode::NOT_FOUND, "Session not found.");
    };
    let is_owner_role = query.get("role").is_some_and(|value| value == "owner");
    let owner_key_matches = is_owner_role
        && query
            .get("key")
            .is_some_and(|key| secret_matches(&session.owner_key, key));
    if !session.owner_key.is_empty() && is_owner_role && !owner_key_matches {
        return text_response(
            StatusCode::FORBIDDEN,
            "This link cannot open the owner's page.",
        );
    }
    let owner_cookie = cookie_value(&headers, &format!("rbwv-owner-{id}"));
    let token = session.owner_token.read().await.clone();
    let owner_request = (session.owner_key.is_empty() && is_owner_role)
        || owner_key_matches
        || owner_cookie
            .as_deref()
            .is_some_and(|value| secret_matches(&token, value));
    if owner_request {
        session
            .owner_holds_app
            .store(true, std::sync::atomic::Ordering::Release);
    }
    if !owner_request && !remote_ticket_allows_session(&state, &headers, &session.group) {
        return session_access_denied(&state, &headers, &format!("/app/{id}"));
    }
    if !session.owner_key.is_empty() && session.enable_mirrors && !owner_request {
        return redirect(&format!("/mirror/{id}"));
    }
    let newly_claimed = if !owner_request {
        if session
            .in_use
            .compare_exchange(
                false,
                true,
                std::sync::atomic::Ordering::AcqRel,
                std::sync::atomic::Ordering::Acquire,
            )
            .is_err()
        {
            let html = "<!doctype html><html lang='en'><head><title>Session In Use</title><meta charset='utf-8'></head><body style='margin:24px;font-family:Segoe UI,system-ui,sans-serif;text-align:center'><h2>This session is already in use</h2><p>Another browser currently has this session open.</p></body></html>";
            return Response::builder()
                .status(StatusCode::CONFLICT)
                .header(header::CONTENT_TYPE, "text/html; charset=utf-8")
                .body(Body::from(html))
                .unwrap_or_else(|_| {
                    text_response(StatusCode::CONFLICT, "This session is already in use.")
                });
        }
        true
    } else {
        !session
            .in_use
            .swap(true, std::sync::atomic::Ordering::AcqRel)
    };
    let mut page_cookie = None;
    if !owner_request {
        if let Some(voice) = &session.voice {
            let name = format!("rwv-voice-{id}");
            if let Some(page_key) = voice.grant_controller() {
                page_cookie = Some(format!(
                    "{name}={page_key}; Path=/{id}; HttpOnly; Secure; SameSite=Lax; Max-Age=60"
                ));
            }
        }
    }
    *session.captured_cookies.write().await =
        capture_cookies_json(&headers, state.authorization_enabled);
    if newly_claimed {
        let _ = state.client_events.send(());
        let _ = session
            .create_tx
            .send(Ok(WebMessageResponse {
                response: "browserAttached:".into(),
                url: String::new(),
                cookies: String::new(),
            }))
            .await;
    }
    let mut response = redirect(&root_redirect(&id, &query));
    if owner_request && !session.owner_key.is_empty() {
        let token = session.owner_token.read().await.clone();
        let secure = state.tls_enabled
            || headers
                .get("x-forwarded-proto")
                .and_then(|v| v.to_str().ok())
                .is_some_and(|v| v.eq_ignore_ascii_case("https"));
        let suffix = if secure { "; Secure" } else { "" };
        if let Ok(cookie) = HeaderValue::from_str(&format!(
            "rbwv-owner-{id}={token}; Path=/; SameSite=Strict{suffix}"
        )) {
            response.headers_mut().insert(header::SET_COOKIE, cookie);
        }
    }
    if let Some(cookie) = page_cookie {
        response.headers_mut().insert(
            header::CACHE_CONTROL,
            HeaderValue::from_static("no-store"),
        );
        if let Ok(cookie) = HeaderValue::from_str(&cookie) {
            response.headers_mut().append(header::SET_COOKIE, cookie);
        }
    }
    response
}

async fn nested_refresh(
    state: AppState,
    id: String,
    unused: String,
    query: HashMap<String, String>,
    raw_query: String,
    headers: HeaderMap,
) -> Response<Body> {
    if !unused.bytes().all(|byte| byte.is_ascii_alphabetic()) {
        return serve_file_path(state, id, unused, raw_query, headers, None).await;
    }
    let Ok(parsed) = Uuid::parse_str(&id) else {
        return text_response(StatusCode::BAD_REQUEST, "Invalid session id");
    };
    let id = parsed.to_string();
    let deadline = tokio::time::Instant::now() + Duration::from_secs(60);
    let session = loop {
        if let Some(session) = state.sessions.read().await.get(&id).cloned() {
            if session.file_tx.read().await.is_some() {
                break Some(session);
            }
        }
        if tokio::time::Instant::now() >= deadline {
            break None;
        }
        tokio::time::sleep(Duration::from_millis(100)).await;
    };
    let Some(session) = session else {
        if !remote_ticket_is_authenticated(&state, &headers) {
            return ticket_challenge(&state, &headers, &format!("/{id}/{unused}"));
        }
        let html = format!(
            "<!doctype html><html><head><title>Restart Failed</title></head><body><div style='color:#a94442;background:#f2dede;text-align:center;font:large Verdana'><p>Failed to start {id}.</p><p>Client id not found.</p></div></body></html>"
        );
        return Response::builder()
            .status(StatusCode::NOT_FOUND)
            .header(header::CONTENT_TYPE, "text/html; charset=utf-8")
            .body(Body::from(html))
            .unwrap_or_else(|_| text_response(StatusCode::NOT_FOUND, "Client id not found."));
    };
    let owner_role = query.get("role").is_some_and(|value| value == "owner");
    let owner_key_matches = owner_role
        && query
            .get("key")
            .is_some_and(|key| secret_matches(&session.owner_key, key));
    let owner_cookie = cookie_value(&headers, &format!("rbwv-owner-{id}"));
    let owner_token = session.owner_token.read().await.clone();
    let has_owner_cookie = owner_cookie
        .as_deref()
        .is_some_and(|value| secret_matches(&owner_token, value));
    let owner_request =
        (session.owner_key.is_empty() && owner_role) || owner_key_matches || has_owner_cookie;
    if !owner_request && !remote_ticket_allows_session(&state, &headers, &session.group) {
        return session_access_denied(&state, &headers, &format!("/{id}/{unused}"));
    }
    if !session.owner_key.is_empty() && session.enable_mirrors && !owner_request {
        return redirect(&format!("/mirror/{id}"));
    }

    let owner_first_page = has_owner_cookie
        && !session
            .owner_page_served
            .load(std::sync::atomic::Ordering::Acquire);
    if !session
        .page_served
        .load(std::sync::atomic::Ordering::Acquire)
        || owner_first_page
    {
        return root_page(
            State(state),
            AxumPath(id),
            Query(query),
            RawQuery(Some(raw_query)),
            headers,
        )
        .await;
    }

    if !session
        .restart_requested
        .swap(true, std::sync::atomic::Ordering::AcqRel)
    {
        session.restart_requested_notify.notify_one();
        let _ = session
            .create_tx
            .send(Ok(WebMessageResponse {
                response: "refreshed:".into(),
                url: String::new(),
                cookies: String::new(),
            }))
            .await;
        let _ = session.browser_messages.send(StringRequest {
            id: id.clone(),
            request: "restarting:".into(),
        });
    }
    let deadline = tokio::time::Instant::now() + Duration::from_secs(30);
    let mut client_shutdown = false;
    loop {
        let current = state.sessions.read().await.get(&id).cloned();
        if current
            .as_ref()
            .is_none_or(|current| !Arc::ptr_eq(current, &session))
        {
            client_shutdown = true;
            break;
        }
        if tokio::time::Instant::now() >= deadline {
            break;
        }
        tokio::time::sleep(Duration::from_millis(100)).await;
    }
    if client_shutdown {
        let process_name = html_escape(&session.process_name);
        let host_name = html_escape(&session.host_name);
        let title = if session.process_name.trim().is_empty() || session.host_name.trim().is_empty()
        {
            "Restarting".to_string()
        } else {
            format!("Restarting <b>{process_name}</b> on host <b>{host_name}</b>")
        };
        let html = format!(
            "<!doctype html><html lang='en'><head><title>Restarting...</title><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><script>var x=new XMLHttpRequest();x.onreadystatechange=function(){{if(x.readyState===4&&x.status===200)location.assign('/app/{id}');else if(x.readyState===4&&(x.status===408||x.status===400))document.getElementById('restarting').innerHTML=x.responseText;}};x.open('GET','/wait/{id}',true);x.send();</script></head><body style='margin:0;height:100%;background:#f1f2f3'><div id='restarting' style='margin:20px;text-align:center'><h1>{title}</h1><p>Waiting for the app to start again...</p></div></body></html>"
        );
        return Response::builder()
            .header(header::CONTENT_TYPE, "text/html; charset=utf-8")
            .header(header::CACHE_CONTROL, "no-store")
            .body(Body::from(html))
            .unwrap_or_else(|_| {
                text_response(
                    StatusCode::INTERNAL_SERVER_ERROR,
                    "Unable to create restart page",
                )
            });
    }

    let _ = session
        .create_tx
        .send(Ok(WebMessageResponse {
            response: "shutdown:".into(),
            url: String::new(),
            cookies: String::new(),
        }))
        .await;
    shutdown_session_if_current(&state, &id, &session, "restart-timeout").await;
    let html = format!(
        "<!doctype html><html><head><title>Restart Failed</title></head><body><div style='color:#a94442;background:#f2dede;text-align:center;font:large Verdana'><p>Failed to restart {}.</p><p>Running with Pid {} on system {}.</p></div></body></html>",
        html_escape(&session.process_name),
        session.pid,
        html_escape(&session.host_name)
    );
    Response::builder()
        .status(StatusCode::INTERNAL_SERVER_ERROR)
        .header(header::CONTENT_TYPE, "text/html; charset=utf-8")
        .body(Body::from(html))
        .unwrap_or_else(|_| {
            text_response(
                StatusCode::INTERNAL_SERVER_ERROR,
                "Unable to create restart failure page",
            )
        })
}

fn html_escape(value: &str) -> String {
    value
        .replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace('\'', "&#39;")
}

async fn root_page(
    State(state): State<AppState>,
    AxumPath(id): AxumPath<String>,
    Query(query): Query<HashMap<String, String>>,
    RawQuery(raw_query): RawQuery,
    headers: HeaderMap,
) -> Response<Body> {
    let Ok(parsed) = Uuid::parse_str(&id) else {
        if let Some(ref_id) = extract_session_id_from_referer(&headers) {
            return serve_file_path(
                state,
                ref_id,
                id,
                raw_query.unwrap_or_default(),
                headers,
                None,
            )
            .await;
        }
        return text_response(StatusCode::BAD_REQUEST, "Invalid session id");
    };
    let id = parsed.to_string();
    let session = wait_for_session(&state, &id, Duration::from_secs(60)).await;
    let Some(session) = session else {
        if !remote_ticket_is_authenticated(&state, &headers) {
            return ticket_challenge(&state, &headers, &format!("/{id}"));
        }
        return text_response(StatusCode::NOT_FOUND, "Session not found.");
    };
    let owner_role = query.get("role").is_some_and(|value| value == "owner");
    let owner_key_matches = owner_role
        && query
            .get("key")
            .is_some_and(|key| secret_matches(&session.owner_key, key));
    let owner_cookie = cookie_value(&headers, &format!("rbwv-owner-{id}"));
    let token = session.owner_token.read().await.clone();
    let owner_request = (session.owner_key.is_empty() && owner_role)
        || owner_key_matches
        || owner_cookie
            .as_deref()
            .is_some_and(|value| secret_matches(&token, value));
    if !owner_request && !remote_ticket_allows_session(&state, &headers, &session.group) {
        return session_access_denied(&state, &headers, &format!("/{id}"));
    }
    if !session.owner_key.is_empty() && session.enable_mirrors && !owner_request {
        return redirect(&format!("/mirror/{id}"));
    }
    if session
        .refresh_armed
        .swap(true, std::sync::atomic::Ordering::AcqRel)
    {
        if !session
            .restart_requested
            .swap(true, std::sync::atomic::Ordering::AcqRel)
        {
            session.restart_requested_notify.notify_one();
            let _ = session
                .create_tx
                .send(Ok(WebMessageResponse {
                    response: "refreshed:".into(),
                    url: String::new(),
                    cookies: String::new(),
                }))
                .await;
            let _ = session.browser_messages.send(StringRequest {
                id: id.clone(),
                request: "restarting:".into(),
            });
        }
        let deadline = tokio::time::Instant::now() + Duration::from_secs(30);
        let mut client_shutdown = false;
        loop {
            let current = state.sessions.read().await.get(&id).cloned();
            if current
                .as_ref()
                .is_none_or(|current| !Arc::ptr_eq(current, &session))
            {
                client_shutdown = true;
                break;
            }
            if tokio::time::Instant::now() >= deadline {
                break;
            }
            tokio::time::sleep(Duration::from_millis(100)).await;
        }
        if client_shutdown {
            let process_name = html_escape(&session.process_name);
            let host_name = html_escape(&session.host_name);
            let title = if session.process_name.trim().is_empty()
                || session.host_name.trim().is_empty()
            {
                "Restarting".to_string()
            } else {
                format!("Restarting <b>{process_name}</b> on host <b>{host_name}</b>")
            };
            let html = format!(
                "<!doctype html><html lang='en'><head><title>Restarting...</title><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><script>var x=new XMLHttpRequest();x.onreadystatechange=function(){{if(x.readyState===4&&x.status===200)location.assign('/app/{id}');else if(x.readyState===4&&(x.status===408||x.status===400))document.getElementById('restarting').innerHTML=x.responseText;}};x.open('GET','/wait/{id}',true);x.send();</script></head><body style='margin:0;height:100%;background:#f1f2f3'><div id='restarting' style='margin:20px;text-align:center'><h1>{title}</h1><p>Waiting for the app to start again...</p></div></body></html>"
            );
            return Response::builder()
                .header(header::CONTENT_TYPE, "text/html; charset=utf-8")
                .header(header::CACHE_CONTROL, "no-store")
                .body(Body::from(html))
                .unwrap_or_else(|_| {
                    text_response(
                        StatusCode::INTERNAL_SERVER_ERROR,
                        "Unable to create restart page",
                    )
                });
        }
        shutdown_session_if_current(&state, &id, &session, "restart-timeout").await;
        let html = format!(
            "<!doctype html><html><head><title>Restart Failed</title></head><body><div style='color:#a94442;background:#f2dede;text-align:center;font:large Verdana'><p>Failed to restart {}.</p><p>Running with Pid {} on system {}.</p></div></body></html>",
            html_escape(&session.process_name),
            session.pid,
            html_escape(&session.host_name)
        );
        return Response::builder()
            .status(StatusCode::REQUEST_TIMEOUT)
            .header(header::CONTENT_TYPE, "text/html; charset=utf-8")
            .body(Body::from(html))
            .unwrap_or_else(|_| text_response(StatusCode::REQUEST_TIMEOUT, "Restart failed."));
    }
    *session.captured_cookies.write().await =
        capture_cookies_json(&headers, state.authorization_enabled);
    let voice_cookie_name = format!("rwv-voice-{id}");
    let voice_cookie = cookie_value(&headers, &voice_cookie_name);
    let controller_key = session
        .voice
        .as_ref()
        .and_then(|voice| voice.take_controller_page(voice_cookie.as_deref()));
    let had_voice_key = controller_key.is_some();
    if !session
        .in_use
        .swap(true, std::sync::atomic::Ordering::AcqRel)
    {
        let _ = state.client_events.send(());
        let _ = session
            .create_tx
            .send(Ok(WebMessageResponse {
                response: "browserAttached:".into(),
                url: String::new(),
                cookies: String::new(),
            }))
            .await;
    }
    let host_path = session.html_host_path.read().await.clone();
    let has_owner_cookie = owner_cookie
        .as_deref()
        .is_some_and(|value| constant_time_eq(value.as_bytes(), token.as_bytes()));
    let mut response = serve_file_path(
        state,
        id.clone(),
        host_path,
        raw_query.unwrap_or_default(),
        headers,
        controller_key,
    )
    .await;
    if had_voice_key {
        response.headers_mut().insert(
            header::CACHE_CONTROL,
            HeaderValue::from_static("no-store"),
        );
        if let Ok(clear) = HeaderValue::from_str(&format!(
            "{voice_cookie_name}=; Path=/{id}; HttpOnly; Secure; SameSite=Lax; Max-Age=0"
        )) {
            response.headers_mut().append(header::SET_COOKIE, clear);
        }
    }
    if response.status().is_success() {
        session
            .page_served
            .store(true, std::sync::atomic::Ordering::Release);
        if has_owner_cookie {
            session
                .owner_page_served
                .store(true, std::sync::atomic::Ordering::Release);
        }
    }
    response
}

async fn mirror_page(
    State(state): State<AppState>,
    AxumPath(id): AxumPath<String>,
    RawQuery(raw_query): RawQuery,
    headers: HeaderMap,
) -> Response<Body> {
    let Ok(parsed) = Uuid::parse_str(&id) else {
        return text_response(StatusCode::BAD_REQUEST, "Invalid session id");
    };
    let id = parsed.to_string();
    let session = wait_for_session(&state, &id, Duration::from_secs(60)).await;
    let Some(session) = session else {
        if !remote_ticket_is_authenticated(&state, &headers) {
            return ticket_challenge(&state, &headers, &format!("/mirror/{id}"));
        }
        return text_response(StatusCode::NOT_FOUND, "Session not found.");
    };
    let owner_cookie = cookie_value(&headers, &format!("rbwv-owner-{id}"));
    let owner_token = session.owner_token.read().await.clone();
    if !owner_cookie
        .as_deref()
        .is_some_and(|value| secret_matches(&owner_token, value))
        && !remote_ticket_allows_session(&state, &headers, &session.group)
    {
        return session_access_denied(&state, &headers, &format!("/mirror/{id}"));
    }
    if !session.enable_mirrors {
        return text_response(StatusCode::BAD_REQUEST, "Mirroring is not enabled");
    }
    // An app that started without its own page (DeferLocalWebView) opens it when it hears that someone is waiting.
    if session.local_page_events && !session.in_use.load(std::sync::atomic::Ordering::Acquire) {
        let _ = session
            .create_tx
            .send(Ok(WebMessageResponse {
                response: "localPageNeeded:".into(),
                url: String::new(),
                cookies: String::new(),
            }))
            .await;
    }
    let primary_deadline = tokio::time::Instant::now() + Duration::from_secs(10);
    while !session.in_use.load(std::sync::atomic::Ordering::Acquire)
        || session.file_tx.read().await.is_none()
    {
        if tokio::time::Instant::now() >= primary_deadline {
            break;
        }
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    if !session.in_use.load(std::sync::atomic::Ordering::Acquire)
        || session.file_tx.read().await.is_none()
    {
        let waiting_for = if session.process_name.trim().is_empty()
            || session.host_name.trim().is_empty()
        {
            "Waiting for the app to open on the PC".to_string()
        } else {
            format!(
                "Waiting for <b>{}</b> to open on <b>{}</b>",
                html_escape(&session.process_name),
                html_escape(&session.host_name)
            )
        };
        let html = format!(
            "<!DOCTYPE html><html lang='en' style='height: 100%;'><head><title>Waiting...</title><meta charset='utf-8'><meta name='viewport' content='width=device-width, initial-scale=1'><meta http-equiv='refresh' content='3'></head><body style='margin:0; width:100%; height:100%; background-color:#f1f2f3; font-family:sans-serif;'><div id='waiting' role='status' style='padding-top:20vh; text-align:center; color:#333;'>{waiting_for}&hellip;<br><small>This page will connect by itself.</small></div></body></html>"
        );
        return Response::builder()
            .status(StatusCode::SERVICE_UNAVAILABLE)
            .header(header::CONTENT_TYPE, "text/html; charset=utf-8")
            .header(header::RETRY_AFTER, "3")
            .header(header::CACHE_CONTROL, "no-store")
            .body(Body::from(html))
            .unwrap_or_else(|_| {
                text_response(
                    StatusCode::SERVICE_UNAVAILABLE,
                    "Waiting for the app to open on the PC.",
                )
            });
    }
    let _ = session
        .create_tx
        .send(Ok(WebMessageResponse {
            response: "browserAttached:".into(),
            url: String::new(),
            cookies: String::new(),
        }))
        .await;
    let host_path = session.html_host_path.read().await.clone();
    let voice_key = if session
        .owner_holds_app
        .load(std::sync::atomic::Ordering::Acquire)
    {
        session
            .voice
            .as_ref()
            .and_then(|voice| voice.take_controller_for_mirror())
    } else {
        None
    };
    let has_voice_key = voice_key.is_some();
    let session_id = id.clone();
    let mut response = serve_file_path(
        state,
        id,
        host_path,
        raw_query.unwrap_or_default(),
        headers,
        voice_key,
    )
    .await;
    // With no "browser stream opened" after this, the page's script did not get as far as connecting.
    info!(session_id = %session_id, status = response.status().as_u16(), "mirror page served");
    if has_voice_key {
        response.headers_mut().insert(
            header::CACHE_CONTROL,
            HeaderValue::from_static("no-store"),
        );
    }
    response
}

fn cookie_value(headers: &HeaderMap, name: &str) -> Option<String> {
    headers
        .get_all(header::COOKIE)
        .iter()
        .filter_map(|value| value.to_str().ok())
        .find_map(|cookies| cookie_value_from_string(cookies, name))
}

fn root_redirect(id: &str, query: &HashMap<String, String>) -> String {
    let keep = ["role", "control"]
        .into_iter()
        .filter_map(|key| query.get(key).map(|value| format!("{key}={value}")))
        .collect::<Vec<_>>();
    if keep.is_empty() {
        format!("/{id}")
    } else {
        format!("/{id}?{}", keep.join("&"))
    }
}

fn redirect(location: &str) -> Response<Body> {
    Response::builder()
        .status(StatusCode::SEE_OTHER)
        .header(header::LOCATION, location)
        .body(Body::empty())
        .unwrap_or_else(|_| text_response(StatusCode::INTERNAL_SERVER_ERROR, "Unable to redirect"))
}

async fn serve_file(
    State(state): State<AppState>,
    AxumPath((id, path)): AxumPath<(String, String)>,
    Query(query): Query<HashMap<String, String>>,
    RawQuery(raw_query): RawQuery,
    headers: HeaderMap,
) -> Response<Body> {
    if Uuid::parse_str(&id).is_err() {
        if let Some(ref_id) = extract_session_id_from_referer(&headers) {
            return serve_file_path(
                state,
                ref_id,
                format!("{id}/{path}"),
                raw_query.unwrap_or_default(),
                headers,
                None,
            )
            .await;
        }
    }
    if !path.contains('/') && path.bytes().all(|byte| byte.is_ascii_alphabetic()) {
        return nested_refresh(
            state,
            id,
            path,
            query,
            raw_query.unwrap_or_default(),
            headers,
        )
        .await;
    }
    serve_file_path(
        state,
        id,
        path,
        raw_query.unwrap_or_default(),
        headers,
        None,
    )
    .await
}

async fn serve_file_path(
    state: AppState,
    id: String,
    raw_path: String,
    raw_query: String,
    headers: HeaderMap,
    voice_controller_key: Option<String>,
) -> Response<Body> {
    state
        .http_requests
        .fetch_add(1, std::sync::atomic::Ordering::Relaxed);
    let Ok(id) = Uuid::parse_str(&id) else {
        return text_response(
            StatusCode::BAD_REQUEST,
            "Invalid request path. Expected format: /clientId/subPath",
        );
    };
    let id = id.to_string();
    let Some(session) = state.sessions.read().await.get(&id).cloned() else {
        if !remote_ticket_is_authenticated(&state, &headers) {
            return ticket_challenge(&state, &headers, &format!("/{id}/{raw_path}"));
        }
        return text_response(StatusCode::NOT_FOUND, "Session not found.");
    };
    let owner_cookie = cookie_value(&headers, &format!("rbwv-owner-{id}"));
    let owner_token = session.owner_token.read().await.clone();
    let admin_ok = has_valid_admin_key(
        &state,
        headers
            .get("x-admin-key")
            .and_then(|value| value.to_str().ok()),
    );
    if !admin_ok
        && !owner_cookie
            .as_deref()
            .is_some_and(|value| secret_matches(&owner_token, value))
        && !remote_ticket_allows_session(&state, &headers, &session.group)
    {
        return session_access_denied(&state, &headers, &format!("/{id}/{raw_path}"));
    }
    let mut path = normalize_path(&raw_path);
    if path.is_empty() {
        path = "index.html".into();
    }
    let host_path = normalize_path(&session.html_host_path.read().await);
    let rewrite_host_page = path.eq_ignore_ascii_case(&host_path);
    let file_tx = {
        let deadline = tokio::time::Instant::now() + Duration::from_secs(60);
        loop {
            if let Some(tx) = session.file_tx.read().await.clone() {
                break Some(tx);
            }
            if !state.sessions.read().await.contains_key(&id)
                || tokio::time::Instant::now() >= deadline
            {
                break None;
            }
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
    };
    let Some(file_tx) = file_tx else {
        return text_response(
            StatusCode::SERVICE_UNAVAILABLE,
            "Desktop client file stream is not connected.",
        );
    };
    let request_id = Uuid::new_v4().to_string();
    let content_type = mime_guess::from_path(&path)
        .first_or_octet_stream()
        .to_string();
    let request_uri = format!(
        "/{}{}",
        path.trim_start_matches('/'),
        if raw_query.is_empty() {
            String::new()
        } else {
            format!("?{raw_query}")
        }
    );
    let (metadata_tx, metadata_rx) = oneshot::channel();
    session
        .pending
        .lock()
        .await
        .insert(request_id.clone(), Pending::Metadata(metadata_tx));
    if file_tx
        .send(ServerFileReadRequest {
            client_id: id.clone(),
            request_id: request_id.clone(),
            path: path.clone(),
            request_type: 0,
            request_uri,
            content_type: content_type.clone(),
        })
        .await
        .is_err()
    {
        session.pending.lock().await.remove(&request_id);
        return text_response(
            StatusCode::SERVICE_UNAVAILABLE,
            "Desktop client file stream is not connected.",
        );
    }
    let metadata = match tokio::time::timeout(Duration::from_secs(60), metadata_rx).await {
        Ok(Ok(metadata)) => metadata,
        _ => {
            session.pending.lock().await.remove(&request_id);
            return text_response(
                StatusCode::GATEWAY_TIMEOUT,
                "Error retrieving file metadata from client.",
            );
        }
    };
    if metadata.status_code != StatusCode::OK.as_u16() as i32 {
        let code = StatusCode::from_u16(metadata.status_code as u16)
            .unwrap_or(StatusCode::INTERNAL_SERVER_ERROR);
        let mut response = text_response(code, &format!("There is no content at {path}"));
        response.headers_mut().insert(
            header::CACHE_CONTROL,
            HeaderValue::from_static("no-cache, max-age=0, must-revalidate, no-store"),
        );
        return response;
    }
    let use_client_cache = !rewrite_host_page
        && state
            .client_cache
            .load(std::sync::atomic::Ordering::Relaxed);
    let mut builder = Response::builder().status(StatusCode::OK);
    if !rewrite_host_page {
        builder = builder.header(header::CONTENT_TYPE, &content_type);
    }
    if rewrite_host_page {
        builder = builder.header(header::CACHE_CONTROL, "no-store");
    } else if let Some(cache_control) = normalize_cache_control(&metadata.cache_control) {
        builder = builder.header(header::CACHE_CONTROL, cache_control);
    } else if use_client_cache {
        builder = builder.header(header::CACHE_CONTROL, "public,max-age=3600");
    }
    if use_client_cache {
        builder = builder.header(header::ETAG, metadata.e_tag.as_str());
        if (-62_135_596_800..=253_402_300_799).contains(&metadata.last_modified) {
            let seconds = metadata.last_modified.unsigned_abs();
            let date = if metadata.last_modified < 0 {
                std::time::UNIX_EPOCH.checked_sub(Duration::from_secs(seconds))
            } else {
                std::time::UNIX_EPOCH.checked_add(Duration::from_secs(seconds))
            };
            if let Some(date) = date {
                builder = builder.header(header::LAST_MODIFIED, httpdate::fmt_http_date(date));
            }
        }
    }
    if use_client_cache
        && headers
            .get(header::IF_NONE_MATCH)
            .is_some_and(|value| etag_matches(value, &metadata.e_tag))
    {
        return builder
            .status(StatusCode::NOT_MODIFIED)
            .body(Body::empty())
            .unwrap();
    }

    let use_server_cache = state
        .server_cache
        .load(std::sync::atomic::Ordering::Relaxed);
    if use_server_cache {
        let cached = {
            let mut cache = session.file_cache.lock().await;
            let now = tokio::time::Instant::now();
            cache.retain(|_, entry| entry.expires_at > now);
            cache
                .get(&path)
                .filter(|entry| entry.etag == metadata.e_tag)
                .map(|entry| entry.bytes.clone())
        };
        if let Some(bytes) = cached {
            return response_from_file_bytes(
                builder,
                bytes,
                rewrite_host_page,
                &id,
                &state.grpc_public_uri,
                voice_controller_key.as_deref(),
            );
        }
    }

    let (chunk_tx, mut chunk_rx) = mpsc::channel(8);
    session
        .pending
        .lock()
        .await
        .insert(request_id.clone(), Pending::FileData(chunk_tx));
    if file_tx
        .send(ServerFileReadRequest {
            client_id: id.clone(),
            request_id: request_id.clone(),
            path: path.clone(),
            request_type: 1,
            request_uri: String::new(),
            content_type: String::new(),
        })
        .await
        .is_err()
    {
        session.pending.lock().await.remove(&request_id);
        return text_response(
            StatusCode::SERVICE_UNAVAILABLE,
            "Desktop client file stream is not connected.",
        );
    }
    if rewrite_host_page || use_server_cache {
        let mut bytes = Vec::with_capacity(metadata.length.max(0) as usize);
        let mut completed = false;
        while let Some(chunk) = chunk_rx.recv().await {
            if chunk.is_empty() {
                completed = true;
                break;
            }
            bytes.extend_from_slice(&chunk);
        }
        if !completed {
            session.pending.lock().await.remove(&request_id);
            return text_response(
                StatusCode::BAD_GATEWAY,
                "Desktop client ended the file transfer before completion.",
            );
        }
        if use_server_cache {
            session.file_cache.lock().await.insert(
                path.clone(),
                CachedFile {
                    etag: metadata.e_tag,
                    bytes: Bytes::from(bytes.clone()),
                    expires_at: tokio::time::Instant::now() + state.cache_timeout,
                },
            );
        }
        return response_from_file_bytes(
            builder,
            Bytes::from(bytes),
            rewrite_host_page,
            &id,
            &state.grpc_public_uri,
            voice_controller_key.as_deref(),
        );
    }
    let (body_tx, body_rx) =
        tokio::sync::mpsc::channel::<Result<Bytes, std::convert::Infallible>>(8);
    tokio::spawn(async move {
        while let Some(chunk) = chunk_rx.recv().await {
            if chunk.is_empty() {
                break;
            }
            if body_tx.send(Ok(chunk)).await.is_err() {
                break;
            }
        }
    });
    builder
        .header(header::CONTENT_LENGTH, metadata.length)
        .body(Body::from_stream(ReceiverStream::new(body_rx)))
        .unwrap_or_else(|_| {
            text_response(
                StatusCode::INTERNAL_SERVER_ERROR,
                "Unable to build file response",
            )
        })
}

fn normalize_cache_control(value: &str) -> Option<HeaderValue> {
    const DEFAULT: &str = "no-cache, max-age=0, must-revalidate, no-store";
    if value.is_empty() {
        return None;
    }
    let normalized =
        if value.trim().is_empty() || value.contains(['\r', '\n']) || value.len() > 1024 {
            DEFAULT
        } else {
            value
        };
    Some(HeaderValue::from_str(normalized).unwrap_or_else(|_| HeaderValue::from_static(DEFAULT)))
}

fn response_from_file_bytes(
    mut builder: http::response::Builder,
    bytes: Bytes,
    rewrite_host_page: bool,
    id: &str,
    grpc_uri: &str,
    voice_controller_key: Option<&str>,
) -> Response<Body> {
    if rewrite_host_page {
        let html = String::from_utf8_lossy(&bytes);
        let mut rewritten = rewrite_host_html(&html, id, grpc_uri);
        if let Some(key) = voice_controller_key {
            rewritten.push_str(&VoiceRoom::controller_script(id, key));
        }
        builder = builder
            .header(header::CONTENT_TYPE, "text/html; charset=utf-8")
            .header(header::CONTENT_LENGTH, rewritten.len());
        builder.body(Body::from(rewritten)).unwrap_or_else(|_| {
            text_response(
                StatusCode::INTERNAL_SERVER_ERROR,
                "Unable to build host page response",
            )
        })
    } else {
        builder
            .header(header::CONTENT_LENGTH, bytes.len())
            .body(Body::from(bytes))
            .unwrap_or_else(|_| {
                text_response(
                    StatusCode::INTERNAL_SERVER_ERROR,
                    "Unable to build file response",
                )
            })
    }
}

fn rewrite_host_html(html: &str, id: &str, _grpc_uri: &str) -> String {
    static BASE_TAG: std::sync::OnceLock<regex::Regex> = std::sync::OnceLock::new();
    let base = BASE_TAG.get_or_init(|| {
        regex::Regex::new(r#"(?i)<base([^>]*href\s*=\s*)(["'])[^"']*["']"#).expect("base tag regex")
    });
    base.replace(html, |captures: &regex::Captures<'_>| {
        format!(
            "<base{}{}/{}/{}",
            &captures[1], &captures[2], id, &captures[2]
        )
    })
    .into_owned()
}

fn normalize_path(path: &str) -> String {
    let path = path.replace('\\', "/");
    let mut path = path.trim_matches('/').to_string();
    while path
        .get(..8)
        .is_some_and(|prefix| prefix.eq_ignore_ascii_case("wwwroot/"))
    {
        path = path[8..].to_string();
    }
    if path.eq_ignore_ascii_case("wwwroot") {
        String::new()
    } else {
        path
    }
}

fn etag_matches(header: &HeaderValue, etag: &str) -> bool {
    let Some(value) = header.to_str().ok() else {
        return false;
    };
    fn normalize(s: &str) -> &str {
        let trimmed = s.trim();
        let unweak = trimmed
            .strip_prefix("W/")
            .or_else(|| trimmed.strip_prefix("w/"))
            .unwrap_or(trimmed);
        unweak.trim().trim_matches('"')
    }
    let candidate = normalize(etag);
    !candidate.is_empty()
        && value
            .split(',')
            .any(|part| part.trim() == "*" || normalize(part) == candidate)
}

fn text_response(status: StatusCode, text: &str) -> Response<Body> {
    Response::builder()
        .status(status)
        .header(header::CONTENT_TYPE, "text/plain; charset=utf-8")
        .body(Body::from(text.to_owned()))
        .unwrap()
}

fn is_benign_stream_disconnect(error: &Status) -> bool {
    if matches!(error.code(), tonic::Code::Cancelled) {
        return true;
    }
    let mut current = std::error::Error::source(error);
    while let Some(err) = current {
        if let Some(io_err) = err.downcast_ref::<std::io::Error>() {
            if matches!(
                io_err.kind(),
                std::io::ErrorKind::UnexpectedEof
                    | std::io::ErrorKind::ConnectionReset
                    | std::io::ErrorKind::ConnectionAborted
                    | std::io::ErrorKind::BrokenPipe
            ) {
                return true;
            }
        }
        current = err.source();
    }
    let formatted = format!("{error:?}");
    formatted.contains("UnexpectedEof")
        || formatted.contains("without sending TLS close_notify")
        || formatted.contains("ConnectionReset")
        || formatted.contains("BrokenPipe")
}

#[cfg(test)]
mod tests {
    use super::*;
    use agent::agent_admin_server::AgentAdmin;

    fn test_state() -> AppState {
        AppState {
            sessions: Default::default(),
            client_cache: Default::default(),
            server_cache: Default::default(),
            cache_settings_path: None,
            cache_settings_lock: Arc::new(std::sync::Mutex::new(())),
            cache_timeout: Duration::from_secs(600),
            client_events: tokio::sync::broadcast::channel(16).0,
            started: Instant::now(),
            grpc_public_uri: String::new(),
            http_requests: Default::default(),
            grpc_streams: Default::default(),
            event_log: Default::default(),
            process_metrics: Arc::new(std::sync::Mutex::new((Instant::now(), process_metrics()))),
            agents: Default::default(),
            agent_events: tokio::sync::broadcast::channel(16).0,
            agent_connection_id: Default::default(),
            enrollment_keys: Vec::new(),
            require_agent_keys: false,
            admin_key: Some("key".into()),
            authorization_enabled: false,
            ticket_authority: None,
            ticket_secret: None,
            ticket_login_url: None,
            allow_unregistered_groups: false,
            group_cache: Default::default(),
            http_client: reqwest::Client::new(),
            latest_release: Default::default(),
            launches: Default::default(),
            launch_events: tokio::sync::broadcast::channel(16).0,
            public_base_url: Some("https://relay.example".into()),
            metrics_events: tokio::sync::broadcast::channel(16).0,
            alert_events: tokio::sync::broadcast::channel(16).0,
            actions: Default::default(),
            update_state: Default::default(),
            update_events: tokio::sync::broadcast::channel(16).0,
            uninstall_state: Default::default(),
            uninstall_events: tokio::sync::broadcast::channel(16).0,
            tls_enabled: false,
            ping_interval: Duration::from_secs(30),
            session_controllers: Default::default(),
            shutdown_reasons: Default::default(),
        }
    }

    /// Adds an online agent and returns the commands sent to it.
    async fn add_agent(state: &AppState, machine_id: &str) -> mpsc::Receiver<agent::HubCommand> {
        let (commands, received) = mpsc::channel(16);
        state.agents.write().await.insert(
            machine_id,
            AgentRecord {
                info: agent::AgentInfo {
                    machine_id: machine_id.into(),
                    online: true,
                    ..Default::default()
                },
                commands,
                token_hash: None,
                connection_id: 1,
                disconnect: tokio::sync::watch::channel(false).0,
            },
        );
        received
    }

    fn admin(state: &AppState) -> AgentAdminService {
        AgentAdminService {
            state: state.clone(),
        }
    }

    fn admin_request<T>(message: T) -> Request<T> {
        let mut request = Request::new(message);
        request
            .metadata_mut()
            .insert("x-admin-key", "key".parse().unwrap());
        request
    }

    fn update(id: &str, stage: &str) -> agent::UpdateRpcdProgress {
        agent::UpdateRpcdProgress {
            request_id: id.into(),
            stage: stage.into(),
            ..Default::default()
        }
    }

    async fn watch_update(state: &AppState, machine_id: &str, request_id: &str) -> UpdateOutbound {
        let request = admin_request(agent::UpdateRpcdWatchRequest {
            machine_id: machine_id.into(),
            request_id: request_id.into(),
        });
        let watch = admin(state).watch_update_rpcd(request).await;
        watch.expect("the watch opens").into_inner()
    }

    async fn next_update(watch: &mut UpdateOutbound) -> Option<(String, String)> {
        tokio::time::timeout(Duration::from_secs(5), watch.next())
            .await
            .expect("a snapshot or the end")
            .map(|progress| {
                let progress = progress.expect("a snapshot");
                (progress.request_id, progress.stage)
            })
    }

    fn seen(id: &str, stage: &str) -> Option<(String, String)> {
        Some((id.into(), stage.into()))
    }

    #[tokio::test]
    async fn watching_the_latest_update_moves_on_to_a_newer_request() {
        let state = test_state();
        let _commands = add_agent(&state, "PC-1").await;
        record_update_progress(&state, "PC-1", update("first", "downloading")).await;
        let mut latest = watch_update(&state, "pc-1", "").await;
        let mut first = watch_update(&state, "pc-1", "FIRST").await;
        assert_eq!(next_update(&mut latest).await, seen("first", "downloading"));
        assert_eq!(next_update(&mut first).await, seen("first", "downloading"));

        record_update_progress(&state, "PC-1", update("second", "downloading")).await;
        record_update_progress(&state, "PC-1", update("first", "failed")).await;
        record_update_progress(&state, "PC-1", update("second", "succeeded")).await;

        assert_eq!(next_update(&mut latest).await, seen("second", "downloading"));
        assert_eq!(next_update(&mut latest).await, seen("second", "succeeded"));
        assert_eq!(next_update(&mut latest).await, None);
        assert_eq!(next_update(&mut first).await, seen("first", "failed"));
        assert_eq!(next_update(&mut first).await, None);
    }

    #[tokio::test]
    async fn an_idle_status_is_delivered_but_not_kept() {
        let state = test_state();
        let mut commands = add_agent(&state, "PC-1").await;
        let mut watch = watch_update(&state, "PC-1", "").await;
        assert!(matches!(
            commands.recv().await.and_then(|command| command.body),
            Some(agent::hub_command::Body::UpdateRpcdStatus(_))
        ));
        record_update_progress(&state, "PC-1", update("", "idle")).await;
        assert_eq!(next_update(&mut watch).await, seen("", "idle"));
        assert!(state.update_state.lock().await.stored("PC-1", "").is_none());
    }

    #[tokio::test]
    async fn a_watch_ends_with_too_old_when_the_agent_never_answers() {
        let state = test_state();
        let watch = || ProgressWatch {
            machine_id: "PC-1".into(),
            request_id: String::new(),
            initial: None,
            events: state.update_events.subscribe(),
        };
        let (tx, mut rx) = mpsc::channel(4);
        let silent = watch();
        // Another computer's update is not an answer.
        record_update_progress(&state, "PC-2", update("other", "downloading")).await;
        silent.run(state.clone(), tx, Duration::from_millis(50)).await;
        let error = rx.recv().await.unwrap().unwrap_err();
        assert_eq!(error.code(), tonic::Code::FailedPrecondition);
        assert_eq!(error.message(), "This agent cannot install RPCD updates.");

        // Once it has answered, silence is fine.
        let (tx, mut rx) = mpsc::channel(4);
        let answered = watch();
        record_update_progress(&state, "PC-1", update("mine", "downloading")).await;
        tokio::spawn(answered.run(state.clone(), tx, Duration::from_millis(50)));
        assert_eq!(rx.recv().await.unwrap().unwrap().request_id, "mine");
        let more = tokio::time::timeout(Duration::from_millis(200), rx.recv()).await;
        assert!(more.is_err(), "the watch stays open");
    }

    #[tokio::test]
    async fn a_watch_that_fell_behind_goes_on_from_the_stored_snapshot() {
        let state = test_state();
        let watch = ProgressWatch {
            machine_id: "PC-1".into(),
            request_id: String::new(),
            initial: None,
            events: state.update_events.subscribe(),
        };
        for percent in 0..40 {
            let mut progress = update("a", "downloading");
            progress.percent = percent;
            record_update_progress(&state, "PC-1", progress).await;
        }
        record_update_progress(&state, "PC-1", update("a", "succeeded")).await;
        let (tx, mut rx) = mpsc::channel(64);
        watch.run(state.clone(), tx, Duration::from_secs(5)).await;
        assert_eq!(rx.recv().await.unwrap().unwrap().stage, "succeeded");
        assert!(rx.recv().await.is_none());
    }

    #[tokio::test]
    async fn an_update_whose_caller_gave_up_does_not_block_the_next_one() {
        let state = test_state();
        let _commands = add_agent(&state, "PC-1").await;
        let start = || {
            let service = admin(&state);
            let request = admin_request(agent::UpdateRpcdAdminRequest {
                machine_id: "pc-1".into(),
                approved: true,
                ..Default::default()
            });
            async move { service.update_rpcd(request).await }
        };
        // Dropped without an answer, as when the caller disconnects.
        let gave_up = tokio::time::timeout(Duration::from_millis(50), start()).await;
        assert!(gave_up.is_err());

        let next = tokio::spawn(start());
        tokio::time::sleep(Duration::from_millis(50)).await;
        assert_eq!(
            start().await.unwrap().into_inner().stage,
            "refused",
            "one that is still waiting does block"
        );
        record_update_progress(&state, "PC-1", update("new", "downloading")).await;
        assert_eq!(next.await.unwrap().unwrap().into_inner().request_id, "new");

        // Only what reached the computer is in the activity log, under the id it registered with.
        let cancel = |machine_id: &str| {
            let service = admin(&state);
            let request = admin_request(agent::UpdateRpcdWatchRequest {
                machine_id: machine_id.into(),
                ..Default::default()
            });
            async move { service.cancel_update_rpcd(request).await }
        };
        assert!(!cancel("nope").await.unwrap().into_inner().sent);
        assert!(cancel("pc-1").await.unwrap().into_inner().sent);
        let mut log = state.actions.subscribe();
        let logged = std::iter::from_fn(|| log.try_recv().ok())
            .map(|action| (action.machine_id, action.action))
            .collect::<Vec<_>>();
        let expected = [actions::UPDATE_REQUESTED, actions::UPDATE_CANCELLED]
            .map(|action| ("PC-1".to_owned(), action.to_owned()));
        assert_eq!(logged, expected);
    }

    #[tokio::test]
    async fn an_unknown_computer_is_refused_in_the_reply() {
        let state = test_state();
        let service = admin(&state);
        for (machine_id, error) in [
            ("nope", "That computer isn't registered with the relay"),
            (" ", "No computer was chosen"),
        ] {
            let start = service
                .start_session(admin_request(agent::StartSessionRequest {
                    machine_id: machine_id.into(),
                    ..Default::default()
                }))
                .await
                .unwrap()
                .into_inner();
            assert!(!start.accepted);
            assert_eq!(start.error, error);
            let collect = service
                .collect_metrics(admin_request(agent::CollectMetricsRequest {
                    machine_id: machine_id.into(),
                }))
                .await
                .unwrap()
                .into_inner();
            assert!(!collect.sent);
            assert_eq!(collect.error, error);
            let end = service
                .end_session(admin_request(agent::EndSessionRequest {
                    machine_id: machine_id.into(),
                    ..Default::default()
                }))
                .await
                .unwrap()
                .into_inner();
            assert_eq!(
                end.outcome,
                agent::EndSessionOutcome::EndSessionNotFound as i32
            );
            service
                .ack_metrics(admin_request(agent::MetricsAckRequest {
                    machine_id: machine_id.into(),
                    through_seq: 1,
                }))
                .await
                .unwrap();
            let update = service
                .update_rpcd(admin_request(agent::UpdateRpcdAdminRequest {
                    machine_id: machine_id.into(),
                    ..Default::default()
                }))
                .await
                .unwrap_err();
            assert_eq!(update.code(), tonic::Code::NotFound);
        }
    }

    #[test]
    fn uploads_are_trimmed_to_the_limits() {
        let run = trim_run(agent::MetricsRun {
            run_id: "r".repeat(100),
            seq: 7,
            summary: "é".repeat(400),
            metrics: vec![
                agent::MetricValue {
                    id: " ".into(),
                    ..Default::default()
                },
                agent::MetricValue {
                    id: "nan".into(),
                    value: f64::NAN,
                    ..Default::default()
                },
                agent::MetricValue {
                    id: "ok".into(),
                    unit: "u".repeat(20),
                    value: 1.5,
                    ..Default::default()
                },
            ],
            ..Default::default()
        });
        assert_eq!((run.run_id.len(), run.seq), (64, 7));
        assert_eq!(run.summary.chars().count(), 300);
        assert_eq!(run.metrics.len(), 1);
        assert_eq!((run.metrics[0].value, run.metrics[0].unit.len()), (1.5, 16));

        let alert = trim_alert(agent::AgentAlert {
            count: 0,
            source_events: (1..=6)
                .map(|id| agent::AlertSourceEvent {
                    event_id: id,
                    ..Default::default()
                })
                .collect(),
            related_checks: ["A", " a ", "", "B"].map(String::from).to_vec(),
            ..Default::default()
        });
        assert_eq!(alert.count, 1);
        let events = alert.source_events.iter().map(|e| e.event_id);
        assert_eq!(events.collect::<Vec<_>>(), [3, 4, 5, 6]);
        assert_eq!(alert.related_checks, ["A", "B"]);
    }

    #[test]
    fn app_message_names_are_printable_ascii_up_to_128() {
        assert!(app_message_name_is_valid("checks.run@1"));
        assert!(!app_message_name_is_valid(""));
        assert!(!app_message_name_is_valid("checks run"));
        assert!(!app_message_name_is_valid("chécks"));
        assert!(app_message_name_is_valid(&"a".repeat(128)));
        assert!(!app_message_name_is_valid(&"a".repeat(129)));
    }

    #[test]
    fn app_message_timeout_defaults_to_30_s_and_caps_at_5_min() {
        assert_eq!(app_message_timeout(0), Duration::from_secs(30));
        assert_eq!(app_message_timeout(1500), Duration::from_millis(1500));
        assert_eq!(app_message_timeout(u32::MAX), Duration::from_secs(300));
    }

    #[test]
    fn app_message_envelope_uses_protobuf_json_names_and_leaves_out_empty_fields() {
        let envelope = AppMessageEnvelope { correlation_id: "c1", name: "checks.run@1", caller: "", payload: "{\"a\":1}" };
        assert_eq!(
            serde_json::to_string(&envelope).unwrap(),
            r#"{"correlationId":"c1","name":"checks.run@1","payload":"{\"a\":1}"}"#
        );
    }

    #[test]
    fn app_reply_reads_protobuf_json_with_defaults_left_out() {
        let ok: AppReplyEnvelope = serde_json::from_str(r#"{"correlationId":"c1","ok":true,"payload":"{}"}"#).unwrap();
        assert_eq!(ok, AppReplyEnvelope { correlation_id: "c1".into(), ok: true, payload: "{}".into(), ..Default::default() });
        let failed: AppReplyEnvelope = serde_json::from_str(r#"{"correlation_id":"c2","error":"unknown_command","message":"no"}"#).unwrap();
        assert!(!failed.ok);
        assert_eq!(failed.correlation_id, "c2");
        assert_eq!(failed.error, "unknown_command");
    }

    #[test]
    fn filter_cookies_strips_sensitive_entries_from_json_and_header() {
        let json = r#"{"rwv-relay-ticket":"secret","rbwv-owner-123":"tok","rwv-voice-123":"v","theme":"dark"}"#;
        let filtered_json = filter_cookies_for_client(json);
        assert_eq!(filtered_json, r#"{"theme":"dark"}"#);

        let only_sensitive = r#"{"rwv-relay-ticket":"secret",".AspNetCore.Cookies":"x"}"#;
        assert_eq!(filter_cookies_for_client(only_sensitive), "");

        let header = "rwv-relay-ticket=abc; theme=light; __Host-session=xyz; lang=en";
        assert_eq!(filter_cookies_for_client(header), "theme=light; lang=en");
    }

    #[test]
    fn root_redirect_strips_owner_key() {
        let mut q = HashMap::new();
        q.insert("role".into(), "owner".into());
        q.insert("key".into(), "super-secret".into());
        q.insert("control".into(), "1".into());
        let target = root_redirect("abc", &q);
        assert!(target.starts_with("/abc?"));
        assert!(!target.contains("super-secret"));
        assert!(!target.contains("key="));
        assert!(target.contains("role=owner"));
        assert!(target.contains("control=1"));
    }

    #[test]
    fn constant_time_eq_checks_exact_bytes() {
        assert!(constant_time_eq(b"secret", b"secret"));
        assert!(!constant_time_eq(b"secret", b"Secret"));
        assert!(!constant_time_eq(b"secret", b"secret1"));
    }

    #[test]
    fn secret_matches_rejects_empty_and_requires_exact_secret() {
        assert!(secret_matches("secret", "secret"));
        assert!(!secret_matches("secret", "Secret"));
        assert!(!secret_matches("secret", "secret1"));
        assert!(!secret_matches("", ""));
    }

    #[test]
    fn voice_room_owner_root_page_without_cookie_does_not_take_grant_or_block_mirror() {
        let host_key = "A".repeat(64);
        let room = VoiceRoom::create(&host_key).unwrap();

        // Owner's /app/{id}?role=owner skips grant_controller() and redirects to /{id} with no rwv-voice cookie.
        assert_eq!(room.take_controller_page(None), None);

        // Host connects via locally injected hostKey; remote technician opens /mirror/{id} and gets controller_key.
        let (host_tx, _host_rx) = mpsc::channel(4);
        assert_eq!(room.join(&host_key, host_tx), Ok(true));

        let mirror_key = room
            .take_controller_for_mirror()
            .expect("mirror must still receive controller voice key after owner loads /{id}");
        let (ctrl_tx, _ctrl_rx) = mpsc::channel(4);
        assert_eq!(room.join(&mirror_key, ctrl_tx), Ok(false));
    }

    #[test]
    fn voice_room_plain_app_page_grants_once_and_blocks_mirror() {
        let room = VoiceRoom::create(&"B".repeat(64)).unwrap();

        let cookie = room.grant_controller().expect("first /app grant");
        assert_eq!(room.grant_controller(), None);
        assert_eq!(room.take_controller_for_mirror(), None);

        // Cookie token itself is not accepted by join; only the redeemed controller_key is.
        let (bad_tx, _bad_rx) = mpsc::channel(4);
        assert_eq!(room.join(&cookie, bad_tx), Err("unrecognized_key"));

        let controller_key = room
            .take_controller_page(Some(&cookie))
            .expect("redeem /app cookie once");
        assert_eq!(room.take_controller_page(Some(&cookie)), None);

        let (ctrl_tx, _ctrl_rx) = mpsc::channel(4);
        assert_eq!(room.join(&controller_key, ctrl_tx.clone()), Ok(false));

        // Non-mirror /app controller grant connects once even after leave.
        room.leave(false, &ctrl_tx);
        let (ctrl_tx2, _ctrl_rx2) = mpsc::channel(4);
        assert_eq!(
            room.join(&controller_key, ctrl_tx2),
            Err("controller_already_connected")
        );
    }

    #[test]
    fn voice_room_mirror_blocks_second_viewer_while_connected_and_recovers_after_refresh() {
        let room = VoiceRoom::create(&"C".repeat(64)).unwrap();

        // A preview fetch that never connects does not consume the mirror grant.
        let preview_key = room.take_controller_for_mirror().unwrap();
        let active_key = room.take_controller_for_mirror().unwrap();
        assert_eq!(preview_key, active_key);

        let (tx1, _rx1) = mpsc::channel(4);
        assert_eq!(room.join(&active_key, tx1.clone()), Ok(false));

        // While connected, a second mirror viewer gets no key and cannot hijack the slot.
        assert_eq!(room.take_controller_for_mirror(), None);
        let (tx2, _rx2) = mpsc::channel(4);
        assert_eq!(
            room.join(&active_key, tx2),
            Err("controller_already_connected")
        );

        // After the remote user's page disconnects (refresh), the new page gets voice again.
        room.leave(false, &tx1);
        let refreshed_key = room
            .take_controller_for_mirror()
            .expect("mirror voice recovers after refresh");
        let (tx3, _rx3) = mpsc::channel(4);
        assert_eq!(room.join(&refreshed_key, tx3), Ok(false));
    }

    #[test]
    fn voice_room_host_blocks_duplicate_host_until_leave() {
        let host_key = "D".repeat(64);
        let room = VoiceRoom::create(&host_key).unwrap();

        let (tx1, _rx1) = mpsc::channel(4);
        assert_eq!(room.join(&host_key, tx1.clone()), Ok(true));

        let (tx2, _rx2) = mpsc::channel(4);
        assert_eq!(room.join(&host_key, tx2), Err("host_already_connected"));

        room.leave(true, &tx1);
        let (tx3, _rx3) = mpsc::channel(4);
        assert_eq!(room.join(&host_key, tx3), Ok(true));
    }

    #[test]
    fn is_benign_stream_disconnect_recognizes_peer_eof_and_cancelled_but_keeps_protocol_errors() {
        let tls_eof = Status::from_error(Box::new(std::io::Error::new(
            std::io::ErrorKind::UnexpectedEof,
            "peer closed connection without sending TLS close_notify",
        )));
        assert!(is_benign_stream_disconnect(&tls_eof));
        assert!(is_benign_stream_disconnect(&Status::cancelled("client closed")));

        let genuine_error = Status::internal("corrupt frame payload");
        assert!(!is_benign_stream_disconnect(&genuine_error));
    }

    #[test]
    fn cache_settings_path_resolution_respects_precedence_and_opt_out() {
        assert_eq!(
            resolve_cache_settings_path_from(Some("/custom/cache.json"), Some("/data"), Some("/vol"), true),
            Some(std::path::PathBuf::from("/custom/cache.json"))
        );
        assert_eq!(
            resolve_cache_settings_path_from(Some("none"), Some("/data"), Some("/vol"), true),
            None
        );
        assert_eq!(
            resolve_cache_settings_path_from(Some("off"), Some("/data"), Some("/vol"), true),
            None
        );
        assert_eq!(
            resolve_cache_settings_path_from(None, Some("/var/lib/rwv"), Some("/vol"), true),
            Some(std::path::PathBuf::from("/var/lib/rwv").join("cache-settings.json"))
        );
        assert_eq!(
            resolve_cache_settings_path_from(None, None, Some("/vol"), true),
            Some(std::path::PathBuf::from("/vol").join("cache-settings.json"))
        );
        assert_eq!(
            resolve_cache_settings_path_from(None, None, None, true),
            Some(std::path::PathBuf::from("/data/cache-settings.json"))
        );
        assert_eq!(
            resolve_cache_settings_path_from(None, None, None, false),
            None
        );
    }

    #[test]
    fn cache_settings_save_and_load_roundtrip_and_fallback() {
        let dir = env::temp_dir().join(format!("rwv-cache-test-{}", Uuid::new_v4()));
        let path = dir.join("nested").join("cache-settings.json");

        // Missing file falls back to defaults.
        assert_eq!(load_persisted_cache_settings(&path, false, true), (false, true));

        // Save creates parent directories and persists both flags.
        save_persisted_cache_settings(&path, true, false).unwrap();
        assert_eq!(load_persisted_cache_settings(&path, false, true), (true, false));

        // Overwrite updates persisted values cleanly.
        save_persisted_cache_settings(&path, false, true).unwrap();
        assert_eq!(load_persisted_cache_settings(&path, true, false), (false, true));

        // Corrupt JSON falls back to defaults instead of failing.
        std::fs::write(&path, b"{not valid json").unwrap();
        assert_eq!(load_persisted_cache_settings(&path, true, false), (true, false));

        let _ = std::fs::remove_dir_all(&dir);
    }

    fn test_session(
        id: &str,
        voice_host_key: &str,
    ) -> (Arc<Session>, mpsc::Receiver<Result<WebMessageResponse, Status>>) {
        let (create_tx, create_rx) = mpsc::channel(32);
        let (browser_messages, _) = tokio::sync::broadcast::channel(64);
        let session = Arc::new(Session {
            id: id.to_owned(),
            html_host_path: RwLock::new(String::new()),
            markup: String::new(),
            process_name: "test-app".into(),
            host_name: "test-host".into(),
            pid: 42,
            group: "test-group".into(),
            app_key: String::new(),
            owner_token: RwLock::new(String::new()),
            owner_key: String::new(),
            voice: VoiceRoom::create(voice_host_key),
            owner_holds_app: std::sync::atomic::AtomicBool::new(false),
            owner_page_served: std::sync::atomic::AtomicBool::new(false),
            page_served: std::sync::atomic::AtomicBool::new(false),
            enable_mirrors: false,
            participant_events: false,
            local_page_events: false,
            create_tx,
            browser_messages,
            message_history: Mutex::new(Vec::new()),
            latest_scroll: Mutex::new(None),
            clients: Mutex::new(HashMap::new()),
            next_join_order: std::sync::atomic::AtomicU64::new(1),
            owner_client_id: RwLock::new(String::new()),
            primary_client_id: RwLock::new(String::new()),
            owner_control_initialized: std::sync::atomic::AtomicBool::new(false),
            restart_requested: std::sync::atomic::AtomicBool::new(false),
            restart_requested_notify: tokio::sync::Notify::new(),
            refresh_armed: std::sync::atomic::AtomicBool::new(false),
            captured_cookies: RwLock::new("{}".to_owned()),
            controller_user_id: RwLock::new(None),
            closed_tx: tokio::sync::watch::channel(false).0,
            lent_by: RwLock::new(String::new()),
            control_change: Mutex::new(()),
            sequence: Mutex::new((1, BTreeMap::new())),
            in_use: std::sync::atomic::AtomicBool::new(false),
            file_tx: RwLock::new(None),
            pending: Mutex::new(HashMap::new()),
            file_cache: Mutex::new(HashMap::new()),
            started: Instant::now(),
            total_files_read: std::sync::atomic::AtomicI32::new(0),
            total_bytes_read: std::sync::atomic::AtomicI64::new(0),
            ping_active: std::sync::atomic::AtomicBool::new(false),
            app_replies: Mutex::new(HashMap::new()),
        });
        (session, create_rx)
    }

    /// Lets every spawned task run until it waits for something.
    async fn let_tasks_run() {
        for _ in 0..50 {
            tokio::task::yield_now().await;
        }
    }

    #[tokio::test]
    async fn start_app_concurrent_non_owner_claims_only_once() {
        let state = test_state();
        let id = Uuid::new_v4().to_string();
        let (session, mut create_rx) = test_session(&id, &"E".repeat(64));
        state.sessions.write().await.insert(id.clone(), session.clone());

        let mut h1 = HeaderMap::new();
        h1.insert(header::COOKIE, HeaderValue::from_static("caller=one"));
        let mut h2 = HeaderMap::new();
        h2.insert(header::COOKIE, HeaderValue::from_static("caller=two"));

        // Holding the cookies keeps a caller that got past the in-use check from finishing, so both are in at once.
        let held = session.captured_cookies.read().await;
        let one = tokio::spawn(start_app(State(state.clone()), AxumPath(id.clone()), Query(HashMap::new()), h1));
        let two = tokio::spawn(start_app(State(state.clone()), AxumPath(id.clone()), Query(HashMap::new()), h2));
        let_tasks_run().await;
        drop(held);
        let (r1, r2) = (one.await.unwrap(), two.await.unwrap());

        let mut statuses = [r1.status(), r2.status()];
        statuses.sort_by_key(|s| s.as_u16());
        assert_eq!(statuses, [StatusCode::SEE_OTHER, StatusCode::CONFLICT]);

        let (winner, loser) = if r1.status() == StatusCode::SEE_OTHER {
            (r1, r2)
        } else {
            (r2, r1)
        };
        assert!(winner.headers().get(header::SET_COOKIE).is_some());
        assert!(loser.headers().get(header::SET_COOKIE).is_none());

        let first = create_rx.try_recv().unwrap().unwrap();
        assert_eq!(first.response, "browserAttached:");
        assert!(create_rx.try_recv().is_err(), "browserAttached must only be sent once");
    }

    #[tokio::test]
    async fn webview_shutdown_does_not_remove_restarted_session() {
        let state = test_state();
        let id = Uuid::new_v4().to_string();
        let (old_session, _old_rx) = test_session(&id, "");
        let (new_session, mut new_rx) = test_session(&id, "");
        state.sessions.write().await.insert(id.clone(), new_session.clone());

        // Shutting down the superseded Arc must leave the new session untouched.
        shutdown_session_if_current(&state, &id, &old_session, "app-shutdown").await;
        let current = state.sessions.read().await.get(&id).cloned().expect("new session kept");
        assert!(Arc::ptr_eq(&current, &new_session));
        assert!(!*new_session.closed_tx.borrow());
        assert!(new_rx.try_recv().is_err());

        // Calling WebViewService::shutdown on the current session removes and closes it.
        let service = WebViewService { state: state.clone() };
        service
            .shutdown(Request::new(IdMessageRequest { id: id.clone() }))
            .await
            .unwrap();
        assert!(state.sessions.read().await.get(&id).is_none());
        assert!(*new_session.closed_tx.borrow());
        assert_eq!(new_rx.try_recv().unwrap().unwrap().response, "shutdown:");
        assert_eq!(
            state.shutdown_reasons.lock().await.get(&id).map(|(_, r)| r.as_str()),
            Some("app-shutdown")
        );
    }

    #[test]
    fn pending_update_and_uninstall_ack_remove_checks_request_id() {
        let mut updates = AgentUpdateState::default();
        let (tx, _rx) = oneshot::channel();
        updates.pending.insert(
            "PC-1",
            PendingUpdateAck {
                request_id: "req-new".into(),
                ignore_request_id: None,
                sender: tx,
            },
        );
        updates.remove_pending_if("PC-1", "req-old");
        assert!(updates.pending.contains_key("PC-1"));
        updates.remove_pending_if("PC-1", "req-new");
        assert!(!updates.pending.contains_key("PC-1"));

        let mut uninstalls = AgentUninstallState::default();
        let (tx, _rx) = oneshot::channel();
        uninstalls.pending.insert(
            "PC-1",
            PendingUninstallAck {
                request_id: "req-new".into(),
                ignore_request_id: None,
                sender: tx,
            },
        );
        uninstalls.remove_pending_if("PC-1", "req-old");
        assert!(uninstalls.pending.contains_key("PC-1"));
        uninstalls.remove_pending_if("PC-1", "req-new");
        assert!(!uninstalls.pending.contains_key("PC-1"));
    }

    #[tokio::test]
    async fn start_session_concurrent_calls_only_accept_one() {
        let state = test_state();
        let mut commands = add_agent(&state, "PC-1").await;
        let service = admin(&state);

        let make_req = || {
            admin_request(agent::StartSessionRequest {
                machine_id: "PC-1".into(),
                ..Default::default()
            })
        };
        // Both calls queue for the launches, so a check and an insert under separate locks would interleave.
        let held = state.launches.lock().await;
        let (r1, r2, ()) = tokio::join!(
            service.start_session(make_req()),
            service.start_session(make_req()),
            async move {
                let_tasks_run().await;
                drop(held);
            },
        );
        let r1 = r1.unwrap().into_inner();
        let r2 = r2.unwrap().into_inner();
        let accepted_count = [r1.accepted, r2.accepted].into_iter().filter(|&b| b).count();
        assert_eq!(accepted_count, 1);
        assert!(commands.try_recv().is_ok());
        assert!(commands.try_recv().is_err(), "only one launch command should be sent");
    }

    #[tokio::test]
    async fn app_message_cancelled_calls_do_not_leak_pending_slots() {
        let state = test_state();
        let id = Uuid::new_v4().to_string();
        let (session, mut create_rx) = test_session(&id, "");
        state.sessions.write().await.insert(id.clone(), session.clone());

        // Populate APP_MESSAGE_MAX_PENDING closed senders (simulating cancelled callers whose drop couldn't acquire the lock).
        {
            let mut waiting = session.app_replies.lock().await;
            for i in 0..APP_MESSAGE_MAX_PENDING {
                let (tx, rx) = oneshot::channel();
                drop(rx);
                waiting.insert(format!("stale-{i}"), tx);
            }
        }

        // Also exercise a live cancelled call via timeout.
        let service = AppMessageService { state: state.clone() };
        let cancelled = tokio::time::timeout(
            Duration::from_millis(20),
            service.send(Request::new(AppMessageRequest {
                id: id.clone(),
                name: "ping".into(),
                payload: "{}".into(),
                timeout_ms: 5000,
            })),
        )
        .await;
        assert!(cancelled.is_err());
        let _ = create_rx.try_recv();

        // A subsequent call must prune stale entries and succeed once the app replies.
        let send_task = tokio::spawn({
            let state = state.clone();
            let id = id.clone();
            async move {
                let service = AppMessageService { state };
                service
                    .send(Request::new(AppMessageRequest {
                        id,
                        name: "ping".into(),
                        payload: "{}".into(),
                        timeout_ms: 5000,
                    }))
                    .await
                    .unwrap()
                    .into_inner()
            }
        });

        let msg = tokio::time::timeout(Duration::from_secs(2), create_rx.recv())
            .await
            .unwrap()
            .unwrap()
            .unwrap();
        let json = msg.response.strip_prefix(APP_MESSAGE_PREFIX).unwrap();
        let envelope: serde_json::Value = serde_json::from_str(json).unwrap();
        let corr = envelope["correlationId"].as_str().unwrap();
        let reply_json = format!(r#"{{"correlationId":"{corr}","ok":true,"payload":"pong"}}"#);
        deliver_app_reply(&session, &reply_json).await;

        let reply = send_task.await.unwrap();
        assert!(reply.ok);
        assert_eq!(reply.payload, "pong");
        assert!(session.app_replies.lock().await.is_empty());
    }

    #[tokio::test]
    async fn set_primary_refuses_disconnected_target_with_zero_streams() {
        let state = test_state();
        let id = Uuid::new_v4().to_string();
        let (session, _rx) = test_session(&id, "");
        {
            let mut clients = session.clients.lock().await;
            clients.insert(
                "owner".into(),
                BrowserClient {
                    key: "k-owner".into(),
                    owner: true,
                    join_order: 1,
                    user_name: "Owner".into(),
                    active_streams: 0,
                },
            );
            clients.insert(
                "tech".into(),
                BrowserClient {
                    key: "k-tech".into(),
                    owner: false,
                    join_order: 2,
                    user_name: "Tech".into(),
                    active_streams: 1,
                },
            );
        }
        *session.owner_client_id.write().await = "owner".into();
        *session.primary_client_id.write().await = "tech".into();
        state.sessions.write().await.insert(id.clone(), session.clone());

        let service = BrowserService { state: state.clone() };
        service
            .set_primary(Request::new(SetPrimaryRequest {
                id: id.clone(),
                client_id: "tech".into(),
                client_key: "k-tech".into(),
                target: "owner".into(),
            }))
            .await
            .unwrap();

        assert_eq!(
            *session.primary_client_id.read().await,
            "tech",
            "must not transfer primary to a client with 0 active streams"
        );
    }

    async fn open_stream(service: &BrowserService, id: &str, client: &str, is_owner: bool) -> BrowserOutbound {
        service
            .receive_message(Request::new(ReceiveMessageRequest {
                id: id.into(),
                client_id: client.into(),
                client_key: format!("k-{client}"),
                is_owner,
                ..Default::default()
            }))
            .await
            .unwrap()
            .into_inner()
    }

    async fn hand_control(service: &BrowserService, id: &str, from: &str, to: &str) {
        service
            .set_primary(Request::new(SetPrimaryRequest {
                id: id.into(),
                client_id: from.into(),
                client_key: format!("k-{from}"),
                target: to.into(),
            }))
            .await
            .unwrap();
    }

    /// A session where the owner has handed control to a technician; both are connected.
    async fn session_with_tech_in_control() -> (
        AppState,
        BrowserService,
        Arc<Session>,
        mpsc::Receiver<Result<WebMessageResponse, Status>>,
        BrowserOutbound,
        BrowserOutbound,
    ) {
        let state = test_state();
        let id = Uuid::new_v4().to_string();
        let (session, create_rx) = test_session(&id, "");
        state.sessions.write().await.insert(id.clone(), session.clone());
        let service = BrowserService { state: state.clone() };
        let owner = open_stream(&service, &id, "owner", true).await;
        let tech = open_stream(&service, &id, "tech", false).await;
        hand_control(&service, &id, "owner", "tech").await;
        assert_eq!(*session.primary_client_id.read().await, "tech");
        (state, service, session, create_rx, owner, tech)
    }

    #[tokio::test(start_paused = true)]
    async fn a_controller_that_leaves_gives_control_to_the_owner_and_leaves_the_roster() {
        let (state, _service, session, _create_rx, _owner, tech) = session_with_tech_in_control().await;
        *session.lent_by.write().await = "tech".into();
        let mut messages = session.browser_messages.subscribe();

        drop(tech);
        tokio::time::sleep(Duration::from_secs(5)).await;

        assert!(state.sessions.read().await.contains_key(&session.id));
        assert_eq!(*session.primary_client_id.read().await, "owner");
        assert_eq!(*session.lent_by.read().await, "");
        assert_eq!(session.clients.lock().await.keys().collect::<Vec<_>>(), ["owner"]);
        let mut roster = None;
        while let Ok(message) = messages.try_recv() {
            if message.request.starts_with("participants:") {
                roster = Some(message.request);
            }
        }
        let roster = roster.expect("the roster is sent");
        assert!(roster.contains("owner") && !roster.contains("tech"), "{roster}");
    }

    #[tokio::test(start_paused = true)]
    async fn an_owner_who_comes_back_during_the_handoff_wait_keeps_the_session() {
        let (state, service, session, _create_rx, owner, tech) = session_with_tech_in_control().await;
        drop(owner);
        tokio::time::sleep(Duration::from_millis(100)).await;
        drop(tech);
        tokio::time::sleep(Duration::from_millis(500)).await;

        let _owner = open_stream(&service, &session.id, "owner", true).await;
        tokio::time::sleep(Duration::from_secs(5)).await;

        assert!(state.sessions.read().await.contains_key(&session.id));
        assert!(!*session.closed_tx.borrow());
        assert_eq!(*session.primary_client_id.read().await, "owner");
        assert_eq!(session.clients.lock().await.keys().collect::<Vec<_>>(), ["owner"]);
    }

    #[tokio::test(start_paused = true)]
    async fn a_controller_that_comes_back_during_the_handoff_wait_keeps_the_session() {
        let (state, service, session, _create_rx, owner, tech) = session_with_tech_in_control().await;
        drop(owner);
        tokio::time::sleep(Duration::from_millis(100)).await;
        drop(tech);
        tokio::time::sleep(Duration::from_millis(500)).await;

        let _tech = open_stream(&service, &session.id, "tech", false).await;
        tokio::time::sleep(Duration::from_secs(5)).await;

        assert!(state.sessions.read().await.contains_key(&session.id));
        assert_eq!(*session.primary_client_id.read().await, "tech");
    }

    #[tokio::test(start_paused = true)]
    async fn a_session_ends_when_its_controller_leaves_and_nobody_comes_back() {
        let (state, _service, session, mut create_rx, owner, tech) = session_with_tech_in_control().await;
        drop(owner);
        tokio::time::sleep(Duration::from_millis(100)).await;
        drop(tech);
        tokio::time::sleep(Duration::from_secs(5)).await;

        assert!(!state.sessions.read().await.contains_key(&session.id));
        assert!(*session.closed_tx.borrow());
        assert_eq!(create_rx.try_recv().unwrap().unwrap().response, "shutdown:");
    }

    #[tokio::test(start_paused = true)]
    async fn a_shutdown_whose_caller_hangs_up_still_closes_the_session() {
        let state = test_state();
        let id = Uuid::new_v4().to_string();
        // Kept, never read: the app's queue stays full.
        let (session, _create_rx) = test_session(&id, "");
        state.sessions.write().await.insert(id.clone(), session.clone());
        while session.create_tx.try_send(Ok(WebMessageResponse::default())).is_ok() {}

        let service = WebViewService { state: state.clone() };
        let call = service.shutdown(Request::new(IdMessageRequest { id: id.clone() }));
        assert!(tokio::time::timeout(Duration::from_millis(50), call).await.is_err());

        tokio::time::sleep(SHUTDOWN_NOTICE_TIMEOUT).await;
        let_tasks_run().await;
        assert!(!state.sessions.read().await.contains_key(&id));
        assert!(*session.closed_tx.borrow());
    }

    #[tokio::test]
    async fn concurrent_creates_stay_within_the_groups_session_limit() {
        let mut state = test_state();
        state.authorization_enabled = true;
        state.group_cache.lock().await.insert(
            "shop".into(),
            (
                Instant::now() + Duration::from_secs(60),
                RemoteTicketGroupInfo {
                    active: true,
                    max_concurrent_sessions: 1,
                },
            ),
        );
        let create = || {
            let service = WebViewService { state: state.clone() };
            tokio::spawn(async move {
                let mut answers = service
                    .create_web_view(Request::new(CreateWebViewRequest {
                        id: Uuid::new_v4().to_string(),
                        group: "shop".into(),
                        ..Default::default()
                    }))
                    .await
                    .unwrap()
                    .into_inner();
                tokio_stream::StreamExt::next(&mut answers).await.unwrap().unwrap().response
            })
        };
        // Both pass the first count, then wait here.
        let held = state.session_controllers.lock().await;
        let (one, two) = (create(), create());
        let_tasks_run().await;
        drop(held);

        let mut answers = [one.await.unwrap(), two.await.unwrap()];
        answers.sort();
        assert_eq!(answers, ["createFailed:session_limit_reached", "created:"]);
        assert_eq!(state.sessions.read().await.len(), 1);
    }

    #[tokio::test(start_paused = true)]
    async fn input_that_waited_while_control_moved_is_dropped() {
        let (state, _service, session, mut create_rx, _owner, _tech) = session_with_tech_in_control().await;
        let held = session.sequence.lock().await;
        let send = tokio::spawn({
            let service = BrowserService { state: state.clone() };
            let id = session.id.clone();
            async move {
                service
                    .send_message(Request::new(SendSequenceMessageRequest {
                        id,
                        client_id: "tech".into(),
                        client_key: "k-tech".into(),
                        message: "__bwv:stale".into(),
                        sequence: 1,
                        is_primary: true,
                        ..Default::default()
                    }))
                    .await
                    .unwrap()
            }
        });
        let_tasks_run().await;
        *session.primary_client_id.write().await = "owner".into();
        drop(held);
        send.await.unwrap();

        assert!(create_rx.try_recv().is_err(), "the old controller's input must not reach the app");
        assert_eq!(session.sequence.lock().await.0, 1, "the new controller's numbering is untouched");
    }

    #[tokio::test(start_paused = true)]
    async fn a_restart_that_times_out_closes_the_session() {
        let state = test_state();
        let id = Uuid::new_v4().to_string();
        let (session, mut create_rx) = test_session(&id, "");
        *session.file_tx.write().await = Some(mpsc::channel(1).0);
        session
            .page_served
            .store(true, std::sync::atomic::Ordering::Release);
        state.sessions.write().await.insert(id.clone(), session.clone());

        let response = nested_refresh(
            state.clone(),
            id.clone(),
            "page".into(),
            HashMap::new(),
            String::new(),
            HeaderMap::new(),
        )
        .await;

        assert_eq!(response.status(), StatusCode::INTERNAL_SERVER_ERROR);
        assert!(!state.sessions.read().await.contains_key(&id));
        assert!(*session.closed_tx.borrow(), "streams of the ended session must be told");
        let mut sent = Vec::new();
        while let Ok(message) = create_rx.try_recv() {
            sent.push(message.unwrap().response);
        }
        assert_eq!(sent, ["refreshed:", "shutdown:"]);
    }

    #[tokio::test]
    async fn a_refused_browser_stream_is_logged_with_its_reason_and_no_secrets() {
        #[derive(Clone, Default)]
        struct Log(Arc<std::sync::Mutex<Vec<u8>>>);
        impl std::io::Write for Log {
            fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
                self.0.lock().unwrap().extend_from_slice(bytes);
                Ok(bytes.len())
            }
            fn flush(&mut self) -> std::io::Result<()> {
                Ok(())
            }
        }
        let log = Log::default();
        let writer = log.clone();
        // For the whole test process: a subscriber for one thread misses lines another test's thread logged first.
        tracing::subscriber::set_global_default(
            tracing_subscriber::fmt()
                .with_ansi(false)
                .with_writer(move || writer.clone())
                .finish(),
        )
        .unwrap();
        let mut state = test_state();
        state.authorization_enabled = true;
        state.ticket_secret = Some("signing-secret".into());
        let id = Uuid::new_v4().to_string();
        let (session, _create_rx) = test_session(&id, "");
        state.sessions.write().await.insert(id.clone(), session.clone());
        let service = BrowserService { state: state.clone() };
        let tech = Uuid::new_v4().to_string();
        let request = || {
            Request::new(ReceiveMessageRequest {
                id: id.clone(),
                client_id: tech.clone(),
                client_key: "secret-client-key".into(),
                owner_token: "secret-owner-token".into(),
                ..Default::default()
            })
        };

        assert!(service.receive_message(request()).await.is_err());
        let mut with_ticket = request();
        with_ticket
            .metadata_mut()
            .insert("x-relay-ticket", "secret.ticket".parse().unwrap());
        assert!(service.receive_message(with_ticket).await.is_err());

        // The same client id with another key: refused once authorization is out of the way.
        let mut open = state.clone();
        open.authorization_enabled = false;
        let service = BrowserService { state: open };
        let _tech = open_stream(&service, &id, &tech, false).await;
        let _refused = service.receive_message(request()).await.unwrap();

        // Text that is not an id does not reach the log.
        let mut forged = request();
        forged.get_mut().client_id = "x\nforged line".into();
        service.receive_message(forged).await.unwrap();

        let all = String::from_utf8(log.0.lock().unwrap().clone()).unwrap();
        assert!(!all.contains("forged"), "{all}");
        let text = all.lines().filter(|line| line.contains(&id)).collect::<Vec<_>>().join("\n");
        for expected in [
            "browser stream refused",
            "no sign-in ticket",
            "the sign-in ticket is not valid for this session's group",
            "the client id is in use with another key",
            "browser stream opened",
            "(not a GUID)",
            id.as_str(),
            tech.as_str(),
        ] {
            assert!(text.contains(expected), "{expected} is missing from {text}");
        }
        assert!(!text.contains("secret"), "{text}");
    }
}

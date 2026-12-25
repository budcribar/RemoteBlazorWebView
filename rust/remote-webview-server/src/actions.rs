//! What technicians did on each computer, for the shop's activity log in Admin (`AgentAdmin.WatchActions`). The website calls the
//! relay directly, so only the relay sees every start, end, update and uninstall. It keeps the newest `MAX_RECENT` in memory and
//! replays them to a new subscriber; Admin saves by `action_id`, so a replay never adds a second row.

use std::{
    collections::VecDeque,
    sync::Mutex,
    time::SystemTime,
};

use tokio::sync::mpsc;
use uuid::Uuid;

use crate::{
    AgentAdminAccess, AppState, agent, launch_is_final, read_remote_ticket,
    remote_ticket_from_metadata, timestamp_from_system_time,
};

pub const MAX_RECENT: usize = 1000;

pub const SESSION_STARTED: &str = "session_started";
pub const SESSION_START_CANCELLED: &str = "session_start_cancelled";
pub const SESSION_ENDED: &str = "session_ended";
pub const UPDATE_REQUESTED: &str = "update_requested";
pub const UPDATE_CANCELLED: &str = "update_cancelled";
pub const UNINSTALL_REQUESTED: &str = "uninstall_requested";
pub const UNINSTALL_CANCELLED: &str = "uninstall_cancelled";
pub const FIX_STARTED: &str = "fix_started";

const FIX_ACTIVITY_KIND: &str = "fix";

#[derive(Default)]
pub struct ActionLog(Mutex<ActionLogInner>);

#[derive(Default)]
struct ActionLogInner {
    recent: VecDeque<agent::TechnicianAction>,
    watchers: Vec<mpsc::Sender<agent::TechnicianAction>>,
}

impl ActionLog {
    /// The recent actions of every shop first, then each new one. There is room for the whole replay plus as many live actions
    /// again; a subscriber that far behind is dropped and gets the rest from the replay when it reconnects.
    pub fn subscribe(&self) -> mpsc::Receiver<agent::TechnicianAction> {
        let (tx, rx) = mpsc::channel(MAX_RECENT * 2);
        let mut log = self.0.lock().unwrap();
        for action in &log.recent {
            let _ = tx.try_send(action.clone());
        }
        log.watchers.push(tx);
        rx
    }

    pub fn push(&self, action: agent::TechnicianAction) {
        let mut log = self.0.lock().unwrap();
        log.watchers
            .retain(|watcher| watcher.try_send(action.clone()).is_ok());
        log.recent.push_back(action);
        if log.recent.len() > MAX_RECENT {
            log.recent.pop_front();
        }
    }
}

/// Who called: the ticket's user ID and name. Both are empty without sign-in.
#[derive(Clone, Default)]
pub struct Caller {
    pub user_id: String,
    name: Option<String>,
}

impl Caller {
    pub fn new(
        state: &AppState,
        metadata: &tonic::metadata::MetadataMap,
        access: &AgentAdminAccess,
    ) -> Self {
        let user_id = remote_ticket_from_metadata(metadata)
            .and_then(|ticket| {
                state
                    .ticket_secret
                    .as_deref()
                    .and_then(|secret| read_remote_ticket(&ticket, secret))
            })
            .map(|payload| payload.oid)
            .unwrap_or_default();
        Self {
            user_id,
            name: access.user_name.clone(),
        }
    }

    /// The name to show. A signed-in caller keeps their own name and may only add a short label, as in "Pat Lee (AI connector)".
    pub fn requester(&self, requested: &str) -> String {
        let requested = requested.trim();
        let Some(name) = self.name.as_deref() else {
            return if requested.is_empty() {
                "Someone".into()
            } else {
                requested.into()
            };
        };
        if let (Some(open), Some(close)) = (requested.rfind('('), requested.rfind(')'))
            && close > open + 1
            && close == requested.len() - 1
        {
            let label = requested[open + 1..close].trim();
            if !label.is_empty() && label.len() <= 32 && !label.chars().any(char::is_control) {
                return format!("{name} ({label})");
            }
        }
        name.to_owned()
    }
}

/// Records something the caller did. A computer the relay does not know records nothing.
pub async fn record(
    state: &AppState,
    machine_id: &str,
    action: &str,
    user_id: &str,
    requester: &str,
    detail: &str,
    approved_by: &str,
) {
    let Some((machine_id, machine_name, group)) =
        state.agents.read().await.get(machine_id).map(|record| {
            let info = &record.info;
            (
                info.machine_id.clone(),
                info.machine_name.clone(),
                info.group.clone(),
            )
        })
    else {
        return;
    };
    let cut = |text: &str, max: usize| text.trim().chars().take(max).collect::<String>();
    state.actions.push(agent::TechnicianAction {
        action_id: Uuid::new_v4().to_string(),
        at: Some(timestamp_from_system_time(SystemTime::now())),
        machine_id,
        machine_name,
        group,
        action: action.into(),
        detail: cut(detail, 500),
        user_id: cut(user_id, 128),
        requester: cut(requester, 128),
        approved_by: cut(approved_by, 64),
    });
}

/// True for a heartbeat that reports a fix in a running session which the previous one did not.
pub fn starts_fix(previous: &agent::AgentInfo, heartbeat: &agent::Heartbeat) -> bool {
    heartbeat.session_running
        && heartbeat.activity_kind == FIX_ACTIVITY_KIND
        && (previous.activity_kind != FIX_ACTIVITY_KIND
            || previous.activity_summary != heartbeat.activity_summary)
}

/// Records a fix for whoever started the running session. A fix with no signed-in technician's session (run at the PC, say) is not a
/// technician action.
pub async fn record_fix(state: &AppState, machine_id: &str, session_id: &str, summary: &str) {
    let starter = state
        .launches
        .lock()
        .await
        .values()
        .filter(|launch| {
            launch.machine_id.eq_ignore_ascii_case(machine_id)
                && !launch_is_final(launch.progress.stage)
        })
        .max_by_key(|launch| launch.updated)
        .filter(|launch| !launch.started_by.is_empty() && launch.progress.session_id == session_id)
        .map(|launch| (launch.started_by.clone(), launch.requester.clone()));
    if let Some((user_id, requester)) = starter {
        record(state, machine_id, FIX_STARTED, &user_id, &requester, summary, "").await;
    }
}

/// The parts that are not empty, with a note when the computer's agent refused, so the log does not read as if it went ahead.
pub fn install_detail(parts: &[&str], separator: &str, stage: &str) -> String {
    let mut detail = parts
        .iter()
        .map(|part| part.trim())
        .filter(|part| !part.is_empty())
        .collect::<Vec<_>>()
        .join(separator);
    if matches!(stage, "refused" | "failed") {
        detail.push_str(&format!(" ({stage} by the computer)"));
    }
    detail.trim().to_owned()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn action(id: usize) -> agent::TechnicianAction {
        agent::TechnicianAction {
            action_id: id.to_string(),
            ..Default::default()
        }
    }

    fn drain(rx: &mut mpsc::Receiver<agent::TechnicianAction>) -> Vec<String> {
        std::iter::from_fn(|| rx.try_recv().ok())
            .map(|a| a.action_id)
            .collect()
    }

    #[test]
    fn a_new_subscriber_gets_the_newest_actions_then_live_ones() {
        let log = ActionLog::default();
        for id in 0..MAX_RECENT + 5 {
            log.push(action(id));
        }
        let mut first = log.subscribe();
        log.push(action(9999));
        let seen = drain(&mut first);
        assert_eq!(seen.len(), MAX_RECENT + 1);
        assert_eq!((seen[0].as_str(), seen[MAX_RECENT].as_str()), ("5", "9999"));
        // The same IDs again for a subscriber that was away.
        assert_eq!(drain(&mut log.subscribe())[..], seen[1..]);
        drop(first);
        log.push(action(1));
        assert_eq!(log.0.lock().unwrap().watchers.len(), 0);
    }

    #[test]
    fn a_signed_in_caller_can_add_a_label_but_not_another_name() {
        let signed_in = Caller {
            user_id: "u-1".into(),
            name: Some("Pat Lee".into()),
        };
        assert_eq!(signed_in.requester("Somebody Else"), "Pat Lee");
        assert_eq!(signed_in.requester("x (AI connector)"), "Pat Lee (AI connector)");
        assert_eq!(signed_in.requester(""), "Pat Lee");
        assert_eq!(Caller::default().requester(" Sam "), "Sam");
        assert_eq!(Caller::default().requester(""), "Someone");
    }

    #[test]
    fn a_fix_counts_once_while_it_runs_and_only_in_a_session() {
        let beat = |kind: &str, summary: &str, running| agent::Heartbeat {
            activity_kind: kind.into(),
            activity_summary: summary.into(),
            session_running: running,
            ..Default::default()
        };
        let mut info = agent::AgentInfo::default();
        assert!(starts_fix(&info, &beat("fix", "A", true)));
        assert!(!starts_fix(&info, &beat("fix", "A", false)));
        assert!(!starts_fix(&info, &beat("check", "A", true)));
        info.activity_kind = "fix".into();
        info.activity_summary = "A".into();
        assert!(!starts_fix(&info, &beat("fix", "A", true)));
        assert!(starts_fix(&info, &beat("fix", "B", true)));
    }

    #[test]
    fn install_detail_says_what_was_asked_and_whether_it_was_refused() {
        assert_eq!(install_detail(&["stable", ""], " ", "queued"), "stable");
        assert_eq!(
            install_detail(&["app", "", "saved state"], ", ", "refused"),
            "app, saved state (refused by the computer)"
        );
    }
}

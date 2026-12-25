//! The streams behind AgentAdmin.WatchUpdateRpcd and WatchUninstallRpcd.

use std::{future::Future, time::Duration};

use tokio::sync::{broadcast, mpsc};
use tonic::Status;

use crate::AppState;

/// How long an agent has to send its first snapshot. One that stays silent is too old to know the command.
pub const AGENT_ACK_TIMEOUT: Duration = Duration::from_secs(12);

/// A snapshot as it was stored. `latest` is false for a late snapshot of a request that a newer one has replaced.
#[derive(Clone)]
pub struct ProgressEvent<T> {
    pub machine_id: String,
    pub progress: T,
    pub latest: bool,
}

pub trait WatchedProgress: Clone + PartialEq + Send + 'static {
    const TOO_OLD_ERROR: &'static str;

    fn request_id(&self) -> &str;
    fn is_terminal(&self) -> bool;

    /// The stored snapshot of one request, or of the computer's latest when `request_id` is empty.
    fn stored(
        state: &AppState,
        machine_id: &str,
        request_id: &str,
    ) -> impl Future<Output = Option<Self>> + Send;
}

pub struct ProgressWatch<T> {
    pub machine_id: String,
    /// Empty follows the computer's latest request, also when a newer one starts.
    pub request_id: String,
    /// The stored snapshot when the watch was opened, taken under the same lock as the `events` subscription.
    pub initial: Option<T>,
    pub events: broadcast::Receiver<ProgressEvent<T>>,
}

impl<T: WatchedProgress> ProgressWatch<T> {
    fn wants(&self, event: &ProgressEvent<T>) -> bool {
        event.machine_id.eq_ignore_ascii_case(&self.machine_id)
            && if self.request_id.is_empty() {
                event.latest
            } else {
                event
                    .progress
                    .request_id()
                    .eq_ignore_ascii_case(&self.request_id)
            }
    }

    /// Sends the stored snapshot, then live ones, and ends after a terminal one. With nothing stored the agent has
    /// `ack_timeout` to answer.
    pub async fn run(
        mut self,
        state: AppState,
        tx: mpsc::Sender<Result<T, Status>>,
        ack_timeout: Duration,
    ) {
        let mut last_sent: Option<T> = None;
        let mut next = self.initial.take();
        let ack_deadline = tokio::time::Instant::now() + ack_timeout;
        loop {
            if let Some(progress) = next.take()
                && last_sent.as_ref() != Some(&progress)
            {
                // The answer to a status poll with no request behind it says nothing about a request being over.
                let done = progress.is_terminal() && !progress.request_id().is_empty();
                last_sent = Some(progress.clone());
                if tx.send(Ok(progress)).await.is_err() || done {
                    return;
                }
            }
            tokio::select! {
                _ = tx.closed() => return,
                _ = tokio::time::sleep_until(ack_deadline), if last_sent.is_none() => {
                    let _ = tx.send(Err(Status::failed_precondition(T::TOO_OLD_ERROR))).await;
                    return;
                }
                event = self.events.recv() => match event {
                    Ok(event) => next = self.wants(&event).then_some(event.progress),
                    // Snapshots were missed, maybe the terminal one: go on from what is stored.
                    Err(broadcast::error::RecvError::Lagged(_)) => {
                        next = T::stored(&state, &self.machine_id, &self.request_id).await;
                    }
                    Err(broadcast::error::RecvError::Closed) => return,
                }
            }
        }
    }
}

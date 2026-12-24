using Google.Protobuf.WellKnownTypes;
using PeakSWC.RemoteWebView.Agent;
using System;
using System.Collections.Generic;
using System.Threading.Channels;

namespace PeakSWC.RemoteWebView.Agents
{
    /// <summary>A WatchActions subscriber. Dispose to stop receiving actions.</summary>
    public sealed class ActionsSubscription : IDisposable
    {
        private readonly Action onDispose;

        internal ActionsSubscription(ChannelReader<TechnicianAction> reader, Action onDispose)
        {
            Reader = reader;
            this.onDispose = onDispose;
        }

        public ChannelReader<TechnicianAction> Reader { get; }
        public void Dispose() => onDispose();
    }

    /// <summary>
    /// What technicians did on each computer, for the shop's activity log in Admin. The website calls the relay directly, so only the
    /// relay sees every start, end, update and uninstall. It keeps the newest <see cref="MaxRecentActions"/> in memory and replays them to
    /// a new subscriber, so Admin misses nothing while it restarts; Admin saves by action_id, so a replay never adds a second row.
    /// </summary>
    public sealed partial class AgentRegistry
    {
        public const int MaxRecentActions = 1000;

        public const string ActionSessionStarted = "session_started";
        public const string ActionSessionStartCancelled = "session_start_cancelled";
        public const string ActionSessionEnded = "session_ended";
        public const string ActionUpdateRequested = "update_requested";
        public const string ActionUpdateCancelled = "update_cancelled";
        public const string ActionUninstallRequested = "uninstall_requested";
        public const string ActionUninstallCancelled = "uninstall_cancelled";
        public const string ActionFixStarted = "fix_started";

        private const string FixActivityKind = "fix";

        private readonly Queue<TechnicianAction> recentActions = new();
        private readonly List<Channel<TechnicianAction>> actionWatchers = [];

        /// <summary>Starts a WatchActions stream: the recent actions of every shop first, then each new one.</summary>
        public ActionsSubscription SubscribeActions()
        {
            lock (gate)
            {
                // Room for the whole replay plus as many live actions again; a subscriber that far behind loses the newest ones here
                // and gets them from the replay when it reconnects.
                var channel = Channel.CreateBounded<TechnicianAction>(new BoundedChannelOptions(MaxRecentActions * 2)
                {
                    FullMode = BoundedChannelFullMode.DropWrite,
                    SingleReader = true,
                });
                foreach (var action in recentActions)
                    channel.Writer.TryWrite(action);
                actionWatchers.Add(channel);
                return new ActionsSubscription(channel.Reader, () =>
                {
                    lock (gate)
                        actionWatchers.Remove(channel);
                    channel.Writer.TryComplete();
                });
            }
        }

        /// <summary>
        /// Records that <paramref name="requester"/> did something on a computer. <paramref name="userId"/> is null without sign-in.
        /// A computer the relay does not know records nothing.
        /// </summary>
        public void RecordAction(string machineId, string action, string? userId, string? requester, string? detail = null, string? approvedBy = null)
        {
            lock (gate)
            {
                if (!string.IsNullOrWhiteSpace(machineId) && agents.TryGetValue(machineId, out var entry))
                    RecordActionNoLock(entry, action, userId, requester, detail, approvedBy);
            }
        }

        /// <summary>The computer a launch was for, or null when the relay has no such launch.</summary>
        public string? LaunchMachine(string requestId)
        {
            lock (gate)
                return !string.IsNullOrEmpty(requestId) && launches.TryGetValue(requestId, out var launch) ? launch.MachineId : null;
        }

        /// <summary>
        /// A heartbeat that reports a fix the previous one did not. It is recorded for whoever started the running session; a fix with no
        /// signed-in technician's session (run at the PC, say) is not a technician action. Agents report every few seconds, so a fix that
        /// starts and finishes between two reports is not seen.
        /// </summary>
        private void RecordFixNoLock(AgentEntry entry, Heartbeat heartbeat)
        {
            if (heartbeat.ActivityKind != FixActivityKind
                || (entry.Info.ActivityKind == FixActivityKind && entry.Info.ActivitySummary == heartbeat.ActivitySummary)
                || !heartbeat.SessionRunning)
                return;
            var launch = NewestLiveLaunch(entry.MachineId);
            if (launch == null || string.IsNullOrEmpty(launch.StartedBy) || launch.SessionId != heartbeat.SessionId)
                return;
            RecordActionNoLock(entry, ActionFixStarted, launch.StartedBy, launch.Requester, heartbeat.ActivitySummary, null);
        }

        private void RecordActionNoLock(AgentEntry entry, string action, string? userId, string? requester, string? detail, string? approvedBy)
        {
            var recorded = new TechnicianAction
            {
                ActionId = Guid.NewGuid().ToString(),
                At = Timestamp.FromDateTimeOffset(time.GetUtcNow()),
                MachineId = entry.MachineId,
                MachineName = entry.Info.MachineName,
                Group = entry.Group,
                Action = action,
                Detail = Cut(detail ?? string.Empty, MaxText),
                UserId = Cut(userId ?? string.Empty, 128),
                Requester = Cut(requester ?? string.Empty, 128),
                ApprovedBy = Cut(approvedBy ?? string.Empty, 64),
            };
            recentActions.Enqueue(recorded);
            while (recentActions.Count > MaxRecentActions)
                recentActions.Dequeue();
            foreach (var channel in actionWatchers)
                channel.Writer.TryWrite(recorded);
        }
    }
}

using PeakSWC.RemoteWebView.Agent;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace PeakSWC.RemoteWebView.Agents
{
    /// <summary>The outcome of <see cref="AgentRegistry.UninstallRpcdAsync"/>.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ExperimentalApi.AgentRegistry, UrlFormat = ExperimentalApi.UrlFormat)]
    public sealed record UninstallRpcdOutcome(
        UninstallRpcdProgress? Progress,
        string MachineName = "",
        bool Denied = false,
        bool Offline = false,
        bool NotFound = false,
        bool TooOld = false,
        string? Error = null);

    /// <summary>What <see cref="AgentRegistry.OpenUninstallWatch"/> decided.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ExperimentalApi.AgentRegistry, UrlFormat = ExperimentalApi.UrlFormat)]
    public sealed record UninstallWatch(
        UninstallSubscription? Subscription,
        bool Denied = false,
        bool Offline = false,
        bool NotFound = false,
        string? Error = null);

    /// <summary>Replays the latest RPCD uninstall snapshot, then live ones. Ends after a terminal stage.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental(ExperimentalApi.AgentRegistry, UrlFormat = ExperimentalApi.UrlFormat)]
    public sealed class UninstallSubscription : IDisposable
    {
        private readonly Action onDispose;
        internal UninstallSubscription(ChannelReader<UninstallRpcdProgress> reader, bool replayed, Action onDispose)
        {
            Reader = reader;
            Replayed = replayed;
            this.onDispose = onDispose;
        }

        public ChannelReader<UninstallRpcdProgress> Reader { get; }
        /// <summary>True when <see cref="Reader"/> already holds a snapshot. An empty watch is waiting for the agent to answer.</summary>
        public bool Replayed { get; }
        public void Dispose() => onDispose();
    }

    public sealed partial class AgentRegistry
    {
        /// <summary>The same words the fleet agent uses when it has no uninstall handler. An older agent never answers at all.</summary>
        public const string TooOldForUninstallError = "This agent cannot uninstall RPCD remotely.";
        public const string UninstallInProgressError = "An RPCD uninstall is already in progress.";

        private readonly Dictionary<string, UninstallEntry> uninstalls = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Terminal stages from the agent, plus <see cref="UninstallRpcdProgress.Terminal"/> when the agent set it.</summary>
        public static bool IsUninstallTerminal(UninstallRpcdProgress? progress) =>
            progress != null && (progress.Terminal || progress.Stage is "refused" or "succeeded" or "failed" or "cancelled");

        /// <summary>
        /// Forwards an <see cref="UninstallRpcdCommand"/> to the agent and waits up to <see cref="UpdateAckTimeout"/> for its first snapshot.
        /// An agent built before remote uninstall never answers; this returns <see cref="UninstallRpcdOutcome.TooOld"/> instead of hanging.
        /// </summary>
        public async Task<UninstallRpcdOutcome> UninstallRpcdAsync(
            string machineId,
            bool removeApp,
            bool removeAgent,
            bool removeSavedState,
            bool approved,
            string? approvedBy,
            bool adminKeyConfigured,
            bool adminKeyValid,
            string? groupScope,
            CancellationToken cancellationToken)
        {
            PendingUninstallAck? ack;
            string machineKey;
            lock (gate)
            {
                var begun = BeginUninstallNoLock(machineId, removeApp, removeAgent, removeSavedState, approved, approvedBy, adminKeyConfigured, adminKeyValid, groupScope);
                if (begun.Ack == null)
                    return begun.Outcome!;
                ack = begun.Ack;
                machineKey = begun.MachineId;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(UpdateAckTimeout);
            try
            {
                var progress = await ack.Done.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                return new UninstallRpcdOutcome(progress, ack.MachineName);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                AbandonUninstallAck(machineKey, ack);
                return new UninstallRpcdOutcome(null, ack.MachineName, TooOld: true, Error: TooOldForUninstallError);
            }
            catch (OperationCanceledException)
            {
                AbandonUninstallAck(machineKey, ack);
                throw;
            }
        }

        /// <summary>
        /// Tells the agent to stop an uninstall that is still waiting for the PC to be free. Returns false with a plain
        /// reason when the computer is unknown to this caller or offline.
        /// </summary>
        public bool CancelUninstallRpcd(string machineId, string? requestId, string? groupScope, out string error)
        {
            lock (gate)
            {
                if (!TryVisibleAgentNoLock(machineId, groupScope, out var entry, out error))
                    return false;
                if (!entry.Online || entry.ConnectionId == 0)
                {
                    error = OfflineError;
                    return false;
                }
                entry.Commands.Writer.TryWrite(new HubCommand
                {
                    CancelUninstallRpcd = new CancelUninstallRpcdCommand { RequestId = requestId?.Trim() ?? string.Empty },
                });
                return true;
            }
        }

        /// <summary>
        /// Opens a watch of one uninstall, or of the latest when <paramref name="requestId"/> is empty.
        /// Replays the stored snapshot first and asks the agent for the copy it has now (empty request id means latest).
        /// </summary>
        public UninstallWatch OpenUninstallWatch(string machineId, string? requestId, bool adminKeyConfigured, bool adminKeyValid, string? groupScope)
        {
            lock (gate)
            {
                var decision = ConsentPolicy.Decide(false, ConsentMode.ConsentAlwaysAsk, adminKeyConfigured, adminKeyValid);
                if (!decision.Allowed)
                    return new UninstallWatch(null, Denied: true, Error: decision.Error ?? ConsentPolicy.AdminKeyRequired);

                if (!TryVisibleAgentNoLock(machineId, groupScope, out var entry, out var missing))
                    return new UninstallWatch(null, NotFound: true, Error: missing);

                if (!TryWatchedUninstallNoLock(entry, requestId, out var uninstall, out var rejected))
                    return rejected;

                bool specific = !string.IsNullOrEmpty(requestId);
                bool replayed = uninstall != null && !string.IsNullOrEmpty(uninstall.Latest.Stage);
                bool online = entry.Online && entry.ConnectionId != 0;
                if (!replayed && !online)
                    return new UninstallWatch(null, Offline: true, Error: OfflineError);

                var channel = Channel.CreateUnbounded<UninstallRpcdProgress>();
                if (replayed)
                    channel.Writer.TryWrite(uninstall!.Latest);
                if (FinishedReplay(channel, uninstall, replayed) is { } finished)
                    return finished;

                AttachUninstallWatchNoLock(entry, ref uninstall, requestId, channel);
                if (online)
                    QueueUninstallStatusNoLock(entry, specific ? requestId! : string.Empty);

                string watchedId = uninstall?.RequestId ?? string.Empty;
                return new UninstallWatch(new UninstallSubscription(channel.Reader, replayed,
                    () => ReleaseUninstallWatch(specific, watchedId, entry, channel)));
            }
        }

        /// <summary>The stored uninstall for this watch. A request id for another machine is rejected.</summary>
        private bool TryWatchedUninstallNoLock(AgentEntry entry, string? requestId, out UninstallEntry? uninstall, out UninstallWatch rejected)
        {
            uninstall = null;
            rejected = null!;
            if (!string.IsNullOrEmpty(requestId))
            {
                if (uninstalls.TryGetValue(requestId, out var found))
                {
                    if (!string.Equals(found.MachineId, entry.MachineId, StringComparison.OrdinalIgnoreCase))
                    {
                        rejected = new UninstallWatch(null, NotFound: true, Error: UnknownAgentError);
                        return false;
                    }
                    uninstall = found;
                }
                return true;
            }

            if (!string.IsNullOrEmpty(entry.LatestUninstallRequestId)
                && uninstalls.TryGetValue(entry.LatestUninstallRequestId, out var latest))
                uninstall = latest;
            return true;
        }

        private static UninstallWatch? FinishedReplay(Channel<UninstallRpcdProgress> channel, UninstallEntry? uninstall, bool replayed)
        {
            if (!replayed || !IsUninstallTerminal(uninstall!.Latest))
                return null;
            channel.Writer.TryComplete();
            return new UninstallWatch(new UninstallSubscription(channel.Reader, replayed: true, () => { }));
        }

        private void AttachUninstallWatchNoLock(AgentEntry entry, ref UninstallEntry? uninstall, string? requestId, Channel<UninstallRpcdProgress> channel)
        {
            if (!string.IsNullOrEmpty(requestId))
            {
                uninstall ??= new UninstallEntry(requestId, entry.MachineId) { Group = entry.Group, Updated = time.GetUtcNow() };
                uninstalls[uninstall.RequestId] = uninstall;
                uninstall.Subscribers.Add(channel);
                return;
            }

            entry.UninstallWatchers.Add(channel);
        }

        private void ReleaseUninstallWatch(bool specific, string watchedId, AgentEntry entry, Channel<UninstallRpcdProgress> channel)
        {
            lock (gate)
            {
                if (specific)
                {
                    if (uninstalls.TryGetValue(watchedId, out var current))
                        current.Subscribers.Remove(channel);
                }
                else
                    entry.UninstallWatchers.Remove(channel);
            }
            channel.Writer.TryComplete();
        }

        /// <summary>Stores an uninstall snapshot from an agent and fans it out. Returns the stored copy, or null when ignored.</summary>
        public UninstallRpcdProgress? OnUninstallProgress(AgentConnection connection, UninstallRpcdProgress progress)
        {
            ArgumentNullException.ThrowIfNull(progress);
            lock (gate)
            {
                if (!TryGetCurrentNoLock(connection, out var entry))
                    return null;

                entry.Online = true;
                entry.LastSeen = time.GetUtcNow();
                var stored = progress.Clone();

                if (string.IsNullOrEmpty(stored.RequestId))
                {
                    DeliverLatestUninstallNoLock(entry, stored);
                    return stored;
                }

                if (!uninstalls.TryGetValue(stored.RequestId, out var uninstall))
                {
                    uninstall = new UninstallEntry(stored.RequestId, entry.MachineId) { Group = entry.Group };
                    uninstalls[stored.RequestId] = uninstall;
                }
                else if (!string.Equals(uninstall.MachineId, entry.MachineId, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                if (IsUninstallTerminal(uninstall.Latest))
                    return null;

                bool newerThanLatest = NewerThanLatestUninstall(entry, stored.RequestId);

                uninstall.Latest = stored;
                uninstall.Updated = time.GetUtcNow();
                if (newerThanLatest)
                    entry.LatestUninstallRequestId = stored.RequestId;

                foreach (var subscriber in uninstall.Subscribers)
                    subscriber.Writer.TryWrite(stored);
                if (newerThanLatest)
                    DeliverLatestUninstallNoLock(entry, stored);

                if (IsUninstallTerminal(stored))
                {
                    foreach (var subscriber in uninstall.Subscribers)
                        subscriber.Writer.TryComplete();
                    uninstall.Subscribers.Clear();
                    if (newerThanLatest)
                        CompleteLatestUninstallWatchersNoLock(entry);
                }

                var ack = entry.PendingUninstallAck;
                if (ack != null
                    && !string.Equals(stored.Stage, "idle", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(stored.RequestId, ack.IgnoreRequestId, StringComparison.OrdinalIgnoreCase))
                {
                    entry.PendingUninstallAck = null;
                    ack.Done.TrySetResult(stored);
                }

                return stored;
            }
        }

        public UninstallRpcdProgress? GetLatestUninstall(string machineId)
        {
            lock (gate)
            {
                if (string.IsNullOrWhiteSpace(machineId)
                    || !agents.TryGetValue(machineId, out var entry)
                    || string.IsNullOrEmpty(entry.LatestUninstallRequestId)
                    || !uninstalls.TryGetValue(entry.LatestUninstallRequestId, out var uninstall))
                    return null;
                return uninstall.Latest.Clone();
            }
        }

        private bool NewerThanLatestUninstall(AgentEntry entry, string requestId) =>
            string.IsNullOrEmpty(entry.LatestUninstallRequestId)
            || string.Equals(entry.LatestUninstallRequestId, requestId, StringComparison.OrdinalIgnoreCase)
            || !uninstalls.TryGetValue(entry.LatestUninstallRequestId, out var currentLatest)
            || IsUninstallTerminal(currentLatest.Latest);

        private void CompleteUninstallOnDisconnectNoLock(AgentEntry entry)
        {
            if (string.IsNullOrEmpty(entry.LatestUninstallRequestId)
                || !uninstalls.TryGetValue(entry.LatestUninstallRequestId, out var uninstall))
                return;

            var latest = uninstall.Latest;
            if (IsUninstallTerminal(latest)
                || !string.Equals(latest.Stage, "uninstalling", StringComparison.OrdinalIgnoreCase)
                || !latest.RemoveAgent)
                return;

            var completed = latest.Clone();
            completed.Stage = "succeeded";
            completed.Terminal = true;
            completed.Detail = "Uninstall completed and the agent disconnected.";
            completed.Error = string.Empty;

            uninstall.Latest = completed;
            uninstall.Updated = time.GetUtcNow();

            foreach (var writer in uninstall.Subscribers.Select(subscriber => subscriber.Writer))
            {
                writer.TryWrite(completed);
                writer.TryComplete();
            }
            uninstall.Subscribers.Clear();

            DeliverLatestUninstallNoLock(entry, completed);
            CompleteLatestUninstallWatchersNoLock(entry);
        }

        private void SweepUninstallsNoLock(DateTimeOffset now)
        {
            foreach (var uninstall in uninstalls.Values.ToList())
            {
                if (IsUninstallTerminal(uninstall.Latest) && now - uninstall.Updated >= ForgetLaunchAfter)
                    uninstalls.Remove(uninstall.RequestId);
            }
        }

        private BegunUninstall BeginUninstallNoLock(
            string machineId,
            bool removeApp,
            bool removeAgent,
            bool removeSavedState,
            bool approved,
            string? approvedBy,
            bool adminKeyConfigured,
            bool adminKeyValid,
            string? groupScope)
        {
            if (!TryVisibleAgentNoLock(machineId, groupScope, out var entry, out var missing))
            {
                var hidden = ConsentPolicy.DecideUpdate(adminKeyConfigured, adminKeyValid);
                if (!hidden.Allowed)
                    return BegunUninstall.Finished(new UninstallRpcdOutcome(null, Denied: true, Error: hidden.Error ?? ConsentPolicy.AdminKeyRequired));
                return BegunUninstall.Finished(new UninstallRpcdOutcome(null, NotFound: true, Error: missing));
            }

            var decision = ConsentPolicy.DecideUpdate(adminKeyConfigured, adminKeyValid);
            if (!decision.Allowed)
                return BegunUninstall.Finished(new UninstallRpcdOutcome(null, Denied: true, Error: decision.Error ?? ConsentPolicy.AdminKeyRequired));

            if (!entry.Online || entry.ConnectionId == 0)
                return BegunUninstall.Finished(new UninstallRpcdOutcome(null, entry.Info.MachineName, Offline: true, Error: OfflineError));

            if (entry.PendingUninstallAck != null)
            {
                return BegunUninstall.Finished(new UninstallRpcdOutcome(
                    RefusedUninstall(UninstallInProgressError, removeApp, removeAgent, removeSavedState),
                    entry.Info.MachineName));
            }

            var ack = new PendingUninstallAck(entry.Info.MachineName, entry.LatestUninstallRequestId);
            entry.PendingUninstallAck = ack;
            // approved is copied as the caller sent it. Nothing here sets it true.
            entry.Commands.Writer.TryWrite(new HubCommand
            {
                UninstallRpcd = new UninstallRpcdCommand
                {
                    RequestId = Guid.NewGuid().ToString(),
                    RemoveApp = removeApp,
                    RemoveAgent = removeAgent,
                    RemoveSavedState = removeSavedState,
                    Approved = approved,
                    ApprovedBy = approvedBy?.Trim() ?? string.Empty,
                },
            });
            return new BegunUninstall(null, ack, entry.MachineId);
        }

        private void AbandonUninstallAck(string machineId, PendingUninstallAck ack)
        {
            lock (gate)
            {
                if (agents.TryGetValue(machineId, out var entry) && ReferenceEquals(entry.PendingUninstallAck, ack))
                    entry.PendingUninstallAck = null;
            }
        }

        private static void QueueUninstallStatusNoLock(AgentEntry entry, string requestId) =>
            entry.Commands.Writer.TryWrite(new HubCommand { UninstallRpcdStatus = new UninstallRpcdStatusCommand { RequestId = requestId ?? string.Empty } });

        private static void DeliverLatestUninstallNoLock(AgentEntry entry, UninstallRpcdProgress stored)
        {
            foreach (var watcher in entry.UninstallWatchers)
                watcher.Writer.TryWrite(stored);
        }

        private static void CompleteLatestUninstallWatchersNoLock(AgentEntry entry)
        {
            foreach (var watcher in entry.UninstallWatchers)
                watcher.Writer.TryComplete();
            entry.UninstallWatchers.Clear();
        }

        private static UninstallRpcdProgress RefusedUninstall(string error, bool removeApp, bool removeAgent, bool removeSavedState) => new()
        {
            Stage = "refused",
            Terminal = true,
            Error = error,
            Detail = error,
            RemoveApp = removeApp,
            RemoveAgent = removeAgent,
            RemoveSavedState = removeSavedState,
        };

        private readonly struct BegunUninstall(UninstallRpcdOutcome? outcome, PendingUninstallAck? ack, string machineId)
        {
            public UninstallRpcdOutcome? Outcome { get; } = outcome;
            public PendingUninstallAck? Ack { get; } = ack;
            public string MachineId { get; } = machineId;
            public static BegunUninstall Finished(UninstallRpcdOutcome outcome) => new(outcome, null, string.Empty);
        }

        private sealed class PendingUninstallAck(string machineName, string? ignoreRequestId)
        {
            public TaskCompletionSource<UninstallRpcdProgress> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public string MachineName { get; } = machineName;
            public string? IgnoreRequestId { get; } = ignoreRequestId;
        }

        private sealed class UninstallEntry(string requestId, string machineId)
        {
            public string RequestId { get; } = requestId;
            public string MachineId { get; } = machineId;
            public string Group { get; set; } = string.Empty;
            public UninstallRpcdProgress Latest { get; set; } = new();
            public DateTimeOffset Updated { get; set; }
            public List<Channel<UninstallRpcdProgress>> Subscribers { get; } = [];
        }
    }
}

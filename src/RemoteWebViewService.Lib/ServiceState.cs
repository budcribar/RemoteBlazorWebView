using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PeakSWC.RemoteWebView.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace PeakSWC.RemoteWebView
{

    public class ServiceState : IDisposable, IAsyncDisposable
    {
        public TaskCompletionSource<bool> FileManagerReady { get; set; } = new TaskCompletionSource<bool>();
        /// <summary>Synchronizes page claim/refresh state transitions (<see cref="InUse"/>, <see cref="Cookies"/>, <see cref="User"/>, <see cref="OwnerHoldsApp"/>, <see cref="Refresh"/>, <see cref="OwnerPageServed"/>).</summary>
        internal object PageStateLock { get; } = new();

        /// <summary>Requests that took the /app page and have not failed, under <see cref="PageStateLock"/> (Endpoints.Start).</summary>
        internal int AppPageClaims;
        /// <summary>The same, for the owner's own page only.</summary>
        internal int OwnerPageClaims;

        private volatile IRequestCookieCollection? _cookies;
        public IRequestCookieCollection? Cookies { get => _cookies; set => _cookies = value; }
        private ReasonedCancellationTokenSource? CancellationTokenSource { get; set; }
        /// <summary>The session's source, kept after disposal so its reason can still be read.</summary>
        private readonly ReasonedCancellationTokenSource _lifetime;
        public ILogger<RemoteWebViewService> Logger;
        public CancellationToken Token { get; }
        public string HtmlHostPath { get; init; } = string.Empty;
        public string Markup { get; init; } = string.Empty;
        public string Url { get; init; } = string.Empty;
        private volatile bool _inUse;
        public bool InUse { get => _inUse; set => _inUse = value; }
        private volatile bool _refresh;
        public bool Refresh { get => _refresh; set => _refresh = value; }
        // Control transfer: the connection (browser clientId) that currently controls the session (its input reaches the WebView).
        // Empty until the first primary connection claims it. Reassigned by BrowserIPC.SetPrimary.
        private volatile string _primaryClientId = string.Empty;
        public string PrimaryClientId { get => _primaryClientId; set => _primaryClientId = value; }
        /// <summary>Each browser connection's own secret: what proves a request naming a clientId comes from that connection.</summary>
        public ClientKeys ClientKeys { get; } = new();
        // The connection launched by the machine owner (the local control surface). It may always reclaim control; the remote user never may.
        private volatile string _ownerClientId = string.Empty;
        public string OwnerClientId { get => _ownerClientId; set => _ownerClientId = value; }
        /// <summary>Who may be given control. Limited to the requester for sessions started through AgentAdmin; see SessionControllers.</summary>
        public SessionControllers Controllers { get; }
        /// <summary>The app's secret for its own owner page (CreateWebView ownerKey). Empty for older apps. See OwnerAccess.</summary>
        public string OwnerKey { get; init; } = string.Empty;
        /// <summary>Given to the owner's page (as a cookie) once it presents the owner key; its connection sends it back.</summary>
        public string OwnerToken { get; } = OwnerAccess.NewToken();
        /// <summary>The app's own secret for its calls (CreateWebView appKey). Empty for older apps. See AppAccess.</summary>
        public string AppKey { get; init; } = string.Empty;
        // Set once the owner has been given control at the start of the session. In mirror mode the owner's surface
        // connects only after the remote user (so the remote user may have claimed first); the first owner connection is
        // still promoted so the user starts in control, but only once - later owner reconnects do not grab control back.
        public bool OwnerControlInitialized { get; set; }

        private volatile bool _ownerHoldsApp;
        /// <summary>The owner's own surface opened the controlling /app page (?role=owner); remote users join at /mirror.</summary>
        public bool OwnerHoldsApp { get => _ownerHoldsApp; set => _ownerHoldsApp = value; }
        private volatile bool _ownerPageServed;
        /// <summary>
        /// The owner's own surface has been given the app's page once. Its first load of /{id} is never a refresh, even when
        /// another browser loaded the page before it (Endpoints.ServesPage); a later load is.
        /// </summary>
        public bool OwnerPageServed { get => _ownerPageServed; set => _ownerPageServed = value; }
        /// <summary>Set (to 1) by the first accepted restart request, so pressing Restart twice restarts once.</summary>
        public int RestartRequested;
        private readonly TaskCompletionSource _restartRequestedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes once a restart (browser refresh or Restart button) has been requested for this session.</summary>
        internal Task RestartRequestedTask => _restartRequestedSignal.Task;

        /// <summary>Marks the session as restarting and wakes any primary-disconnect handoff wait. Returns true on the first call.</summary>
        internal bool TryRequestRestart()
        {
            if (Interlocked.Exchange(ref RestartRequested, 1) == 1)
                return false;
            _restartRequestedSignal.TrySetResult();
            return true;
        }
        public string Id { get; init; } = string.Empty;
        public ConcurrentBag<string> IsMirroredConnection { get; set; } = [];
        public bool EnableMirrors { get; set; } = false;       
        public string Group { get; init;  } = string.Empty;
        public int Pid { get; init; } = 0;
        public string ProcessName {  get; init; } = string.Empty;
        public string HostName { get; init; } = string.Empty;
        private volatile string _user = string.Empty;
        public string User { get => _user; set => _user = value; }
        public Task? FileReaderTask { get; set; } = null;
        public Task? PingTask { get; set; } = null;
        public TimeSpan MaxClientPing { get; set; } = TimeSpan.Zero;

        public long TotalBytesRead = 0;

        public int TotalFilesRead = 0;
        public TimeSpan TotalFileReadTime { get; set; } = TimeSpan.Zero;
        public TimeSpan MaxFileReadTime { get; set; } = TimeSpan.Zero;
        public Channel<FileEntry> FileCollection { get; set; } = Channel.CreateUnbounded<FileEntry>();
        internal VoiceRoom? Voice { get; init; }
        public IPC IPC { get; }
        /// <summary>App messages sent to this session's app and not answered yet (AppMessageService).</summary>
        public PendingAppMessages AppMessages { get; } = new();
        public BrowserIPCState BrowserIPC { get; init; } = new();

        public DateTime StartTime { get; } = DateTime.UtcNow;

        /// <summary>
        /// Why the session ended (null while it runs). Set by <see cref="EndAsync"/> in the same call that cancels <see cref="Token"/>,
        /// so code that sees the token fire and finds a reason here knows the cancellation is a follow-on (log at Debug); no reason
        /// means the cancellation came from somewhere else and is worth reporting.
        /// </summary>
        public SessionEndReason? EndReason => _lifetime.Reason;

        /// <summary>Ends the session: cancels its token with <paramref name="reason"/> recorded, then disposes it.</summary>
        public async ValueTask EndAsync(SessionEndReason reason)
        {
            await DisposeAsyncCore(reason).ConfigureAwait(false);
            Dispose(disposing: false);
        }

        private int _disposed = 0; // 0 = not disposed, 1 = disposed

        public void Cancel()
        {
            try
            {
                CancellationTokenSource?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        public async ValueTask DisposeAsync()
        {
            await DisposeAsyncCore().ConfigureAwait(false);
            Dispose(disposing: false);
            GC.SuppressFinalize(this);
        }

        protected virtual ValueTask DisposeAsyncCore() => DisposeAsyncCore(null);

        private async ValueTask AwaitDisposalTasks()
        {
            var tasks = new List<Task?> { FileReaderTask, PingTask, IPC?.ClientTask, IPC?.BrowserTask };
            if (IPC != null)
            {
                foreach (var t in IPC.GetProcessMessagesTasks())
                    tasks.Add(t);
            }
            var timeout = TimeSpan.FromSeconds(30);
            foreach (var task in tasks)
            {
                if (task == null)
                    continue;
                try
                {
                    // None, not the shutdown token: that token is already cancelled and would end the 30s wait immediately.
                    if (await Task.WhenAny(task, Task.Delay(timeout, CancellationToken.None)).ConfigureAwait(false) == task)
                        await task.ConfigureAwait(false);
                    else
                        Logger.LogError("Task timed out during async disposal.");
                }
                catch (OperationCanceledException)
                {
                    // Expected during cancellation.
                }
                catch (Exception ex)
                {
                    Logger.LogError(ex, "An error occurred while awaiting a task during async disposal.");
                }
            }
        }

        private static void IgnoreDuringDispose(Exception ex) =>
            System.Diagnostics.Debug.WriteLine($"Ignored while ending the session: {ex.GetType().Name}");

        private async ValueTask DisposeAsyncCore(SessionEndReason? reason)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
                return;

            var cts = CancellationTokenSource;
            CancellationTokenSource = null;
            if (cts != null)
            {
                // Signal cancellation, with the reason recorded first when there is one
                try
                {
                    if (reason is { } why)
                        await cts.CancelAsync(why).ConfigureAwait(false);
                    else
                        await cts.CancelAsync().ConfigureAwait(false);
                }
                catch (Exception ex) { IgnoreDuringDispose(ex); }

                try
                {
                    BrowserIPC.Semaphore.Dispose();
                }
                catch (Exception ex) { IgnoreDuringDispose(ex); }

                try
                {
                    FileCollection.Writer.TryComplete();
                }
                catch (Exception ex) { IgnoreDuringDispose(ex); }

                IPC?.Shutdown();

                await AwaitDisposalTasks().ConfigureAwait(false);

                // Dispose of the CTS after task completion
                try
                {
                    cts.Dispose();
                }
                catch (Exception ex) { IgnoreDuringDispose(ex); }
            }

            // Disposal flag already set using Interlocked at the start
        }

        protected virtual void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
                return;

            if (disposing)
            {
                var cts = CancellationTokenSource;
                CancellationTokenSource = null;
                if (cts != null)
                {
                    try
                    {
                        cts.Cancel();
                    }
                    catch (Exception ex) { IgnoreDuringDispose(ex); }

                    try
                    {
                        BrowserIPC.Semaphore.Dispose();
                    }
                    catch (Exception ex) { IgnoreDuringDispose(ex); }

                    try
                    {
                        FileCollection.Writer.TryComplete();
                    }
                    catch (Exception ex) { IgnoreDuringDispose(ex); }

                    IPC?.Shutdown();

                    var tasks = new List<Task>();
                    if (FileReaderTask is { IsCompleted: false } fileReaderTask) tasks.Add(fileReaderTask);
                    if (PingTask is { IsCompleted: false } pingTask) tasks.Add(pingTask);
                    if (IPC != null)
                    {
                        foreach (var t in IPC.GetProcessMessagesTasks())
                            if (!t.IsCompleted) tasks.Add(t);
                    }
                    if (IPC?.ClientTask is { IsCompleted: false } clientTask) tasks.Add(clientTask);
                    if (IPC?.BrowserTask is { IsCompleted: false } browserTask) tasks.Add(browserTask);

                    if (tasks.Count > 0)
                    {
                        try
                        {
                            Task.WaitAll(tasks.ToArray(), TimeSpan.FromSeconds(5));
                        }
                        catch (Exception ex) { IgnoreDuringDispose(ex); }
                    }

                    try
                    {
                        cts.Dispose();
                    }
                    catch (Exception ex) { IgnoreDuringDispose(ex); }
                }
            }

            // Free unmanaged resources here, if any...
        }

        public ServiceState(ILogger<RemoteWebViewService> logger, bool enableMirrors)
        {
            EnableMirrors = enableMirrors;
            _lifetime = new ReasonedCancellationTokenSource();
            CancellationTokenSource = _lifetime;
            Token = _lifetime.Token;
            Controllers = new SessionControllers();
            IPC = new IPC(Token,logger,EnableMirrors) { Controllers = Controllers };
            Logger = logger;           
        }
    }
   
}

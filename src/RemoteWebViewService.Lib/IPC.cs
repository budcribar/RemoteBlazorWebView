using Grpc.Core;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace PeakSWC.RemoteWebView
{
    public class IPC 
    {
        public const string ScrollMessagePrefix = "mirror-scroll:";
        public const string RestartingMessage = "restarting:";
        private readonly object browserStateLock = new();
        private readonly SemaphoreSlim clientWriteLock = new(1, 1);
        private StringRequest? latestScroll;
        private readonly Channel<WebMessageResponse> responseChannel = Channel.CreateUnbounded<WebMessageResponse>();
        private readonly Channel<StringRequest> browserResponseChannel = Channel.CreateUnbounded<StringRequest>();
        private readonly ConcurrentQueue<StringRequest> messageHistory = new ConcurrentQueue<StringRequest>();
        private readonly ConcurrentDictionary<BrowserResponseNode, Channel<StringRequest>> observers = new();
        private readonly HashSet<Task> processMessagesTasks = new();
        private volatile Task? processMessagesTask;
        private volatile string lentBy = string.Empty;
        private readonly CancellationToken cancellationToken;
        private readonly ILogger<RemoteWebViewService> logger;

        public IServerStreamWriter<WebMessageResponse>? ClientResponseStream { get; set; }

        /// <summary>The app asked for "participants:" messages (CreateWebView participantEvents).</summary>
        public bool ParticipantEvents { get; set; }

        /// <summary>The app asked for "localPageNeeded:" messages (CreateWebView localPageEvents).</summary>
        public bool LocalPageEvents { get; set; }

        /// <summary>Who may be given control (the session's own list). Null in tests that build an IPC on its own.</summary>
        public SessionControllers? Controllers { get; init; }

        /// <summary>
        /// The remote user who passed control to the owner (the PC's own window): they may take it back, so a technician who lets the
        /// person at the PC do something hands-on is not stuck if nobody is there. Empty once control moves any other way.
        /// </summary>
        public string LentBy { get => lentBy; set => lentBy = value; }

        /// <summary>The signed-in user id of an attached connection, or null when it is not attached.</summary>
        public string? ConnectionUserId(string clientId)
        {
            lock (browserStateLock)
            {
                foreach (var brn in observers.Keys)
                    if (brn.ClientId == clientId) return brn.UserId;
            }
            return null;
        }
        public void BrowserResponseStream(BrowserResponseNode brn, CancellationTokenSource linkedToken)
        {
            var channel = Channel.CreateUnbounded<StringRequest>();
            var token = linkedToken.Token;

            lock (browserStateLock)
            {
                foreach (var message in messageHistory)
                    channel.Writer.TryWrite(message);
                if (latestScroll != null) channel.Writer.TryWrite(latestScroll);
                observers.TryAdd(brn, channel);

                // The loop must always start: it is what takes the browser out of the session again when its stream ends.
                // Started with the stream's token it never ran for a browser that left straight after joining (a cancelled
                // token cancels the start), and that browser stayed in the roster for the rest of the session.
                Task? task = null;
                task = Task.Run(async () =>
                {
                    try
                    {
                        await ProcessMessages(brn, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (browserStateLock)
                        {
                            if (task != null)
                                processMessagesTasks.Remove(task);
                        }
                    }
                }, CancellationToken.None);
                processMessagesTasks.Add(task);
                processMessagesTask = task;
            }
        }

        public Task ClientTask { get; }
        public Task BrowserTask { get; }

        public Task? ProcessMessagesTask { get => processMessagesTask; set => processMessagesTask = value; }

        /// <summary>Snapshot of all active browser message-processing tasks for disposal/shutdown tracking.</summary>
        public Task[] GetProcessMessagesTasks()
        {
            lock (browserStateLock)
            {
                return processMessagesTasks.ToArray();
            }
        }

        private async Task WriteMessage(IServerStreamWriter<StringRequest> serverStreamWriter, StringRequest message, bool isMirror, CancellationToken cancellationToken)
        {
            try
            {
                await serverStreamWriter.WriteAsync(message, cancellationToken).ConfigureAwait(false);
                if (message.Request.Contains("BeginInvokeJS") && message.Request.Contains("import"))
                {
                    if (isMirror)
                        await Task.Delay(1000, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError($"Exception on Write Message {ex.Message}");
            }
        }

        public async ValueTask SendMessage(string message)
        {
            await browserResponseChannel.Writer.WriteAsync(new StringRequest { Request = message }, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// True when a browser connection with this clientId is currently attached.
        /// </summary>
        public bool HasConnection(string clientId)
        {
            lock (browserStateLock)
            {
                foreach (var brn in observers.Keys)
                    if (brn.ClientId == clientId) return true;
            }
            return false;
        }

        /// <summary>
        /// Control transfer: make <paramref name="primaryClientId"/> the controlling connection. Flips each attached
        /// connection's primary flag (so render fan-out routing stays correct) and tells every browser who now has
        /// control via a "primaryChanged:" message. Sent straight to each observer, not through message history, so a
        /// later-joining mirror is not replayed a stale hand-off.
        /// </summary>
        public void SetPrimary(string primaryClientId)
        {
            var notice = new StringRequest { Request = $"primaryChanged:{primaryClientId}" };
            lock (browserStateLock)
            {
                foreach (var brn in observers.Keys)
                    brn.IsPrimary = brn.ClientId == primaryClientId;
                foreach (var observer in observers.Values)
                    observer.Writer.TryWrite(notice);
            }
        }

        /// <summary>
        /// Marks <paramref name="primaryClientId"/> as the controlling connection without telling the browsers, for the first
        /// claim of control, which broadcasts the roster itself. The flag decides who receives controller-only responses.
        /// </summary>
        public void MarkPrimary(string primaryClientId)
        {
            lock (browserStateLock)
            {
                foreach (var brn in observers.Keys)
                    brn.IsPrimary = brn.ClientId == primaryClientId;
            }
        }

        /// <summary>
        /// Tells every attached browser that the app is about to restart ("restarting:"), so each page waits for the new
        /// copy and comes back by itself. Sent straight to each browser, not through message history.
        /// </summary>
        public void BroadcastRestarting()
        {
            var notice = new StringRequest { Request = RestartingMessage };
            lock (browserStateLock)
            {
                foreach (var observer in observers.Values)
                    observer.Writer.TryWrite(notice);
            }
        }

        /// <summary>
        /// Control transfer: tell every attached browser the current roster — each connection's clientId and whether it
        /// is the owner (the local control surface) or the current controller — so each control bubble can show who is
        /// present and who holds control, and name the other party for a hand-off. <paramref name="excludeClientId"/> is
        /// a connection that is leaving and may not have been removed from the observer set yet.
        /// </summary>
        public void BroadcastParticipants(string ownerClientId, string primaryClientId, string? excludeClientId = null)
        {
            var sb = new StringBuilder("participants:[");
            lock (browserStateLock)
            {
                bool first = true;
                // Join order: the first non-owner is the remote user. When control is limited to some users (SessionControllers),
                // their connections come first, so pages that hand control to "the remote user" pick one who may have it.
                var controllers = Controllers;
                bool limited = controllers?.IsLimited == true;
                foreach (var brn in observers.Keys.OrderBy(k => JoinRank(k, limited, ownerClientId, controllers)).ThenBy(k => k.JoinOrder))
                {
                    if (brn.ClientId == excludeClientId)
                        continue;
                    if (!first)
                        sb.Append(',');
                    first = false;
                    AppendParticipant(sb, brn, ownerClientId, primaryClientId);
                }
                sb.Append(']');
                var notice = new StringRequest { Request = sb.ToString() };
                foreach (var observer in observers.Values)
                    observer.Writer.TryWrite(notice);
                // The app hears it too (ParticipantsChanged), in order with the input it is sent - but only an app that
                // said it understands the message: older apps end the session on a command they do not know.
                if (ParticipantEvents)
                    responseChannel.Writer.TryWrite(new WebMessageResponse { Response = notice.Request });
            }
        }

        private static int JoinRank(BrowserResponseNode node, bool limited, string ownerClientId, SessionControllers? controllers) =>
            limited && node.ClientId != ownerClientId && !controllers!.Lists(node.UserId) ? 1 : 0;

        private void AppendParticipant(StringBuilder sb, BrowserResponseNode brn, string ownerClientId, string primaryClientId)
        {
            sb.Append("{\"id\":\"").Append(JsonEncodedText.Encode(brn.ClientId).ToString()).Append('"') // AOT-safe (no reflection serializer)
              .Append(",\"owner\":").Append(brn.ClientId == ownerClientId ? "true" : "false")
              .Append(",\"primary\":").Append(brn.ClientId == primaryClientId ? "true" : "false")
              .Append(",\"name\":\"").Append(JsonEncodedText.Encode(brn.UserName).ToString()).Append('"');
            var currentLentBy = lentBy;
            if (currentLentBy.Length > 0 && brn.ClientId == currentLentBy && primaryClientId == ownerClientId)
                sb.Append(",\"lender\":true"); // may take control back (SetPrimary)
            sb.Append('}');
        }

        public IPC(CancellationToken token, ILogger<RemoteWebViewService> logger, bool enableMirrors)
        {
            cancellationToken = token;
            this.logger = logger;
            ClientTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var m in responseChannel.Reader.ReadAllAsync(token).ConfigureAwait(false))
                    {
                        // Serialize the write

                        await WriteToClientAsync(m, token).ConfigureAwait(false);

                        if (logger.IsEnabled(LogLevel.Information))
                            logger.LogDebug($"Browser -> WebView {m.Response}");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError($"Client Task has shutdown {ex.Message}");
                }

            }, token);

            BrowserTask = Task.Run(async () =>
            {
                try
                {
                    await foreach (var m in browserResponseChannel.Reader.ReadAllAsync(token).ConfigureAwait(false))
                    {
                        lock (browserStateLock)
                        {
                            if (m.Request.StartsWith(ScrollMessagePrefix, StringComparison.Ordinal))
                            {
                                // Keep one snapshot for late mirrors, not every wheel tick forever.
                                if (enableMirrors) latestScroll = m;
                            }
                            else if (!m.Request.Contains("EndInvokeDotNet") && enableMirrors)
                                messageHistory.Enqueue(m);
                            // With mirroring off only the controlling connection sees the UI. Others still get the
                            // direct notices (roster, control changes, restart), which do not come through here.
                            foreach (var (node, observer) in observers)
                            {
                                if (enableMirrors || node.IsPrimary)
                                    observer.Writer.TryWrite(m);
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError($"Browser Task has shutdown {ex.Message}");
                }
            }, token);
        }

        private async Task ProcessMessages(BrowserResponseNode brn, CancellationToken cancellationToken)
        {
            if (observers.TryGetValue(brn, out var channel))
            {
                try
                {
                    await foreach (var request in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                    {
                        bool isPrimary = brn.IsPrimary;
                        if (isPrimary || !request.Request.Contains("EndInvokeDotNet", StringComparison.Ordinal))
                        {
                            await WriteMessage(brn.StreamWriter, request, !isPrimary, cancellationToken).ConfigureAwait(false);
                            if (logger.IsEnabled(LogLevel.Information))
                                logger.LogDebug($"WebView -> Browser {request.Id} {request.Request}");
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // The browser read ended because the caller cancelled it.
                }
                finally
                {
                    if (observers.TryRemove(brn, out var removed))
                    {
                        removed.Writer.TryComplete();
                    }
                }
            }
        }

        public ValueTask ReceiveMessage(WebMessageResponse message)
        {
            return responseChannel.Writer.WriteAsync(message,cancellationToken);
        }

        public Task LocationChanged(Point point)
        {
            return WriteToClientAsync(new WebMessageResponse { Response = "location:" + JsonSerializer.Serialize(point, JsonContext.Default.Point) }, cancellationToken);
        }
        public Task SizeChanged(Size size)
        {
            return WriteToClientAsync(new WebMessageResponse { Response = "size:" + JsonSerializer.Serialize(size, JsonContext.Default.Size) }, cancellationToken);
        }

        /// <summary>
        /// Writes one message to the app's stream. Every write to that stream goes through here: a gRPC response stream
        /// accepts one write at a time and throws on a second one that overlaps it, and the stream has several writers
        /// (browser input from the queue, the "browser attached" and "shutdown" notices, window moves). Does nothing
        /// when the app has not opened its stream.
        /// </summary>
        public async Task WriteToClientAsync(WebMessageResponse message, CancellationToken token = default)
        {
            var stream = ClientResponseStream;
            if (stream == null)
                return;

            await clientWriteLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await stream.WriteAsync(message, token).ConfigureAwait(false);
            }
            finally
            {
                clientWriteLock.Release();
            }
        }

        public void Shutdown()
        {
            try
            {
                responseChannel.Writer.Complete();
            }
            catch { }
            try
            {
                browserResponseChannel.Writer.Complete();
            }
            catch { }

        }
    }
}
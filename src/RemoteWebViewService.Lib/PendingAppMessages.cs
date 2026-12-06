using System;
using System.Collections.Concurrent;
using System.Threading.Tasks;

namespace PeakSWC.RemoteWebView
{
    /// <summary>
    /// The app messages a session's app has been sent and not yet answered, by correlation id. <see cref="AppMessageService"/>
    /// adds one per request; the app's "appReply:" (<see cref="RemoteWebViewService.SendMessage"/>) completes it.
    /// </summary>
    public sealed class PendingAppMessages
    {
        /// <summary>Most requests that may wait on one app at once.</summary>
        public const int MaxPending = 64;

        private readonly ConcurrentDictionary<string, TaskCompletionSource<AppReplyEnvelope>> waiting = new(StringComparer.Ordinal);

        public int Count => waiting.Count;

        /// <summary>Starts waiting for <paramref name="correlationId"/>; null when <see cref="MaxPending"/> are already waiting.</summary>
        public TaskCompletionSource<AppReplyEnvelope>? TryAdd(string correlationId)
        {
            if (waiting.Count >= MaxPending)
                return null;
            var source = new TaskCompletionSource<AppReplyEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
            return waiting.TryAdd(correlationId, source) ? source : null;
        }

        public void Remove(string correlationId) => waiting.TryRemove(correlationId, out _);

        /// <summary>Answers everyone still waiting with <paramref name="error"/> (the app's stream ended, so no reply can come).</summary>
        public void FailAll(string error, string message)
        {
            foreach (var correlationId in waiting.Keys)
            {
                if (waiting.TryRemove(correlationId, out var source))
                    source.TrySetResult(new AppReplyEnvelope { CorrelationId = correlationId, Ok = false, Error = error, Message = message });
            }
        }

        /// <summary>
        /// Hands a reply from the app to whoever is waiting for it. False when the text is not a reply envelope or nobody waits
        /// for its id (it came after a timeout, or the app sent one it was never asked for).
        /// </summary>
        public bool TryComplete(string replyJson)
        {
            AppReplyEnvelope reply;
            try
            {
                reply = AppMessageWire.Parse<AppReplyEnvelope>(replyJson);
            }
            catch (Exception ex) when (ex is Google.Protobuf.InvalidJsonException or Google.Protobuf.InvalidProtocolBufferException or FormatException)
            {
                return false;
            }
            return !string.IsNullOrEmpty(reply.CorrelationId)
                && waiting.TryRemove(reply.CorrelationId, out var source)
                && source.TrySetResult(reply);
        }
    }
}

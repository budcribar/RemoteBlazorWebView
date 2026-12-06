using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

namespace PeakSWC.RemoteWebView
{
    /// <summary>What a handler is told about the app message it is answering.</summary>
    /// <param name="Name">The message name, version included ("checks.run@1").</param>
    /// <param name="Caller">Who asked, as the relay saw them (a signed-in name, or a role such as "service"). Empty on a relay without sign-in.</param>
    /// <param name="Cancelled">Fires when the app's connection to the relay ends: nobody is left to read the answer.</param>
    public sealed record AppMessageContext(string Name, string Caller, CancellationToken Cancelled);

    /// <summary>
    /// Thrown by a handler to answer with a specific error code (for example "busy") instead of a result. Any other exception
    /// answers "handler_failed".
    /// </summary>
    public sealed class AppMessageException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    /// <summary>
    /// The app messages this app answers. Callers reach the app through the relay (AppMessageIPC.Send) with a name and a JSON
    /// payload; the handler registered for that name answers with JSON. Handlers run on a background thread, never the UI
    /// thread, and several may run at once: use the control's Dispatcher for UI work.
    /// </summary>
    public sealed class AppMessageHandlers
    {
        private readonly ConcurrentDictionary<string, Func<string, AppMessageContext, Task<string>>> handlers = new(StringComparer.Ordinal);

        /// <summary>Names with a handler.</summary>
        public System.Collections.Generic.ICollection<string> Names => handlers.Keys;

        /// <summary>Answers <paramref name="name"/> with <paramref name="handler"/>: JSON in, JSON out. Replaces an earlier handler for that name.</summary>
        public void Handle(string name, Func<string, AppMessageContext, Task<string>> handler)
        {
            if (!AppMessageWire.IsValidName(name))
                throw new ArgumentException($"A message name is 1 to {AppMessageWire.MaxNameLength} printable characters with no spaces.", nameof(name));
            ArgumentNullException.ThrowIfNull(handler);
            handlers[name] = handler;
        }

        /// <summary>
        /// Answers <paramref name="name"/> with a typed handler. The payload is read as <typeparamref name="TRequest"/> and the
        /// result written as <typeparamref name="TReply"/> with the given type info (from a JsonSerializerContext, so trimming and
        /// AOT keep working). A payload that can't be read answers "invalid_argument"; an empty payload reads as "null".
        /// </summary>
        public void Handle<TRequest, TReply>(string name, Func<TRequest?, AppMessageContext, Task<TReply>> handler, JsonTypeInfo<TRequest> requestType, JsonTypeInfo<TReply> replyType)
        {
            ArgumentNullException.ThrowIfNull(handler);
            ArgumentNullException.ThrowIfNull(requestType);
            ArgumentNullException.ThrowIfNull(replyType);
            Handle(name, async (payload, context) =>
            {
                TRequest? request;
                try
                {
                    request = JsonSerializer.Deserialize(string.IsNullOrWhiteSpace(payload) ? "null" : payload, requestType);
                }
                catch (JsonException ex)
                {
                    throw new AppMessageException(AppMessageErrors.InvalidArgument, ex.Message);
                }
                var reply = await handler(request, context).ConfigureAwait(false);
                return JsonSerializer.Serialize(reply, replyType);
            });
        }

        /// <summary>Stops answering <paramref name="name"/>.</summary>
        public bool Remove(string name) => handlers.TryRemove(name, out _);

        /// <summary>Runs the handler for one message and builds the reply (never throws).</summary>
        internal async Task<AppReplyEnvelope> DispatchAsync(AppMessageEnvelope message, CancellationToken cancellationToken)
        {
            var reply = new AppReplyEnvelope { CorrelationId = message.CorrelationId };
            if (!handlers.TryGetValue(message.Name, out var handler))
                return Failed(reply, AppMessageErrors.UnknownCommand, $"This app has no handler for '{message.Name}'.");

            string result;
            try
            {
                var context = new AppMessageContext(message.Name, message.Caller, cancellationToken);
                result = await Task.Run(() => handler(message.Payload, context), cancellationToken).ConfigureAwait(false) ?? string.Empty;
            }
            catch (AppMessageException ex)
            {
                return Failed(reply, ex.Code, ex.Message);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return Failed(reply, AppMessageErrors.AppDisconnected, "The app's connection ended.");
            }
            catch (Exception ex)
            {
                return Failed(reply, AppMessageErrors.HandlerFailed, ex.Message);
            }

            if (result.Length > AppMessageWire.MaxPayloadLength)
                return Failed(reply, AppMessageErrors.TooLarge, $"The reply is over {AppMessageWire.MaxPayloadLength} characters.");
            reply.Ok = true;
            reply.Payload = result;
            return reply;
        }

        internal static AppReplyEnvelope Failed(AppReplyEnvelope reply, string error, string message)
        {
            reply.Ok = false;
            reply.Error = error;
            reply.Message = message;
            return reply;
        }
    }
}

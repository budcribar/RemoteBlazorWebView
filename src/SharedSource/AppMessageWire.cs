using Google.Protobuf;

namespace PeakSWC.RemoteWebView
{
    /// <summary>
    /// How app messages travel between the relay and the app (compiled into both). The relay writes
    /// <see cref="MessagePrefix"/> + an <c>AppMessageEnvelope</c> down the app's CreateWebView stream; the app answers with
    /// WebViewIPC.SendMessage <see cref="ReplyPrefix"/> + an <c>AppReplyEnvelope</c>, which the relay keeps for itself and never
    /// passes on to browsers. Envelopes are protobuf JSON, so neither side needs reflection to read them.
    /// </summary>
    internal static class AppMessageWire
    {
        public const string MessageCommand = "appMessage";
        public const string MessagePrefix = MessageCommand + ":";
        public const string ReplyPrefix = "appReply:";

        /// <summary>Largest payload, in characters, either way. Bigger requests are refused and bigger replies become an error.</summary>
        public const int MaxPayloadLength = 1024 * 1024;

        /// <summary>Longest message name ("checks.run@1").</summary>
        public const int MaxNameLength = 128;

        public static string Format(IMessage envelope) => JsonFormatter.Default.Format(envelope);

        public static T Parse<T>(string json) where T : IMessage, new() => JsonParser.Default.Parse<T>(json);

        /// <summary>A name is 1 to <see cref="MaxNameLength"/> printable ASCII characters with no spaces.</summary>
        public static bool IsValidName(string? name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
                return false;
            foreach (var c in name)
            {
                if (c <= ' ' || c > '~')
                    return false;
            }
            return true;
        }
    }

    /// <summary>The error codes an app message can come back with (<c>AppMessageReply.Error</c>).</summary>
    internal static class AppMessageErrors
    {
        /// <summary>The app has no handler for that name (or registered none at all).</summary>
        public const string UnknownCommand = "unknown_command";
        /// <summary>The handler threw.</summary>
        public const string HandlerFailed = "handler_failed";
        /// <summary>The payload could not be read as the handler's request type.</summary>
        public const string InvalidArgument = "invalid_argument";
        /// <summary>The app's connection ended before it answered.</summary>
        public const string AppDisconnected = "app_disconnected";
        /// <summary>The app did not answer in time.</summary>
        public const string Timeout = "timeout";
        /// <summary>The caller may not use this session.</summary>
        public const string NotAllowed = "not_allowed";
        /// <summary>No session has that id.</summary>
        public const string NotFound = "not_found";
        /// <summary>The request or the reply was bigger than the limit.</summary>
        public const string TooLarge = "too_large";
        /// <summary>Too many messages are waiting on this session's answers.</summary>
        public const string TooManyRequests = "too_many_requests";
    }
}

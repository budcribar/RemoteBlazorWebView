//$(UserProfile)\.nuget\packages\$(AssemblyName.toLower())\$(Version)\lib

using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace PeakSWC.RemoteWebView
{
    public class RemoteWebView(IBlazorWebView blazorWebView, string hostHtmlPath, Dispatcher dispatcher, IFileProvider fileProvider, ILogger logger)
    {
        public static IFileProvider CreateFileProvider(string contentRootDir, string hostPage, string manifestRoot = "embedded")
        {
            var root = Path.GetDirectoryName(hostPage) ?? string.Empty;
            var entryAssembly = Assembly.GetEntryAssembly()!;

            // Non-embedded apps pass the wwwroot directory beside the exe. Embedded
            // publishes have no on-disk wwwroot. Through .NET 10, PhysicalFileProvider
            // threw DirectoryNotFoundException and the catch below selected the embedded manifest.
            // .NET 11 constructs a PhysicalFileProvider for a missing directory and reports every
            // file as not found, which skips the manifest. Only use the physical provider when
            // the directory is actually present.
            if (Directory.Exists(contentRootDir))
            {
                try
                {
                    return new PhysicalFileProvider(contentRootDir);
                }
                catch (Exception) { }
            }

            try
            {
                return new ManifestEmbeddedFileProvider(new FixedManifestEmbeddedAssembly(entryAssembly), Path.Combine(manifestRoot, root));
            }
            catch (Exception) { }

            try
            {
                return new EmbeddedFileProvider(entryAssembly);
            }
            catch (Exception) { }

            return new NullFileProvider();

        }

        public static void Restart(IBlazorWebView blazorWebView)
        {
            var psi = new ProcessStartInfo
            {
                FileName = Process.GetCurrentProcess().MainModule?.FileName
            };
            psi.ArgumentList.Add($"-u={blazorWebView.ServerUri}");
            psi.ArgumentList.Add($"-i={blazorWebView.Id}");
            Process p = new()
            {
                StartInfo = psi
            };
            p.Start();
        }

        #region private

        private int disconnectedFired;
        private readonly object bootLock = new();
        private WebViewIPC.WebViewIPCClient? client = null;
        private ClientFileSyncManager? fileClient;
        private readonly CancellationTokenSource cts = new();
        private int _disposed;

        private CancellationToken GetSafeToken()
        {
            try
            {
                return Volatile.Read(ref _disposed) != 0 ? new CancellationToken(canceled: true) : cts.Token;
            }
            catch (ObjectDisposedException)
            {
                return new CancellationToken(canceled: true);
            }
        }

        private void CancelCts()
        {
            try
            {
                if (Volatile.Read(ref _disposed) == 0)
                    cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        #endregion

        public string HostHtmlPath { get; } = hostHtmlPath;
        public Dispatcher? Dispatcher { get; set; } = dispatcher;

        private uint PingIntervalSeconds {get;set;}

        private GrpcChannel? channel;

        // This session's own secret for its calls to the relay: sent with CreateWebView and, as the x-app-key header, with
        // every later call, so that knowing the session id is not enough to end the session or talk to its browsers.
        private readonly string appKey = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

        protected WebViewIPC.WebViewIPCClient? Client()
        {
            // TODO Pass cts to other requests
            if (blazorWebView.ServerUri == null) return null;
            PingIntervalSeconds = blazorWebView.PingIntervalSeconds;

            if (client == null)
            {
                bool healthy = false; 
                string url = new Uri(blazorWebView.ServerUri, "health").ToString();
                Task.Run(async () => healthy = await HealthCheck.WaitAsync(url).ConfigureAwait(false), CancellationToken.None).Wait(CancellationToken.None);
                if (!healthy)
                {
                    Exception exception1 = new("Timeout waiting for server to start");
                    FireDisconnected(exception1);
                    throw exception1;
                }
                // Wait for server to start

                channel = GrpcChannel.ForAddress(blazorWebView.ServerUri,
                    new GrpcChannelOptions
                    {
                        HttpHandler = new AppKeyHandler(appKey)
                        {
                            InnerHandler = new SocketsHttpHandler
                            {
                                PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
                                KeepAlivePingDelay = TimeSpan.FromSeconds(30),
                                KeepAlivePingTimeout = TimeSpan.FromSeconds(120),   // 30 seconds is not enough to pass stress tests
                                EnableMultipleHttp2Connections = true,
                                // An embedded relay's own certificate, when the app trusts it (TrustedServerCertificates).
                                SslOptions = { RemoteCertificateValidationCallback = TrustedServerCertificates.Validate },
                            }
                        }
                    });

                client = new WebViewIPC.WebViewIPCClient(channel);

                if (logger.IsEnabled(LogLevel.Debug))
                {
                    logger.LogDebug(" Id: {Id} ServerUri: {ServerUri} Markup: {Markup} PingInterval: {PingIntervalSeconds} Group:{Group} EnableMirrors:{EnableMirrors}", blazorWebView.Id, blazorWebView.ServerUri, blazorWebView.Markup.Replace("\r\n", "").Replace(" ", ""), PingIntervalSeconds, blazorWebView.Group, blazorWebView.EnableMirrors);
                }
                var token = GetSafeToken();
                var events = client.CreateWebView(new CreateWebViewRequest { Id = blazorWebView.Id.ToString(), HtmlHostPath = HostHtmlPath, Markup = blazorWebView.Markup, Group = blazorWebView.Group, HostName = Dns.GetHostName(), Pid = Environment.ProcessId, ProcessName = Process.GetCurrentProcess().ProcessName, EnableMirrors = blazorWebView.EnableMirrors, VoiceHostKey = (blazorWebView as IVoiceHost)?.VoiceHostKey ?? "", OwnerKey = blazorWebView.OwnerKey ?? "", ParticipantEvents = true, LocalPageEvents = true, AppKey = appKey }, cancellationToken: token);

                Exception? exception = ProcessBrowserMessages(blazorWebView, events).Result;

                if (exception != null) { 
                    FireDisconnected(exception);
                    throw exception;
                }
                fileClient = new ClientFileSyncManager(client, blazorWebView.Id, HostHtmlPath, fileProvider, FireDisconnected, logger, StaticContentCacheControl.ProviderOrDefault(blazorWebView.StaticContentCacheControlProvider));
                fileClient.HandleServerRequests(token);

                MonitorPingTask(blazorWebView,client);
            }
            return client;
        }

        private void MonitorPingTask(IBlazorWebView blazorWebView, WebViewIPC.WebViewIPCClient client)
        {
            var token = GetSafeToken();
            _ = Task.Factory.StartNew(async () =>
            {
                try
                {
                    var pings = client.Ping(cancellationToken: token);
                    await pings.RequestStream.WriteAsync(new PingMessageRequest { Id = blazorWebView.Id.ToString(), Initialize = true, PingIntervalSeconds = (int)PingIntervalSeconds }, token).ConfigureAwait(false);

                    await foreach (var message in pings.ResponseStream.ReadAllAsync(token).ConfigureAwait(false))
                    {
                        if (message.Cancelled) throw new Exception("Ping timeout exceeded");

                        await pings.RequestStream.WriteAsync(new PingMessageRequest { Id = message.Id, Initialize = false }, token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    FireDisconnected(ex);
                }

            }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        private async Task<Exception?> ProcessBrowserMessages(IBlazorWebView blazorWebView, AsyncServerStreamingCall<WebMessageResponse> events)
        {
            Exception? exception = null;
            bool connected = false;
            var completionSource = new TaskCompletionSource<bool>();

            _ = Task.Factory.StartNew(async () =>
            {
                var token = GetSafeToken();
                try
                {
                    await foreach (var message in events.ResponseStream.ReadAllAsync(token).ConfigureAwait(false))
                    {
                        ReadOnlySpan<char> responseSpan = message.Response.AsSpan();
                        int separatorIndex = responseSpan.IndexOf(':');

                        if (separatorIndex <= 0)
                        {
                            throw new Exception($"Invalid message format received: {message.Response}");
                        }

                        ReadOnlySpan<char> commandSpan = responseSpan[..separatorIndex];

                        if (commandSpan.Equals("__bwv", StringComparison.OrdinalIgnoreCase))
                        {
                            OnWebMessageReceived?.Invoke(message.Url, message.Response);
                        }
                        else if (commandSpan.Equals("browserAttached", StringComparison.OrdinalIgnoreCase))
                        {
                            _ = Task.Run(async () =>
                            {
                                try
                                {
                                    // TODO Create property for timeout value
                                    await Task.Delay(TimeSpan.FromSeconds(90), token).ConfigureAwait(false);
                                }
                                catch (Exception) { return; }

                                if (!connected)
                                {
                                    FireDisconnected(new Exception("Browser connection timed out"));
                                    CancelCts();
                                }
                            }, token);
                            completionSource.TrySetResult(true); // Signal completion
                        }
                        else if (commandSpan.Equals("created", StringComparison.OrdinalIgnoreCase))
                        {
                            completionSource.TrySetResult(true); // Signal completion
                            await blazorWebView.WaitForInitializationComplete().ConfigureAwait(false);
                            FireReadyToConnect();
                        }
                        else if (commandSpan.Equals("createFailed", StringComparison.OrdinalIgnoreCase))
                        {
                            exception = new Exception("WebView Create failed - Id must be unique");
                            logger.LogError(exception, "WebView creation failed due to duplicate Id.");
                            completionSource.TrySetResult(false); // Signal failure
                            break; // Exit processing on failure
                        }
                        else if (commandSpan.Equals("refreshed", StringComparison.OrdinalIgnoreCase))
                        {
                            lock (bootLock)
                            {
                                // A refresh owns teardown from here on: prevent Shutdown()/cts.Cancel() stream errors
                                // (Ping/FileSync) from racing ahead with FireDisconnected before Refreshed can restart the app.
                                Interlocked.Exchange(ref disconnectedFired, 1);
                                Shutdown();
                                FireRefreshed();
                                logger.LogDebug("Service refreshed. Connection shut down.");
                                CancelCts();
                            }
                            break; // Exit processing after refresh
                        }
                        else if (commandSpan.Equals("shutdown", StringComparison.OrdinalIgnoreCase))
                        {
                            var shutdownException = new Exception("Server shut down connection");
                            FireDisconnected(shutdownException);
                            logger.LogWarning(shutdownException, "Received 'shutdown' command from server.");
                            CancelCts();
                            break; // Exit processing on shutdown
                        }
                        else if (commandSpan.Equals("participants", StringComparison.OrdinalIgnoreCase))
                        {
                            // Who is in the shared session and who has control (sent because CreateWebView set participantEvents).
                            FireParticipantsChanged(message.Response[(separatorIndex + 1)..]);
                        }
                        else if (commandSpan.Equals("localPageNeeded", StringComparison.OrdinalIgnoreCase))
                        {
                            // A browser waits on /mirror, which opens after this app's own page (sent because CreateWebView set localPageEvents).
                            FireLocalPageNeeded();
                        }
                        else if (commandSpan.Equals("location", StringComparison.OrdinalIgnoreCase) || commandSpan.Equals("size", StringComparison.OrdinalIgnoreCase))
                        {
                            // Informational window location/size notifications from IPC; no action required on the client.
                        }
                        else if (commandSpan.Equals(AppMessageWire.MessageCommand, StringComparison.Ordinal))
                        {
                            // Answered in the background: a slow handler must not hold up the stream (and Blazor's traffic on it).
                            _ = AnswerAppMessageAsync(blazorWebView, message.Response[(separatorIndex + 1)..]);
                        }
                        else if (commandSpan.Equals("connected", StringComparison.OrdinalIgnoreCase))
                        {
                            ReadOnlySpan<char> payloadSpan = responseSpan[(separatorIndex + 1)..];
                            string payloadString = payloadSpan.ToString(); // Convert span to string here
                            connected = await HandleConnectedAsync(blazorWebView, payloadString, message.Cookies, token).ConfigureAwait(false);
                        }
                        else
                        {
                            // A newer relay may send names this app doesn't know: skip them rather than drop the session.
                            logger.LogWarning("Ignored an unknown message from the relay: {Command}", commandSpan.ToString());
                        }
                    }
                }
                catch (Exception ex)
                {
                    exception = ex;

                    if (connected)
                        FireDisconnected(ex);

                    if(ex is not TaskCanceledException)
                        logger.LogError(ex, "An unexpected error occurred while processing browser messages.");
                    
                    await DisposeAsyncCore().ConfigureAwait(false);
                }
                finally
                {
                    completionSource.TrySetResult(true); // Ensure the task completes even in case of an error
                }
            }, TaskCreationOptions.LongRunning);

            // Await the completion of the processing task
            await completionSource.Task.ConfigureAwait(false);

            return exception;
        }


        #region Helper Methods

        /// <summary>Runs the app's handler for one app message and sends the reply to the relay. Never throws.</summary>
        private async Task AnswerAppMessageAsync(IBlazorWebView blazorWebView, string json)
        {
            AppMessageEnvelope message;
            try
            {
                message = AppMessageWire.Parse<AppMessageEnvelope>(json);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Ignored an app message that could not be read.");
                return;
            }

            try
            {
                var token = GetSafeToken();
                var reply = blazorWebView.AppMessages is { } handlers
                    ? await handlers.DispatchAsync(message, token).ConfigureAwait(false)
                    : AppMessageHandlers.Failed(new AppReplyEnvelope { CorrelationId = message.CorrelationId }, AppMessageErrors.UnknownCommand, "This app answers no app messages.");
                if (client is { } c)
                    await c.SendMessageAsync(new SendMessageRequest { Id = blazorWebView.Id.ToString(), Message = AppMessageWire.ReplyPrefix + AppMessageWire.Format(reply) }, cancellationToken: token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException || (ex is RpcException rpc && rpc.StatusCode == StatusCode.Cancelled))
            {
                // The connection ended; the relay tells the caller.
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not answer app message {Name}.", message.Name);
            }
        }

        /// <summary>
        /// Handles the "connected" command by setting cookies and firing connected event.
        /// </summary>
        /// <param name="blazorWebView">The Blazor web view instance.</param>
        /// <param name="payload">The payload containing connection details.</param>
        /// <param name="cancellationToken">Token to observe for cancellation.</param>
        /// <returns>A task representing the asynchronous operation.</returns>
        private async Task<bool> HandleConnectedAsync(IBlazorWebView blazorWebView, string payload, string cookies, CancellationToken cancellationToken)
        {
            var connected = true;
            try
            {
                // Deserialize cookies from the cookies
                IDictionary<string, string>? cookiesDictionary = JsonConvert.DeserializeObject<IDictionary<string, string>>(cookies);
                if (cookiesDictionary != null)
                {
                    // Assuming Dispatcher is a UI thread dispatcher
                    if (Dispatcher != null)
                    {
                        await Dispatcher.InvokeAsync(() =>
                        {
                            try
                            {
                                if (blazorWebView.CookieManager is { } cookieManager)
                                {
                                    foreach (var (name, value) in cookiesDictionary)
                                    {
                                        var cookie = cookieManager.CreateCookie(name, value, blazorWebView.ServerUri?.Host, "/");
                                        // Uncomment the line below if you intend to add/update cookies
                                        // cookieManager.AddOrUpdateCookie(cookie);  // TODO
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                logger.LogError(ex, "Error setting cookies in Blazor WebView.");
                                connected = false;
                            }
                        });
                    }
                    else
                    {
                        logger.LogError("Dispatcher is null. Cannot set cookies on the UI thread.");
                        connected = false;
                    }
                }
            }
            catch (Newtonsoft.Json.JsonException ex)
            {
                logger.LogError(ex, "Failed to deserialize cookies from 'connected' message.");
                connected = false;
            }

            try
            {
                // Parse the payload: "connected:url|user"
                int pipeIndex = payload.IndexOf('|');
                var user = pipeIndex >= 0 ? payload[(pipeIndex + 1)..] : string.Empty;
                var rawIp = pipeIndex >= 0 ? payload[..pipeIndex] : payload;
                if (rawIp.StartsWith("connected:", StringComparison.OrdinalIgnoreCase))
                    rawIp = rawIp["connected:".Length..];
                var ipPart = rawIp;
                FireConnected(ipPart, user);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error parsing 'connected' message payload.");
                connected = false;
            }
            return connected;
        }



        /// <summary>
        /// Shuts down the communication channel gracefully.
        /// </summary>
        private async Task ShutdownChannelAsync()
        {
            if (channel == null)
                return;

            try
            {
                // Grpc.Net.Client's GrpcChannel does not override ChannelBase.ShutdownAsyncCore, so
                // ShutdownAsync is a no-op. Dispose releases the handler and cancels active calls.
                await channel.ShutdownAsync().ConfigureAwait(false);
                channel.Dispose();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error shutting down channel.");
            }
        }

        
        #endregion

        void Shutdown()
        {
            var fc = fileClient;
            Dispatcher?.InvokeAsync(async () =>
            {
                if (fc is not null)
                    await fc.CloseAsync().ConfigureAwait(false);
                Client()?.Shutdown(new IdMessageRequest { Id = blazorWebView.Id.ToString() }, cancellationToken: CancellationToken.None);
            });
        }

        void FireReadyToConnect()
        {
            Dispatcher?.InvokeAsync(() => blazorWebView.FireReadyToConnect(new ReadyToConnectEventArgs(blazorWebView.Id, blazorWebView.ServerUri! )));
        }

        void FireParticipantsChanged(string json)
        {
            IReadOnlyList<Participant> participants;
            try
            {
                participants = ParticipantRoster.Parse(json);
            }
            catch (System.Text.Json.JsonException ex)
            {
                logger.LogError(ex, "Ignored a participants message that is not valid JSON.");
                return;
            }
            Dispatcher?.InvokeAsync(() => blazorWebView.FireParticipantsChanged(new ParticipantsChangedEventArgs(blazorWebView.Id, participants)));
        }

        void FireLocalPageNeeded()
        {
            Dispatcher?.InvokeAsync(blazorWebView.FireLocalPageNeeded);
        }

        void FireConnected(string ip, string user)
        {
            Dispatcher?.InvokeAsync(() => blazorWebView.FireConnected(new ConnectedEventArgs(blazorWebView.Id, blazorWebView.ServerUri!, ip, user)));
        }

        void FireDisconnected(Exception exception)
        {
            if (Interlocked.Exchange(ref disconnectedFired, 1) != 0) return;
            Dispatcher?.InvokeAsync(() => blazorWebView.FireDisconnected(new DisconnectedEventArgs(blazorWebView.Id, blazorWebView.ServerUri!, exception)));
        }

        void FireRefreshed()
        {
            var dispatcher = Dispatcher;
            if (dispatcher is null) return;
            // Normally the app's Refreshed handler runs on the UI thread. If that thread is stuck, the app's
            // RestartWhenUnresponsive (when set) runs here instead, so a restart request still restarts the app.
            _ = UnresponsiveUiWatchdog.Run(
                work => dispatcher.InvokeAsync(work),
                () => blazorWebView.FireRefreshed(new RefreshedEventArgs(blazorWebView.Id, blazorWebView.ServerUri!)),
                blazorWebView.RestartWhenUnresponsive,
                onFallbackError: ex => logger.LogError(ex, "RestartWhenUnresponsive failed."));
        }

        public event EventHandler<string>? OnWebMessageReceived;

        public static string GenMarkup(Uri? uri,Guid id)
        {
            var color = "#f1f1f1";
            var hostname = Dns.GetHostName();
      
            var baseUri = uri?.ToString().TrimEnd('/');
            var url = string.IsNullOrEmpty(baseUri) ? $"app/{id}" : $"{baseUri}/app/{id}";

            string style = $@"
            <style>
            .card{id} {{
                box-shadow: 0 4px 8px 0 rgba(0, 0, 0, 0.2);
                padding: 16px;
                text-align: center;
                background-color: {color};
                width: 300px;
                margin-bottom: 15px;
            }}
            </style>";
            string div = $@"
                {style}
                <div class='card{id}'>
                    <h3><a href = '{url}' > {hostname} </a></h3>
                </div>
                ";

            return div;
        }

        public void NavigateToUrl(string _url) { _ = Client(); }

        public void SendMessage(string message)
        {
            Client()?.SendMessage(new SendMessageRequest { Id = blazorWebView.Id.ToString(), Message = message }, cancellationToken: CancellationToken.None);
        }

        public void Initialize()
        {
            _ = Client();
        }

        public async ValueTask DisposeAsyncCore()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
                return;

            Interlocked.Exchange(ref disconnectedFired, 1);
            if (fileClient is { } fc)
                await fc.CloseAsync().ConfigureAwait(false);

            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            cts.Dispose();
            await ShutdownChannelAsync().ConfigureAwait(false);
        }
    }
}

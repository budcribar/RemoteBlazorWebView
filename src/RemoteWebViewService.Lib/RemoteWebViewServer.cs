using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace PeakSWC.RemoteWebView
{
    /// <summary>
    /// Entry points for hosting the RemoteWebViewService, either as the standalone exe
    /// (<see cref="Run(string[])"/>) or inside another process such as a WPF app
    /// (<see cref="StartAsync(RemoteWebViewServerOptions, CancellationToken)"/>).
    /// </summary>
    public static class RemoteWebViewServer
    {
        /// <summary>Configuration key that turns off UseHttpsRedirection (set by the embedded host when it serves plain HTTP).</summary>
        internal const string HttpsRedirectionKey = "RemoteWebView:HttpsRedirection";
        /// <summary>Configuration key that tells Startup the host owns logging, so it must not clear providers or add the Event Log.</summary>
        internal const string EmbeddedKey = "RemoteWebView:Embedded";

        #region Standalone exe

        /// <summary>Runs the service the way RemoteWebViewService.exe always has. Blocks until shutdown.</summary>
        public static void Run(string[] args)
        {
            ThreadPool.SetMinThreads(workerThreads: 200, completionPortThreads: 200);
            Directory.SetCurrentDirectory(AppContext.BaseDirectory);
            CreateHostBuilder(args).Build().Run();
        }

        /// <summary>
        /// Blocking form kept for compatibility with the net9SplitNuget API: HTTPS on loopback with the
        /// ASP.NET Core development certificate. Prefer <see cref="StartAsync(RemoteWebViewServerOptions, CancellationToken)"/>.
        /// </summary>
        public static void Run(int port, int maxNumClients = int.MaxValue, IEnumerable<string>? frameAncestors = null)
        {
            var options = new RemoteWebViewServerOptions
            {
                Port = port,
                MaxClients = maxNumClients,
                FrameAncestors = frameAncestors?.ToList() ?? [],
                UseHttps = true,
            };
            using var server = StartAsync(options).GetAwaiter().GetResult();
            server.WaitForShutdownAsync().GetAwaiter().GetResult();
        }

        public static IHostBuilder CreateHostBuilder(string[] args) => Host.CreateDefaultBuilder(args).ConfigureWebHostDefaults(webBuilder =>
        {
            webBuilder.ConfigureKestrel(options =>
            {
                // Agents hold one AgentHub.Connect stream open indefinitely (heartbeat every 30 s).
                // Kestrel does not time out an HTTP/2 connection while a stream is active, and gRPC turns off the
                // minimum request body data rate for streaming calls. Server pings keep NAT/proxy mappings warm
                // in both directions and close connections whose peer vanished without a FIN.
                ConfigureKeepAlive(options);

                // Container mode (e.g. Railway TCP proxy): Kestrel terminates TLS itself on 0.0.0.0:<port>.
                var containerCert = LoadContainerCertificate();
                if (containerCert != null)
                {
                    int port = int.TryParse(Environment.GetEnvironmentVariable("REMOTEWEBVIEW_TLS_PORT"), out var p) ? p : 8443;
                    options.ListenAnyIP(port, listenOptions =>
                    {
                        listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
                        listenOptions.UseHttps(containerCert);
                    });
                    return;
                }
                options.Listen(IPAddress.Loopback, 5001, listenOptions =>
                {
                    listenOptions.UseHttps();
                    //listenOptions.Protocols = HttpProtocols.Http1AndHttp2AndHttp3; // http3 needs a real certificate
                    listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
                });
                ListenWithOptionalDevCertificate(options);
            });

            webBuilder.UseStartup<Startup>();
        });

        public static bool IsContainerMode =>
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("REMOTEWEBVIEW_TLS_CERT_PEM")) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("REMOTEWEBVIEW_TLS_PFX_BASE64"));

        // PEM cert+key (preferred) or base64 PFX + REMOTEWEBVIEW_TLS_PFX_PASSWORD. Returns null when not configured.
        private static X509Certificate2? LoadContainerCertificate()
        {
            string? certPem = Environment.GetEnvironmentVariable("REMOTEWEBVIEW_TLS_CERT_PEM");
            string? keyPem = Environment.GetEnvironmentVariable("REMOTEWEBVIEW_TLS_KEY_PEM");
            if (!string.IsNullOrEmpty(certPem) && !string.IsNullOrEmpty(keyPem))
            {
                using var pem = X509Certificate2.CreateFromPem(certPem, keyPem);
                // Re-import so the private key is usable by SslStream on all platforms
                return X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
            }
            string? pfxB64 = Environment.GetEnvironmentVariable("REMOTEWEBVIEW_TLS_PFX_BASE64");
            if (!string.IsNullOrEmpty(pfxB64))
                return X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(pfxB64), Environment.GetEnvironmentVariable("REMOTEWEBVIEW_TLS_PFX_PASSWORD"));
            return null;
        }

        // Optional extra HTTPS endpoint for a developer certificate. Nothing is bound unless
        // REMOTEWEBVIEW_DEV_LISTEN_ADDRESS and REMOTEWEBVIEW_DEV_CERT_PATH are set and the file exists.
        // REMOTEWEBVIEW_DEV_LISTEN_PORT defaults to 5002. REMOTEWEBVIEW_DEV_CERT_PASSWORD may be empty.
        private static void ListenWithOptionalDevCertificate(KestrelServerOptions options)
        {
            string? certificatePath = Environment.GetEnvironmentVariable("REMOTEWEBVIEW_DEV_CERT_PATH");
            if (!TryParseDevCertificateListen(
                    Environment.GetEnvironmentVariable("REMOTEWEBVIEW_DEV_LISTEN_ADDRESS"),
                    certificatePath,
                    Environment.GetEnvironmentVariable("REMOTEWEBVIEW_DEV_LISTEN_PORT"),
                    out var address,
                    out var port)
                || address == null
                || string.IsNullOrWhiteSpace(certificatePath)
                || !File.Exists(certificatePath))
                return;

            string password = Environment.GetEnvironmentVariable("REMOTEWEBVIEW_DEV_CERT_PASSWORD") ?? string.Empty;
            options.Listen(address, port, listenOptions =>
            {
                listenOptions.UseHttps(certificatePath, password);
                listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
            });
        }

        internal static bool TryParseDevCertificateListen(string? address, string? certificatePath, string? portText, out IPAddress? parsedAddress, out int port)
        {
            parsedAddress = null;
            port = 0;
            if (string.IsNullOrWhiteSpace(address) || string.IsNullOrWhiteSpace(certificatePath) || !IPAddress.TryParse(address.Trim(), out parsedAddress))
                return false;
            if (string.IsNullOrWhiteSpace(portText))
            {
                port = 5002;
                return true;
            }

            return int.TryParse(portText.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port)
                && port is >= 1 and <= 65535;
        }

        private static void ConfigureKeepAlive(KestrelServerOptions options)
        {
            options.Limits.Http2.KeepAlivePingDelay = TimeSpan.FromSeconds(30);
            options.Limits.Http2.KeepAlivePingTimeout = TimeSpan.FromSeconds(60);
        }

        #endregion

        #region Embedded

        /// <summary>Starts the service in this process on loopback, HTTPS with its own certificate, on a free port.</summary>
        public static Task<EmbeddedRemoteWebViewServer> StartAsync(int port = 0, int maxNumClients = int.MaxValue, IEnumerable<string>? frameAncestors = null, CancellationToken cancellationToken = default) =>
            StartAsync(new RemoteWebViewServerOptions { Port = port, MaxClients = maxNumClients, FrameAncestors = frameAncestors?.ToList() ?? [] }, cancellationToken);

        /// <summary>
        /// Starts the service in this process and returns once Kestrel is listening. Does not block, does not
        /// change the current directory or thread pool settings, and does not read the host app's appsettings.json
        /// or environment variables. Dispose (or call StopAsync on) the result to shut it down.
        /// </summary>
        public static async Task<EmbeddedRemoteWebViewServer> StartAsync(RemoteWebViewServerOptions options, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            options.Validate();

            // Always TLS: one port serves browsers (HTTP/1.1, gRPC-Web) and the native gRPC client (HTTP/2), picked by ALPN. Cleartext
            // can't do both on one port (Kestrel answers h2c prior knowledge on an Http1AndHttp2 endpoint with HTTP_1_1_REQUIRED), and the
            // native client's two-way streams can't use gRPC-Web. Without a certificate or the development one, the server makes its own.
            var certificate = options.Certificate ?? (options.UseHttps ? null : EmbeddedCertificate.Create(options.Address));
            var bound = new BoundEndpoints();
            var host = BuildEmbeddedHost(options, certificate, bound);
            try
            {
                await host.StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                host.Dispose();
                throw;
            }

            // Kestrel writes the bound endpoint (real port when 0 was asked for) back into the ListenOptions.
            return new EmbeddedRemoteWebViewServer(host, ToUri("https", bound.Browser!), certificate);
        }

        private static IHost BuildEmbeddedHost(RemoteWebViewServerOptions options, X509Certificate2? certificate, BoundEndpoints bound)
        {
            var settings = EmbeddedSettings(options);
            return new HostBuilder()
                .UseContentRoot(AppContext.BaseDirectory)
                .ConfigureHostConfiguration(c => c.AddInMemoryCollection(settings))
                .ConfigureAppConfiguration(c => c.AddInMemoryCollection(settings))
                .ConfigureLogging(lb =>
                {
                    if (options.ConfigureLogging != null) options.ConfigureLogging(lb);
                })
                .ConfigureServices(services => AddEmbeddedServices(services, options))
                .ConfigureWebHost(web =>
                {
                    web.UseKestrel(k => ConfigureEmbeddedKestrel(k, options, certificate, bound));
                    web.UseStartup<Startup>();
                })
                .Build();
        }

        private static Dictionary<string, string?> EmbeddedSettings(RemoteWebViewServerOptions options)
        {
            var settings = new Dictionary<string, string?>
            {
                [EmbeddedKey] = "true",
                [HttpsRedirectionKey] = "true",
            };
            foreach (var kv in options.Configuration)
                settings[kv.Key] = kv.Value;
            return settings;
        }

        private static void AddEmbeddedServices(IServiceCollection services, RemoteWebViewServerOptions options)
        {
            // The host app owns process lifetime: no Ctrl+C / SIGTERM / ProcessExit hooks.
            services.Replace(ServiceDescriptor.Singleton<IHostLifetime, EmbeddedHostLifetime>());
            services.AddSingleton(new MaxClientsOptions { MaxClients = options.MaxClients });
            services.AddSingleton(new FrameAncestorsOptions(options.FrameAncestors) { AllowOpaqueOrigin = options.AllowOpaqueOrigin });
            services.AddTransient<IStartupFilter, EmbeddedStartupFilter>();
            if (options.Authorization != null)
                services.AddSingleton(options.Authorization); // Startup uses this one instead of the configured provider
            options.ConfigureTestServices?.Invoke(services);
        }

        private static void ConfigureEmbeddedKestrel(KestrelServerOptions kestrel, RemoteWebViewServerOptions options, X509Certificate2? certificate, BoundEndpoints bound)
        {
            ConfigureKeepAlive(kestrel);
            kestrel.Listen(options.Address, options.Port, listen =>
            {
                bound.Browser = listen;
                // TLS: ALPN picks HTTP/1.1 (browsers) or HTTP/2 (gRPC client) on one port.
                listen.Protocols = HttpProtocols.Http1AndHttp2;
                if (certificate != null) listen.UseHttps(certificate);
                else listen.UseHttps(); // UseHttps: the ASP.NET Core development certificate
            });
        }

        private sealed class BoundEndpoints
        {
            public ListenOptions? Browser { get; set; }
        }

        private static Uri ToUri(string scheme, ListenOptions listen)
        {
            var ep = listen.IPEndPoint ?? throw new InvalidOperationException("Kestrel did not report a bound endpoint.");
            if (ep.Port == 0) throw new InvalidOperationException("Kestrel did not report the bound port.");
            return new UriBuilder(scheme, ep.Address.ToString(), ep.Port, "/").Uri;
        }

        #endregion
    }

    /// <summary>Settings for <see cref="RemoteWebViewServer.StartAsync(RemoteWebViewServerOptions, CancellationToken)"/>.</summary>
    public sealed class RemoteWebViewServerOptions
    {
        /// <summary>Address to listen on. Defaults to 127.0.0.1.</summary>
        public IPAddress Address { get; set; } = IPAddress.Loopback;

        /// <summary>Port for browsers. 0 (the default) picks a free port; read it back from <see cref="EmbeddedRemoteWebViewServer.Port"/>.</summary>
        public int Port { get; set; }

        /// <summary>
        /// Use the ASP.NET Core development certificate instead of one the server makes. The server always serves HTTPS; by default
        /// (false, no <see cref="Certificate"/>) it makes its own self-signed certificate for <see cref="Address"/>, which only clients
        /// told its hash trust (<see cref="EmbeddedRemoteWebViewServer.CertificateHash"/>).
        /// </summary>
        public bool UseHttps { get; set; }

        /// <summary>Server certificate (with its private key). Overrides <see cref="UseHttps"/>.</summary>
        public X509Certificate2? Certificate { get; set; }

        /// <summary>Maximum number of RemoteWebView clients (CreateWebView calls) at once. Extra clients get 503.</summary>
        public int MaxClients { get; set; } = int.MaxValue;

        /// <summary>
        /// Origins allowed to frame pages from this server ("'self'" or absolute origins such as
        /// "https://app.example.com"). Empty means no frame-ancestors policy and no Origin check.
        /// </summary>
        public IReadOnlyList<string> FrameAncestors { get; set; } = [];

        /// <summary>
        /// With <see cref="FrameAncestors"/> set, also accept script calls with "Origin: null": pages framed in a sandboxed iframe
        /// without allow-same-origin, whose origin is opaque. Any sandboxed page on any site sends that origin, so only the client
        /// id in the URL and in each call ties such a request to a client. Defaults to false.
        /// </summary>
        public bool AllowOpaqueOrigin { get; set; }

        /// <summary>
        /// Who may open session pages. Null (the default): what the "Authorization:Provider" setting names, which is no
        /// sign-in unless set. Tests hand in a <see cref="FakeAuthorization"/>.
        /// </summary>
        public IRelayAuthorization? Authorization { get; set; }

        /// <summary>Logging setup for the embedded server's own logger factory. Default: no providers (silent).</summary>
        public Action<ILoggingBuilder>? ConfigureLogging { get; set; }

        /// <summary>Services registered before Startup, so a test can supply <c>IShopStripeClient</c> first.</summary>
        public Action<IServiceCollection>? ConfigureTestServices { get; set; }

        /// <summary>Extra configuration values, e.g. "RemoteFilesOptions:UseServerCache".</summary>
        public IDictionary<string, string?> Configuration { get; } = new Dictionary<string, string?>();

        internal void Validate()
        {
            ValidatePort(Port);
            ValidateMaxClients(MaxClients);
            if (!UseHttps && Certificate == null && !IPAddress.IsLoopback(Address))
                throw new InvalidOperationException($"The server's own certificate is only for a loopback address; {Address} needs UseHttps or a Certificate.");
            var invalidOrigin = FrameAncestors.FirstOrDefault(origin => origin != "'self'" && !Uri.IsWellFormedUriString(origin, UriKind.Absolute));
            if (invalidOrigin != null)
                throw new InvalidOperationException($"Invalid origin: {invalidOrigin}");
        }

        private static void ValidatePort(int port)
        {
            if (port is < 0 or > 65535)
                throw new ArgumentOutOfRangeException(nameof(port));
        }

        private static void ValidateMaxClients(int maxClients)
        {
            if (maxClients < 1)
                throw new ArgumentOutOfRangeException(nameof(maxClients));
        }
    }

    /// <summary>A RemoteWebViewService running inside this process.</summary>
    public sealed class EmbeddedRemoteWebViewServer : IAsyncDisposable, IDisposable
    {
        private readonly IHost host;
        private int stopped;

        internal EmbeddedRemoteWebViewServer(IHost host, Uri baseUri, X509Certificate2? certificate)
        {
            this.host = host;
            BaseUri = baseUri;
            CertificateHash = certificate?.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);
        }

        /// <summary>
        /// The one address for browsers and the native gRPC client, with the bound port, e.g. https://127.0.0.1:53817/. Use it as
        /// ServerUri on the RemoteBlazorWebView; the page for a client is BaseUri + "app/{id}".
        /// </summary>
        public Uri BaseUri { get; }

        /// <summary>
        /// SHA-256 of the server's certificate (hex, as X509Certificate2.GetCertHashString gives it), or null with the development
        /// certificate. The server's own certificate is self-signed: clients trust it by this hash, e.g.
        /// <c>TrustedServerCertificates.Add(server.CertificateHash)</c> in the RemoteWebView package, or a handler from
        /// <see cref="CreateHttpHandler"/>.
        /// </summary>
        public string? CertificateHash { get; }

        /// <summary>An HTTP handler that accepts this server's certificate (and certificates the system trusts).</summary>
        public System.Net.Http.SocketsHttpHandler CreateHttpHandler()
        {
            var expected = CertificateHash;
            return new System.Net.Http.SocketsHttpHandler
            {
                SslOptions =
                {
                    RemoteCertificateValidationCallback = (_, cert, _, errors) => errors == System.Net.Security.SslPolicyErrors.None
                        || (expected != null && cert != null
                            && string.Equals(cert.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256), expected, StringComparison.OrdinalIgnoreCase)),
                },
            };
        }

        /// <summary>The browser port actually bound (useful when 0 was requested).</summary>
        public int Port => BaseUri.Port;

        public IServiceProvider Services => host.Services;

        /// <summary>Completes when the server stops (StopAsync, Dispose, or the host's StopApplication).</summary>
        public Task WaitForShutdownAsync(CancellationToken cancellationToken = default) => host.WaitForShutdownAsync(cancellationToken);

        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref stopped, 1) != 0) return;
            await host.StopAsync(cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            try { await StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token).ConfigureAwait(false); }
            finally
            {
                if (host is IAsyncDisposable ad) await ad.DisposeAsync().ConfigureAwait(false);
                else host.Dispose();
            }
        }

        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public sealed class FrameAncestorsOptions(IReadOnlyList<string> origins)
    {
        public IReadOnlyList<string> Origins { get; } = origins;

        /// <summary>Accept "Origin: null" (see <see cref="RemoteWebViewServerOptions.AllowOpaqueOrigin"/>).</summary>
        public bool AllowOpaqueOrigin { get; init; }
    }

    internal sealed class EmbeddedHostLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

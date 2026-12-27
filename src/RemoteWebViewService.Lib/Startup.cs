
using Grpc.AspNetCore.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PeakSWC.RemoteWebView.Agents;
using PeakSWC.RemoteWebView.EndPoints;
using PeakSWC.RemoteWebView.Pages;
using PeakSWC.RemoteWebView.RemoteStaticFiles;
using PeakSWC.RemoteWebView.Services;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.RateLimiting;
using System.Threading.Tasks;

namespace PeakSWC.RemoteWebView
{
    public class RateLimitStats
    {
        private long _totalCount;
        private long _successCount;
        private long _rejectedCount;

        public void IncrementTotalCount() => Interlocked.Increment(ref _totalCount);
        public void IncrementSuccessCount() => Interlocked.Increment(ref _successCount);
        public void IncrementRejectedCount() => Interlocked.Increment(ref _rejectedCount);

        public (long Total, long Success, long Rejected) GetStats() =>
            (_totalCount, _successCount, _rejectedCount);
    }

    public class RateLimitMonitoringService(ILogger<RateLimitMonitoringService> logger, RateLimitStats stats) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var (total, success, rejected) = stats.GetStats();
                //_logger.LogInformation("Rate Limit Stats - Total: {Total}, Success: {Success}, Rejected: {Rejected}", total, success, rejected);
                logger.LogWarning("Rate Limit Stats - Total: {Total}, Success: {Success}, Rejected: {Rejected}", total, success, rejected);
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken).ConfigureAwait(false);
            }
        }
    }
    public class GrpcBaseUriResponse
    {
        [JsonPropertyName("grpcBaseUri")]
        public String GrpcBaseUri {  get; set; } = string.Empty;
    }
    public class StatusResponse
    {
        [JsonPropertyName("connected")]
        public bool Connected { get; set; }
    }
   
    public class Startup(IConfiguration configuration)
    {
        private async Task<bool> IsStaticFileRequest(HttpContext context, IFileProvider fileProvider)
        {
            var filePath = context.Request.Path.Value?.TrimStart('/');
            if (string.IsNullOrEmpty(filePath))
            {
                return false;
            }

            var fileInfo = await fileProvider.GetFileInfo(filePath).ConfigureAwait(false);
            return fileInfo != null && fileInfo.Exists && !fileInfo.IsDirectory;
        }

        private ConcurrentDictionary<string, TaskCompletionSource<ServiceState>> ServiceDictionary { get; } = new();
        private readonly ConcurrentDictionary<string, Channel<string>> serviceStateChannel = new();

        // Set by RemoteWebViewServer.StartAsync when the service runs inside another process.
        private bool Embedded => GetBool(configuration, RemoteWebViewServer.EmbeddedKey, false);

        // Read by hand, not with ConfigurationBinder: the relay is also published trimmed and native (AOT), where the binder's reflection is unavailable.
        private static bool GetBool(IConfiguration config, string key, bool fallback) =>
            bool.TryParse(config[key], out var value) ? value : fallback;

        public void ConfigureServices(IServiceCollection services)
        {
#if !DEBUG
            // Embedded: the host app chose the logging providers; don't clear them or add the Event Log.
            if (!Embedded)
            {
                services.AddLogging(lb =>
                {
                    lb.ClearProviders();
                    lb.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Warning);
                    // Agent registrations, launches and declines are logged at Information so they reach the console (Railway logs)
                    lb.AddFilter("PeakSWC.RemoteWebView.Agents", Microsoft.Extensions.Logging.LogLevel.Information);
                    // Session registrations, page requests and what the relay did with them (served, refresh, sent to the mirror),
                    // control transfers and restart requests: what's needed to tell which browser restarted an app.
                    lb.AddFilter("PeakSWC.RemoteWebView.RemoteWebViewService", Microsoft.Extensions.Logging.LogLevel.Information);
                    // EventLog is Windows-only; on Linux (containers) log to console instead
                    if (!System.OperatingSystem.IsWindows()) { lb.AddConsole(); lb.AddProvider(InMemoryEventLog.Provider); return; }
                    // Configure EventLog provider
                    lb.AddEventLog(eventLogSettings =>
                    {
                        eventLogSettings.SourceName = "RemoteWebViewService";
                        eventLogSettings.LogName = "Application";
                        eventLogSettings.Filter = (category, level) =>
                        {
                            return level >= Microsoft.Extensions.Logging.LogLevel.Warning;
                            //return level >= Microsoft.Extensions.Logging.LogLevel.Warning;
                        };
                    });
                });
            }
#endif
#if DEBUG
            if (!Embedded && !System.OperatingSystem.IsWindows())
            {
                services.AddLogging(lb => lb.AddProvider(InMemoryEventLog.Provider));
            }
#endif
            services.AddResponseCompression(options =>
            {
                options.MimeTypes = options.MimeTypes.Concat(["application/octet-stream", "application/wasm"]);
            });
#if RATELIMIT
            services.AddSingleton<RateLimitStats>();
            services.AddHostedService<RateLimitMonitoringService>();
            services.AddRateLimiter(options =>
            {
                options.AddPolicy("StaticFilesRateLimit", context =>
                {
                    if (IsStaticFileRequest(context, context.RequestServices.GetRequiredService<RemoteFileResolver>()))
                    {
                        return RateLimitPartition.GetConcurrencyLimiter(
                            partitionKey: "static_file_limiter",
                            factory: _ => new ConcurrencyLimiterOptions
                            {
                                PermitLimit = 100,
                                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                                QueueLimit = 1000
                            });
                    }
                    return RateLimitPartition.GetNoLimiter("no_limit");
                });

                options.OnRejected = async (context, token) =>
                {
                    context.HttpContext.Response.StatusCode = 429;
                    await context.HttpContext.Response.WriteAsync("Too many requests. Please try again later.", token).ConfigureAwait(false);

                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Startup>>();
                    logger.LogWarning("Rate limit exceeded for static file: {RequestPath}", context.HttpContext.Request.Path);

                    var stats = context.HttpContext.RequestServices.GetRequiredService<RateLimitStats>();
                    stats.IncrementRejectedCount();
                };

                options.RejectionStatusCode = 429;
            });
#endif
            // Who may open session pages: the provider an embedding host handed over, or the one the configuration names.
            var authorization = services.FirstOrDefault(d => d.ServiceType == typeof(IRelayAuthorization))?.ImplementationInstance as IRelayAuthorization;
            if (authorization == null)
            {
                authorization = RelayAuthorization.Resolve(configuration);
                services.AddSingleton(authorization);
            }
            // Shop Identity replaces these. Every other provider, including the native relay, allows every group and every agent.
            services.TryAddSingleton<IShopSessionPolicy, AllowAllShopSessionPolicy>();
            services.TryAddSingleton<IAgentTenantPolicy, AllowAllAgentTenantPolicy>();
            authorization.ConfigureServices(services, configuration);
            if (authorization.Enabled)
            {
                // Session pages: the app's own owner page without sign-in, otherwise a signed-in member of the session's group.
                services.AddAuthorization(options =>
                    options.AddPolicy(SessionAccessRequirement.PolicyName, policy => policy.AddRequirements(new SessionAccessRequirement())));
                services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, SessionAccessHandler>();
            }
            // Bind RemoteFilesOptions from configuration
            services.Configure<RemoteFilesOptions>(options =>
            {
                var section = configuration.GetSection("RemoteFilesOptions");
                if (section[nameof(RemoteFilesOptions.RootDirectory)] is { Length: > 0 } root) options.RootDirectory = root;
                options.UseServerCache = GetBool(section, nameof(RemoteFilesOptions.UseServerCache), options.UseServerCache);
                options.UseClientCache = GetBool(section, nameof(RemoteFilesOptions.UseClientCache), options.UseClientCache);
                options.CacheSettingsPath = RemoteFilesCacheSettingsStore.ResolvePathFromEnvironment(
                    section[nameof(RemoteFilesOptions.CacheSettingsPath)]);
                RemoteFilesCacheSettingsStore.ApplyPersisted(options);
            });

            // Register RemoteFilesOptions as a singleton for direct access if needed
            services.AddSingleton(resolver => resolver.GetRequiredService<IOptions<RemoteFilesOptions>>().Value);

            // Add memory cache
            services.AddMemoryCache();

            // Register ServerFileSyncManager as a singleton
            services.AddSingleton<ServerFileSyncManager>();

            services.AddSingleton(ServiceDictionary);
            services.AddSingleton(serviceStateChannel);
            services.AddSingleton<ShutdownService>();

            // Agents (AgentHub / AgentAdmin)
            services.AddSingleton(AgentOptions.FromConfiguration(configuration));
            services.AddSingleton(_ => new AgentRegistry(TimeProvider.System));
            if (!Embedded)
                services.AddHostedService<AgentRegistrySweeper>();

#if STATS
            services.AddSingleton<ServerStats>();
            services.AddSingleton<StatsInterceptor>();
#endif

            services.AddGrpc(options =>
            {
                options.ResponseCompressionLevel = CompressionLevel.Optimal;
                options.ResponseCompressionAlgorithm = "gzip";
#if STATS
                options.Interceptors.Add<StatsInterceptor>();
#endif
            });
            // Exception text goes back to gRPC callers only in Development. Elsewhere callers get the status code
            // and any message the service set on purpose (RpcException); details stay in the relay's own log.
            services.AddOptions<GrpcServiceOptions>()
                .Configure<IHostEnvironment>((options, env) => options.EnableDetailedErrors = env.IsDevelopment());
            if (!Embedded)
                services.AddHsts(options => options.MaxAge = TimeSpan.FromDays(365));
            services.AddTransient<RemoteFileResolver>();

            var allowedOrigins = ReadAllowedOrigins(configuration);
            services.AddCors(o =>
            {
                o.AddPolicy("CorsPolicy", builder =>
                {
                    if (allowedOrigins.Length > 0)
                        builder.WithOrigins(allowedOrigins);
                    else
                        builder.AllowAnyOrigin();
                    builder.AllowAnyHeader();
                    builder.AllowAnyMethod();
                    builder.WithExposedHeaders("Grpc-Status", "Grpc-Message", "Grpc-Encoding", "Grpc-Accept-Encoding", "X-Grpc-Web", "User-Agent");
                });
            });
        }

        private static string[] ReadAllowedOrigins(IConfiguration configuration)
        {
            var origins = new List<string>();
            var raw = configuration["Cors:AllowedOrigins"];
            if (!string.IsNullOrWhiteSpace(raw))
            {
                foreach (var part in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    origins.Add(part);
            }
            var section = configuration.GetSection("Cors:AllowedOrigins");
            origins.AddRange(section.GetChildren()
                .Select(child => child.Value)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!.Trim()));
            return origins.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            if (env.IsDevelopment())
            {
                app.UseDeveloperExceptionPage();
            }
            else if (!Embedded)
            {
                // Tells browsers to stay on HTTPS for this host. Only sent on HTTPS responses and never for
                // localhost, and off for the embedded loopback server, which may run plain HTTP.
                app.UseHsts();
            }
#if RATELIMIT
           

            app.Use(async (context, next) =>
            {
                var fileProvider = context.RequestServices.GetRequiredService<RemoteFileResolver>();
                var isStaticFile = IsStaticFileRequest(context, fileProvider);

                if (isStaticFile)
                {
                    var stats = context.RequestServices.GetRequiredService<RateLimitStats>();
                    stats.IncrementTotalCount();
                }

                await next().ConfigureAwait(false);

                if (isStaticFile && context.Response.StatusCode != 429)
                {
                    var stats = context.RequestServices.GetRequiredService<RateLimitStats>();
                    stats.IncrementSuccessCount();
                }
            });

            app.UseRateLimiter();
#endif
            // Off in container mode (TLS terminated by Kestrel on a single port) and for the embedded plain-HTTP loopback server.
            if (!RemoteWebViewServer.IsContainerMode && GetBool(configuration, RemoteWebViewServer.HttpsRedirectionKey, true))
                app.UseHttpsRedirection();

            app.UseResponseCompression();
            app.UseRouting();

            // Must be between UseRouting() and UseEndPoints()
            app.UseCors("CorsPolicy");

            app.UseCookiePolicy();
            var authorization = app.ApplicationServices.GetRequiredService<IRelayAuthorization>();
            authorization.Configure(app);
            app.UseWebSockets(new WebSocketOptions
            {
                KeepAliveInterval = TimeSpan.FromSeconds(15),
                KeepAliveTimeout = TimeSpan.FromSeconds(15)
            });
            app.UseGrpcWeb();
            app.UseBlazorFrameworkFiles();

            // Single-client embedded server: no client listing / file watcher (as on net9SplitNuget).
            bool adminServices = !Embedded || (app.ApplicationServices.GetService<MaxClientsOptions>()?.MaxClients ?? int.MaxValue) > 1;

            app.UseEndpoints(endpoints =>
            {
                if (adminServices)
                {
                    if (env.IsDevelopment() || GetBool(configuration, "FileWatcher:Enabled", false))
                        endpoints.MapGrpcService<FileWatcherService>().AllowAnonymous();
                    endpoints.MapGrpcService<ClientIPCService>().EnableGrpcWeb().AllowAnonymous().RequireCors("CorsPolicy");
                }
                endpoints.MapGrpcService<RemoteWebViewService>().AllowAnonymous();
                endpoints.MapGrpcService<BrowserIPCService>().EnableGrpcWeb().AllowAnonymous().RequireCors("CorsPolicy");
                // Callers are checked in AppMessageService (session group sign-in or the agent tenant policy), like the browser calls.
                endpoints.MapGrpcService<AppMessageService>().EnableGrpcWeb().AllowAnonymous().RequireCors("CorsPolicy");
                // Same gate as ClientIPCService: embedded hosts with MaxClients > 1 can exercise AgentHub and AgentAdmin.
                // The offline sweeper stays out of embedded hosts so unit tests do not run a background timer.
                if (adminServices)
                {
                    // Agents authenticate with their enrollment key (AGENT_ENROLLMENT_KEYS), checked in AgentHubService.Connect.
                    endpoints.MapGrpcService<AgentHubService>().AllowAnonymous();
                    // Same treatment as ClientIPCService, which the admin site also calls over gRPC-Web.
                    endpoints.MapGrpcService<AgentAdminService>().EnableGrpcWeb().AllowAnonymous().RequireCors("CorsPolicy");
                }

                endpoints.MapGet("/favicon.ico", Endpoints.Favicon()).AllowAnonymous();
                endpoints.MapGet("/voice/client.js", VoiceRoom.Script()).AllowAnonymous();
                endpoints.MapGet("/voice/{id:guid}/host", VoiceRoom.HostPage()).AllowAnonymous();
                endpoints.Map("/voice/{id:guid}/signal", VoiceRoom.Signal()).AllowAnonymous();
                endpoints.MapGet("/mirror/{id:guid}", Endpoints.Mirror()).RequireSessionAccess(authorization);
                endpoints.MapGet("/app/{id:guid}", Endpoints.Start()).RequireSessionAccess(authorization);

                // Refresh from home page i.e. https://localhost/9bfd9d43-0289-4a80-92d8-6e617729da12/
                endpoints.MapGet("/{id:guid}", Endpoints.StartOrRefresh()).RequireSessionAccess(authorization);

                // Refresh from nested page i.e.https://localhost/9bfd9d43-0289-4a80-92d8-6e617729da12/counter
                endpoints.MapGet("/{id:guid}/{unused:alpha}", Endpoints.StartOrRefresh()).RequireSessionAccess(authorization);
                // Open without sign-in: it says only whether an app has registered this id, and the agent that started the app
                // asks it (with no user to sign in) to learn when the app is up. Behind sign-in the agent got the sign-in page,
                // could not tell, and fell back to waiting a fixed 20 seconds on every launch.
                endpoints.MapGet("/status/{id:guid}", Endpoints.Status()).AllowAnonymous();
                endpoints.MapGet("/grpcbaseuri", Endpoints.GrpcBaseUri()).RequireSessionAccess(authorization);           
                endpoints.MapGet("/wait/{id:guid}", Endpoints.Wait()).RequireSessionAccess(authorization);
#if STATS
                endpoints.MapGet("/stats", Endpoints.Stats()).RequireSessionAccess(authorization);
                endpoints.MapGet("/stats/reset", Endpoints.ResetStats()).RequireSessionAccess(authorization);
#endif
                if (authorization is IRelayEndpointExtension extension)
                    extension.MapEndpoints(endpoints);

                endpoints.MapGet("/health", Endpoints.Health());
                endpoints.MapGet("/", Endpoints.Contact());
                endpoints.MapFallbackToFile("index.html");
            });
            app.UseRemoteFiles();
        }

   
    }
}

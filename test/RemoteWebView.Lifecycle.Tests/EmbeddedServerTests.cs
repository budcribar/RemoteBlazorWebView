extern alias client;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PeakSWC.RemoteWebView;
using Client = client::PeakSWC.RemoteWebView;

namespace RemoteWebView.Lifecycle.Tests;

[CollectionDefinition("EmbeddedServerEnv", DisableParallelization = true)]
public sealed class EmbeddedServerEnvCollection;

/// <summary>RemoteWebViewServer.StartAsync: the relay hosted inside the calling process.</summary>
[Collection("EmbeddedServerEnv")]
public class EmbeddedServerTests
{
    [Fact]
    public async Task StartAsync_on_port_zero_binds_a_free_loopback_port_over_https_with_its_own_certificate()
    {
        await using var server = await RemoteWebViewServer.StartAsync();

        Assert.True(server.Port > 0);
        Assert.Equal("https", server.BaseUri.Scheme);
        Assert.True(IPAddress.IsLoopback(IPAddress.Parse(server.BaseUri.Host)));
        Assert.Matches("^[0-9A-F]{64}$", server.CertificateHash);

        // Nothing trusts the server's own certificate by default.
        using (var untrusting = new HttpClient { BaseAddress = server.BaseUri })
            await Assert.ThrowsAsync<HttpRequestException>(() => untrusting.GetAsync("health"));

        var handler = server.CreateHttpHandler();
        handler.AllowAutoRedirect = false;
        using var http = new HttpClient(handler) { BaseAddress = server.BaseUri };
        var health = await http.GetAsync("health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        var contact = await http.GetAsync("");
        Assert.Equal(HttpStatusCode.OK, contact.StatusCode);
        Assert.StartsWith("text/html", contact.Content.Headers.ContentType?.ToString());
    }

    [Fact]
    public async Task Each_start_makes_a_new_certificate()
    {
        await using var a = await RemoteWebViewServer.StartAsync();
        await using var b = await RemoteWebViewServer.StartAsync();
        Assert.NotEqual(a.CertificateHash, b.CertificateHash);

        // A handler pinned to one server's certificate refuses the other's.
        using var http = new HttpClient(a.CreateHttpHandler()) { BaseAddress = b.BaseUri };
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("health"));
    }

    [Fact]
    public async Task Native_grpc_client_reaches_the_server_on_the_same_url_when_it_trusts_the_certificate()
    {
        await using var server = await RemoteWebViewServer.StartAsync();

        // The handler RemoteWebView.Client() uses: TrustedServerCertificates decides, against the one https:// address (HTTP/2 by ALPN).
        Client.TrustedServerCertificates.Add(server.CertificateHash);
        try
        {
            using var channel = GrpcChannel.ForAddress(server.BaseUri, new GrpcChannelOptions
            {
                HttpHandler = new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = Client.TrustedServerCertificates.Validate } },
            });
            var ipc = new Client.WebViewIPC.WebViewIPCClient(channel);
            var ids = await ipc.GetIdsAsync(new Google.Protobuf.WellKnownTypes.Empty(), deadline: DateTime.UtcNow.AddSeconds(10));
            Assert.Empty(ids.Responses);
        }
        finally { Client.TrustedServerCertificates.Remove(server.CertificateHash); }

        // Once it no longer trusts it, the call fails at the TLS handshake.
        using var refused = GrpcChannel.ForAddress(server.BaseUri, new GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = Client.TrustedServerCertificates.Validate } },
        });
        var ex = await Assert.ThrowsAsync<RpcException>(async () =>
            await new Client.WebViewIPC.WebViewIPCClient(refused).GetIdsAsync(new Google.Protobuf.WellKnownTypes.Empty(), deadline: DateTime.UtcNow.AddSeconds(10)));
        Assert.IsType<System.Security.Authentication.AuthenticationException>(Inner(ex.Status.DebugException));
    }

    private static Exception? Inner(Exception? ex)
    {
        while (ex is { InnerException: { } inner } && ex is not System.Security.Authentication.AuthenticationException) ex = inner;
        return ex;
    }

    [Fact]
    public async Task Two_servers_run_side_by_side_and_StopAsync_releases_the_port()
    {
        var a = await RemoteWebViewServer.StartAsync();
        try
        {
            await using var b = await RemoteWebViewServer.StartAsync();
            Assert.NotEqual(a.Port, b.Port);

            int port = a.Port;
            await a.StopAsync();
            await a.DisposeAsync();
            await a.StopAsync(); // idempotent

            await WaitForPortReleaseAsync(port);

            using var http = new HttpClient(b.CreateHttpHandler()) { BaseAddress = b.BaseUri };
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("health")).StatusCode);
        }
        finally
        {
            await a.StopAsync();
            await a.DisposeAsync();
        }
    }

    private static async Task WaitForPortReleaseAsync(int port)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        SocketException? lastBindError = null;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();

                using var tcp = new TcpClient();
                await Assert.ThrowsAnyAsync<SocketException>(() => tcp.ConnectAsync(IPAddress.Loopback, port));
                return;
            }
            catch (SocketException ex)
            {
                lastBindError = ex;
                await Task.Delay(25);
            }
        }

        throw new InvalidOperationException($"Port {port} was not released after StopAsync.", lastBindError);
    }

    [Fact]
    public async Task WaitForShutdownAsync_completes_after_StopAsync()
    {
        await using var server = await RemoteWebViewServer.StartAsync();
        var wait = server.WaitForShutdownAsync();
        Assert.False(wait.IsCompleted);
        await server.StopAsync();
        await wait.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task The_servers_own_certificate_is_refused_off_loopback()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RemoteWebViewServer.StartAsync(new RemoteWebViewServerOptions { Address = IPAddress.Any }));
    }

    [Fact]
    public async Task Invalid_frame_ancestor_is_refused()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RemoteWebViewServer.StartAsync(frameAncestors: ["not a uri"]));
    }

    [Fact]
    public async Task MaxClients_rejects_a_new_CreateWebView_but_not_browser_requests()
    {
        await using var server = await RemoteWebViewServer.StartAsync(maxNumClients: 1);

        // One connected client.
        var clients = server.Services.GetRequiredService<ConcurrentDictionary<string, TaskCompletionSource<ServiceState>>>();
        var id = Guid.NewGuid().ToString();
        var tcs = new TaskCompletionSource<ServiceState>();
        tcs.SetResult(new ServiceState(NullLogger<PeakSWC.RemoteWebView.RemoteWebViewService>.Instance, false) { Id = id, Markup = "", Group = "test" });
        clients[id] = tcs;

        using var channel = GrpcChannel.ForAddress(server.BaseUri, new GrpcChannelOptions { HttpHandler = server.CreateHttpHandler() });
        var ipc = new Client.WebViewIPC.WebViewIPCClient(channel);
        using var call = ipc.CreateWebView(new Client.CreateWebViewRequest { Id = Guid.NewGuid().ToString(), HtmlHostPath = "wwwroot/index.html", Markup = "", Group = "test" });
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext());
        Assert.Equal(StatusCode.Unavailable, ex.StatusCode);

        // Other traffic is unaffected.
        using var http = new HttpClient(server.CreateHttpHandler()) { BaseAddress = server.BaseUri };
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"status/{id}")).StatusCode);
    }

    [Fact]
    public async Task FrameAncestors_sets_csp_on_html_and_checks_cross_origin_callers()
    {
        await using var server = await RemoteWebViewServer.StartAsync(frameAncestors: ["'self'", "https://host.example"]);
        using var http = new HttpClient(server.CreateHttpHandler()) { BaseAddress = server.BaseUri };

        var page = await http.GetAsync("");
        Assert.Equal("frame-ancestors 'self' https://host.example", string.Join(",", page.Headers.GetValues("Content-Security-Policy")));

        async Task<HttpStatusCode> WithOrigin(string origin)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "health");
            req.Headers.Add("Origin", origin);
            return (await http.SendAsync(req)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await WithOrigin($"https://{server.BaseUri.Authority}")); // same origin
        Assert.Equal(HttpStatusCode.OK, await WithOrigin("https://host.example"));
        Assert.Equal(HttpStatusCode.Forbidden, await WithOrigin("https://evil.example"));
        Assert.Equal(HttpStatusCode.Forbidden, await WithOrigin("null")); // opaque origin: off by default
    }

    [Fact]
    public async Task AllowOpaqueOrigin_accepts_origin_null_and_keeps_the_other_checks()
    {
        await using var server = await RemoteWebViewServer.StartAsync(new RemoteWebViewServerOptions
        {
            FrameAncestors = ["https://host.example"],
            AllowOpaqueOrigin = true,
        });
        using var http = new HttpClient(server.CreateHttpHandler()) { BaseAddress = server.BaseUri };

        async Task<HttpStatusCode> WithOrigin(string origin)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "health");
            req.Headers.Add("Origin", origin);
            return (await http.SendAsync(req)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await WithOrigin("null"));
        Assert.Equal(HttpStatusCode.OK, await WithOrigin("https://host.example"));
        Assert.Equal(HttpStatusCode.Forbidden, await WithOrigin("https://evil.example"));
        var page = await http.GetAsync("");
        Assert.Equal("frame-ancestors https://host.example", string.Join(",", page.Headers.GetValues("Content-Security-Policy")));
    }

    [Fact]
    public async Task Embedded_server_does_not_expose_agent_services()
    {
        // MaxClients == 1 is the single-client embedded host: AgentHub stays unmapped. MaxClients > 1 maps it.
        await using var server = await RemoteWebViewServer.StartAsync(new RemoteWebViewServerOptions { MaxClients = 1 });
        using var http = new HttpClient(server.CreateHttpHandler()) { BaseAddress = server.BaseUri };
        using var req = new HttpRequestMessage(HttpMethod.Post, "rwvagent.AgentHub/Connect")
        {
            Content = new ByteArrayContent([]),
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        req.Content.Headers.ContentType = new("application/grpc");
        var resp = await http.SendAsync(req);
        await resp.Content.ReadAsByteArrayAsync(); // trailers arrive after the body
        // Unmapped gRPC methods are answered by the gRPC "unimplemented" handler, not the agent hub.
        var status = resp.Headers.TryGetValues("grpc-status", out var v) ? v.First() : resp.TrailingHeaders.TryGetValues("grpc-status", out var t) ? t.First() : null;
        Assert.Equal(((int)StatusCode.Unimplemented).ToString(), status);
    }
}

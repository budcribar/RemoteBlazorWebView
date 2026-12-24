extern alias client;

using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Microsoft.Web.WebView2.Core;
using PeakSWC.RemoteWebView;
using Client = client::PeakSWC.RemoteWebView;

namespace RemoteWebView.Lifecycle.Tests;

/// <summary>
/// A shared session whose app deferred its local WebView2 has no owner page, and /mirror waits for that page. The relay tells
/// the app that a browser is waiting (FireLocalPageNeeded) so the app can open its page and let the browser in.
/// </summary>
public sealed class DeferredMirrorTests
{
    static DeferredMirrorTests() => AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);

    [Fact]
    public async Task Mirror_opens_once_a_deferred_app_hears_that_a_browser_is_waiting()
    {
        await using var server = await RemoteWebViewServer.StartAsync(new RemoteWebViewServerOptions());
        Client.TrustedServerCertificates.Add(server.CertificateHash);
        try
        {
            using var http = new HttpClient(server.CreateHttpHandler()) { BaseAddress = server.BaseUri };
            await MirrorOpensAsync(http);
        }
        finally
        {
            Client.TrustedServerCertificates.Remove(server.CertificateHash);
        }
    }

    /// <summary>The same through the Rust relay. Opt-in, see <see cref="RustRelayAppMessageTests"/>.</summary>
    [Fact]
    public async Task Rust_relay_mirror_opens_once_a_deferred_app_hears_that_a_browser_is_waiting()
    {
        var url = Environment.GetEnvironmentVariable("RBW_RUST_RELAY_URL");
        if (string.IsNullOrEmpty(url)) return;
        // The relay's plain-text port speaks HTTP/2 only to gRPC and HTTP/1.1 to browsers.
        using var http = new HttpClient { BaseAddress = new Uri(url) };
        await MirrorOpensAsync(http);
    }

    private static async Task MirrorOpensAsync(HttpClient http)
    {
        http.DefaultRequestVersion = http.BaseAddress!.Scheme == "https" ? HttpVersion.Version20 : HttpVersion.Version11;
        http.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrHigher;
        var view = new SharedAppView(http.BaseAddress);
        var remote = new Client.RemoteWebView(view, "wwwroot/index.html", new InlineDispatcher(), new OnePageFiles(), NullLogger.Instance);
        try
        {
            await Task.Run(remote.Initialize).WaitAsync(TimeSpan.FromSeconds(30));
            // What the control does once its WebView2 has started: load the queued owner page.
            view.OpenOwnerPage = () => http.GetAsync($"app/{view.Id}?role=owner&key={view.OwnerKey}");
            Assert.Equal(0, view.LocalPageRequests);

            using var mirror = await http.GetAsync($"mirror/{view.Id}");

            Assert.Equal(HttpStatusCode.OK, mirror.StatusCode);
            Assert.Contains("APP PAGE", await mirror.Content.ReadAsStringAsync());
            Assert.Equal(1, view.LocalPageRequests);

            // The page is open now, so a second viewer has nothing to wait for.
            using var second = await http.GetAsync($"mirror/{view.Id}");
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            Assert.Equal(1, view.LocalPageRequests);
        }
        finally
        {
            try { await remote.DisposeAsyncCore(); } catch (Exception) { }
        }
    }

    private sealed class InlineDispatcher : Dispatcher
    {
        public override bool CheckAccess() => true;
        public override Task InvokeAsync(Action workItem) { workItem(); return Task.CompletedTask; }
        public override Task InvokeAsync(Func<Task> workItem) => workItem();
        public override Task<TResult> InvokeAsync<TResult>(Func<TResult> workItem) => Task.FromResult(workItem());
        public override Task<TResult> InvokeAsync<TResult>(Func<Task<TResult>> workItem) => workItem();
    }

    private sealed class OnePageFiles : IFileProvider
    {
        public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;
        public IFileInfo GetFileInfo(string subpath) => new Page();
        public IChangeToken Watch(string filter) => NullChangeToken.Singleton;

        private sealed class Page : IFileInfo
        {
            private static readonly byte[] Html = "<html><body>APP PAGE</body></html>"u8.ToArray();
            public bool Exists => true;
            public long Length => Html.Length;
            public string? PhysicalPath => null;
            public string Name => "index.html";
            public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
            public bool IsDirectory => false;
            public Stream CreateReadStream() => new MemoryStream(Html);
        }
    }

    private sealed class SharedAppView(Uri serverUri) : Client.IBlazorWebView
    {
        private int _localPageRequests;

        public Func<Task>? OpenOwnerPage { get; set; }
        public int LocalPageRequests => Volatile.Read(ref _localPageRequests);

        public event EventHandler<Client.ConnectedEventArgs>? Connected;
        public event EventHandler<Client.DisconnectedEventArgs>? Disconnected;
        public event EventHandler<Client.RefreshedEventArgs>? Refreshed;
        public event EventHandler<Client.ReadyToConnectEventArgs>? ReadyToConnect;

        public Uri? ServerUri { get; set; } = serverUri;
        public string Group { get; set; } = "";
        public Guid Id { get; set; } = Guid.NewGuid();
        public bool EnableMirrors { get; set; } = true;
        public string OwnerKey { get; set; } = Guid.NewGuid().ToString("N");
        public uint PingIntervalSeconds { get; set; } = 60;
        public string Markup { get; set; } = "";
        public Func<Client.BlazorWebViewStaticContentRequest, string?>? StaticContentCacheControlProvider { get; set; }
        public CoreWebView2CookieManager CookieManager => null!;

        public void Restart() { }
        public void NavigateToString(string htmlContent) { }
        public Task WaitForInitializationComplete() => Task.CompletedTask;
        public void FireLocalPageNeeded()
        {
            Interlocked.Increment(ref _localPageRequests);
            _ = OpenOwnerPage?.Invoke();
        }
        public void FireConnected(Client.ConnectedEventArgs args) => Connected?.Invoke(this, args);
        public void FireDisconnected(Client.DisconnectedEventArgs args) => Disconnected?.Invoke(this, args);
        public void FireRefreshed(Client.RefreshedEventArgs args) => Refreshed?.Invoke(this, args);
        public void FireReadyToConnect(Client.ReadyToConnectEventArgs args) => ReadyToConnect?.Invoke(this, args);
    }
}

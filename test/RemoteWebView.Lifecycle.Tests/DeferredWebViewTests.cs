extern alias client;

using System.Collections.Concurrent;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Web.WebView2.Core;
using PeakSWC.RemoteWebView;
using Client = client::PeakSWC.RemoteWebView;

namespace RemoteWebView.Lifecycle.Tests;

/// <summary>
/// Verifies that a remote session running with deferred local WebView2 (where CookieManager is null because CoreWebView2
/// has not been created yet) still handles remote browser connections with cookies cleanly without throwing.
/// </summary>
public sealed class DeferredWebViewTests
{
    static DeferredWebViewTests()
    {
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
    }

    [Fact]
    public async Task Remote_connected_event_with_cookies_succeeds_when_local_CookieManager_is_null()
    {
        await using var server = await RemoteWebViewServer.StartAsync(new RemoteWebViewServerOptions());
        Client.TrustedServerCertificates.Add(server.CertificateHash);
        try
        {
            var view = new DeferredAppView(Guid.NewGuid(), server.BaseUri);
            var remote = new Client.RemoteWebView(view, "wwwroot/index.html", new InlineDispatcher(), new NullFileProvider(), NullLogger.Instance);
            try
            {
                await Task.Run(remote.Initialize).WaitAsync(TimeSpan.FromSeconds(30));

                var states = server.Services.GetRequiredService<ConcurrentDictionary<string, TaskCompletionSource<ServiceState>>>();
                var state = await states[view.Id.ToString()].Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Simulate a remote browser connecting with cookies while local WebView2 is still deferred (CookieManager == null).
                await state.IPC.ReceiveMessage(new WebMessageResponse
                {
                    Response = "connected:127.0.0.1|tech@example.com",
                    Cookies = """{"session":"abc123"}""",
                });

                var connected = await view.ConnectedTask.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(view.Id, connected.Id);
                Assert.Equal("tech@example.com", connected.User);
                Assert.False(view.DisconnectedFired);
            }
            finally
            {
                try { await remote.DisposeAsyncCore(); } catch { }
            }
        }
        finally
        {
            Client.TrustedServerCertificates.Remove(server.CertificateHash);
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

    private sealed class DeferredAppView(Guid id, Uri serverUri) : Client.IBlazorWebView
    {
        private readonly TaskCompletionSource<Client.ConnectedEventArgs> _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disconnected;

        public Task<Client.ConnectedEventArgs> ConnectedTask => _connected.Task;
        public bool DisconnectedFired => Volatile.Read(ref _disconnected) != 0;
        public Client.AppMessageHandlers? AppMessages { get; } = new();

        public event EventHandler<Client.ConnectedEventArgs>? Connected;
        public event EventHandler<Client.DisconnectedEventArgs>? Disconnected;
        public event EventHandler<Client.RefreshedEventArgs>? Refreshed;
        public event EventHandler<Client.ReadyToConnectEventArgs>? ReadyToConnect;

        public Uri? ServerUri { get; set; } = serverUri;
        public string Group { get; set; } = "";
        public Guid Id { get; set; } = id;
        public bool EnableMirrors { get; set; }
        public uint PingIntervalSeconds { get; set; } = 60;
        public string Markup { get; set; } = "";
        public Func<Client.BlazorWebViewStaticContentRequest, string?>? StaticContentCacheControlProvider { get; set; }
        public CoreWebView2CookieManager CookieManager => null!;

        public void Restart() { }
        public void NavigateToString(string htmlContent) { }
        public Task WaitForInitializationComplete() => Task.CompletedTask;
        public void FireConnected(Client.ConnectedEventArgs args)
        {
            _connected.TrySetResult(args);
            Connected?.Invoke(this, args);
        }
        public void FireDisconnected(Client.DisconnectedEventArgs args)
        {
            Interlocked.Exchange(ref _disconnected, 1);
            Disconnected?.Invoke(this, args);
        }
        public void FireRefreshed(Client.RefreshedEventArgs args) => Refreshed?.Invoke(this, args);
        public void FireReadyToConnect(Client.ReadyToConnectEventArgs args) => ReadyToConnect?.Invoke(this, args);
    }
}

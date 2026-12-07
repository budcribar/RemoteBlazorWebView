extern alias client;

using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Web.WebView2.Core;
using Client = client::PeakSWC.RemoteWebView;

namespace RemoteWebView.Lifecycle.Tests;

/// <summary>
/// App messages through the Rust relay (rust/remote-webview-server, the one Railway runs). Opt-in: start the relay
/// (REMOTEWEBVIEW_HTTP_ADDR=127.0.0.1:5181 target/release/remote-webview-server) and set RBW_RUST_RELAY_URL=http://127.0.0.1:5181.
/// Without the variable the test does nothing.
/// </summary>
public class RustRelayAppMessageTests
{
    static RustRelayAppMessageTests() => AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);

    [Fact]
    public async Task Rust_relay_round_trips_an_app_message()
    {
        var url = Environment.GetEnvironmentVariable("RBW_RUST_RELAY_URL");
        if (string.IsNullOrEmpty(url)) return;
        var view = new View(Guid.NewGuid(), new Uri(url));
        view.AppMessages.Handle("echo@1", (payload, ctx) => Task.FromResult("{\"got\":" + payload + ",\"caller\":\"" + ctx.Caller + "\"}"));
        var remote = new Client.RemoteWebView(view, "wwwroot/index.html", new Inline(), new NullFileProvider(), NullLogger.Instance);
        var started = Task.Run(remote.Initialize);
        await started.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(500);
        using var channel = GrpcChannel.ForAddress(url);
        var caller = new Client.AppMessageIPC.AppMessageIPCClient(channel);
        var ok = await caller.SendAsync(new Client.AppMessageRequest { Id = view.Id.ToString(), Name = "echo@1", Payload = "{\"a\":1}" });
        Assert.True(ok.Ok, ok.Error + " " + ok.Message);
        Assert.Equal("{\"got\":{\"a\":1},\"caller\":\"\"}", ok.Payload);
        var unknown = await caller.SendAsync(new Client.AppMessageRequest { Id = view.Id.ToString(), Name = "nope@1" });
        Assert.Equal("unknown_command", unknown.Error);
        var missing = await caller.SendAsync(new Client.AppMessageRequest { Id = Guid.NewGuid().ToString(), Name = "echo@1" });
        Assert.Equal("not_found", missing.Error);
        var again = await caller.SendAsync(new Client.AppMessageRequest { Id = view.Id.ToString(), Name = "echo@1", Payload = "2" });
        Assert.True(again.Ok, again.Message);
        try { await remote.DisposeAsyncCore(); } catch (Exception) { }
    }

    private sealed class Inline : Microsoft.AspNetCore.Components.Dispatcher
    {
        public override bool CheckAccess() => true;
        public override Task InvokeAsync(Action workItem) { workItem(); return Task.CompletedTask; }
        public override Task InvokeAsync(Func<Task> workItem) => workItem();
        public override Task<TResult> InvokeAsync<TResult>(Func<TResult> workItem) => Task.FromResult(workItem());
        public override Task<TResult> InvokeAsync<TResult>(Func<Task<TResult>> workItem) => workItem();
    }

    private sealed class View(Guid id, Uri serverUri) : Client.IBlazorWebView
    {
        public Client.AppMessageHandlers AppMessages { get; } = new();
        Client.AppMessageHandlers? Client.IBlazorWebView.AppMessages => AppMessages;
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
        public CoreWebView2CookieManager CookieManager => throw new NotSupportedException();
        public void Restart() { }
        public void NavigateToString(string htmlContent) { }
        public Task WaitForInitializationComplete() => Task.CompletedTask;
        public void FireConnected(Client.ConnectedEventArgs args) => Connected?.Invoke(this, args);
        public void FireDisconnected(Client.DisconnectedEventArgs args) => Disconnected?.Invoke(this, args);
        public void FireRefreshed(Client.RefreshedEventArgs args) => Refreshed?.Invoke(this, args);
        public void FireReadyToConnect(Client.ReadyToConnectEventArgs args) => ReadyToConnect?.Invoke(this, args);
    }
}

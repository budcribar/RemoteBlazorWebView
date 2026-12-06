extern alias client;

using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Web.WebView2.Core;
using PeakSWC.RemoteWebView;
using Client = client::PeakSWC.RemoteWebView;

namespace RemoteWebView.Lifecycle.Tests;

public sealed record EchoRequest(string Text);
public sealed record EchoReply(string Text, string Caller);

[JsonSerializable(typeof(EchoRequest))]
[JsonSerializable(typeof(EchoReply))]
internal sealed partial class AppMessageTestJson : JsonSerializerContext;

/// <summary>
/// App messages end to end: a real embedded relay, a real RemoteWebView app connected to it, and a caller using the
/// generated AppMessageIPC client. Nothing here is faked except the window.
/// </summary>
public class AppMessageTests
{
    static AppMessageTests()
    {
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
    }

    [Fact]
    public async Task A_typed_handler_answers_through_the_relay()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Handlers.Handle("echo@1",
            (EchoRequest? request, Client.AppMessageContext context) => Task.FromResult(new EchoReply(request!.Text.ToUpperInvariant(), context.Caller)),
            AppMessageTestJson.Default.EchoRequest, AppMessageTestJson.Default.EchoReply);

        var reply = await fixture.SendAsync("echo@1", """{"Text":"run all"}""");

        Assert.True(reply.Ok, reply.Message);
        Assert.Equal("""{"Text":"RUN ALL","Caller":""}""", reply.Payload);
    }

    [Fact]
    public async Task An_unknown_name_answers_unknown_command_and_the_session_carries_on()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Handlers.Handle("ping@1", (_, _) => Task.FromResult("\"pong\""));

        var unknown = await fixture.SendAsync("nothing.here@1", "");
        Assert.False(unknown.Ok);
        Assert.Equal("unknown_command", unknown.Error);

        var ping = await fixture.SendAsync("ping@1", "");
        Assert.True(ping.Ok, ping.Message);
        Assert.Equal("\"pong\"", ping.Payload);
    }

    [Fact]
    public async Task An_app_without_handlers_answers_unknown_command()
    {
        await using var fixture = await Fixture.StartAsync(withHandlers: false);

        var reply = await fixture.SendAsync("ping@1", "");

        Assert.False(reply.Ok);
        Assert.Equal("unknown_command", reply.Error);
    }

    [Fact]
    public async Task Handler_failures_come_back_as_error_codes()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Handlers.Handle("broken@1", (_, _) => throw new InvalidOperationException("disk on fire"));
        fixture.Handlers.Handle("busy@1", (_, _) => throw new Client.AppMessageException("busy", "A run is already going."));
        fixture.Handlers.Handle("echo@1",
            (EchoRequest? request, Client.AppMessageContext context) => Task.FromResult(new EchoReply(request!.Text, context.Caller)),
            AppMessageTestJson.Default.EchoRequest, AppMessageTestJson.Default.EchoReply);

        var broken = await fixture.SendAsync("broken@1", "");
        Assert.Equal(("handler_failed", "disk on fire"), (broken.Error, broken.Message));

        var busy = await fixture.SendAsync("busy@1", "");
        Assert.Equal(("busy", "A run is already going."), (busy.Error, busy.Message));

        var bad = await fixture.SendAsync("echo@1", "{not json");
        Assert.Equal("invalid_argument", bad.Error);
    }

    [Fact]
    public async Task A_slow_handler_times_out_and_its_late_answer_is_dropped()
    {
        await using var fixture = await Fixture.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Handlers.Handle("slow@1", async (_, _) => { await release.Task; return "\"late\""; });
        fixture.Handlers.Handle("ping@1", (_, _) => Task.FromResult("\"pong\""));

        var slow = await fixture.SendAsync("slow@1", "", timeoutMs: 300);
        Assert.Equal("timeout", slow.Error);

        release.SetResult();
        var state = await fixture.StateAsync();
        await WaitUntilAsync(() => state.AppMessages.Count == 0);

        var ping = await fixture.SendAsync("ping@1", "");
        Assert.True(ping.Ok, ping.Message);
    }

    [Fact]
    public async Task Waiting_callers_hear_app_disconnected_when_the_app_goes()
    {
        await using var fixture = await Fixture.StartAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Handlers.Handle("hang@1", async (_, context) => { started.SetResult(); await Task.Delay(Timeout.Infinite, context.Cancelled); return ""; });

        var call = fixture.SendAsync("hang@1", "", timeoutMs: 60_000);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await fixture.Remote.DisposeAsyncCore();

        var reply = await call.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal("app_disconnected", reply.Error);
    }

    [Fact]
    public async Task A_message_name_the_app_does_not_know_no_longer_drops_the_session()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Handlers.Handle("ping@1", (_, _) => Task.FromResult("\"pong\""));
        var state = await fixture.StateAsync();

        await state.IPC.WriteToClientAsync(new WebMessageResponse { Response = "somethingNewer:{}" });

        var ping = await fixture.SendAsync("ping@1", "");
        Assert.True(ping.Ok, ping.Message);
        Assert.False(fixture.View.DisconnectedFired);
    }

    [Fact]
    public async Task Bad_requests_are_refused_by_the_relay()
    {
        await using var fixture = await Fixture.StartAsync();

        Assert.Equal("not_found", (await fixture.SendAsync("ping@1", "", id: Guid.NewGuid().ToString())).Error);
        Assert.Equal("invalid_argument", (await fixture.SendAsync("has space@1", "")).Error);
        Assert.Equal("invalid_argument", (await fixture.SendAsync("", "")).Error);
        Assert.Equal("too_large", (await fixture.SendAsync("ping@1", new string('x', 1024 * 1024 + 1))).Error);
    }

    [Fact]
    public void Handler_names_are_checked_when_registered()
    {
        var handlers = new Client.AppMessageHandlers();
        Assert.Throws<ArgumentException>(() => handlers.Handle("two words", (_, _) => Task.FromResult("")));
        Assert.Throws<ArgumentException>(() => handlers.Handle("", (_, _) => Task.FromResult("")));
        handlers.Handle("checks.run@1", (_, _) => Task.FromResult(""));
        Assert.Contains("checks.run@1", handlers.Names);
        Assert.True(handlers.Remove("checks.run@1"));
    }

    [Fact]
    public async Task With_sign_in_only_members_of_the_session_group_may_send()
    {
        await using var fixture = await Fixture.StartAsync(authorization: new FakeAuthorization(), group: "bench");
        fixture.Handlers.Handle("echo@1",
            (EchoRequest? request, Client.AppMessageContext context) => Task.FromResult(new EchoReply(request!.Text, context.Caller)),
            AppMessageTestJson.Default.EchoRequest, AppMessageTestJson.Default.EchoReply);

        var anonymous = await fixture.SendAsync("echo@1", """{"Text":"hi"}""");
        Assert.Equal("not_allowed", anonymous.Error);

        var outsider = await fixture.SendAsync("echo@1", """{"Text":"hi"}""", user: FakeAuthorization.User("Sam", "other"));
        Assert.Equal("not_allowed", outsider.Error);

        var member = await fixture.SendAsync("echo@1", """{"Text":"hi"}""", user: FakeAuthorization.User("Pat Lee", "bench"));
        Assert.True(member.Ok, member.Message);
        Assert.Equal("""{"Text":"hi","Caller":"Pat Lee"}""", member.Payload);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not met.");
            await Task.Delay(20);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly EmbeddedRemoteWebViewServer _server;
        private readonly GrpcChannel _channel;

        private Fixture(EmbeddedRemoteWebViewServer server, AppView view, Client.RemoteWebView remote)
        {
            _server = server;
            View = view;
            Remote = remote;
            _channel = GrpcChannel.ForAddress(server.BaseUri, new GrpcChannelOptions { HttpHandler = server.CreateHttpHandler() });
        }

        public AppView View { get; }
        public Client.RemoteWebView Remote { get; }
        public Client.AppMessageHandlers Handlers => View.AppMessages!;

        public static async Task<Fixture> StartAsync(IRelayAuthorization? authorization = null, string group = "", bool withHandlers = true)
        {
            var server = await RemoteWebViewServer.StartAsync(new RemoteWebViewServerOptions { Authorization = authorization });
            Client.TrustedServerCertificates.Add(server.CertificateHash);
            var view = new AppView(Guid.NewGuid(), server.BaseUri, group, withHandlers);
            var remote = new Client.RemoteWebView(view, "wwwroot/index.html", new InlineDispatcher(), new NullFileProvider(), NullLogger.Instance);
            var started = Task.Run(remote.Initialize);
            if (await Task.WhenAny(started, Task.Delay(TimeSpan.FromSeconds(30))) != started)
                throw new TimeoutException("The app did not finish CreateWebView.");
            await started;
            return new Fixture(server, view, remote);
        }

        public async Task<ServiceState> StateAsync()
        {
            var states = _server.Services.GetRequiredService<ConcurrentDictionary<string, TaskCompletionSource<ServiceState>>>();
            return await states[View.Id.ToString()].Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task<Client.AppMessageReply> SendAsync(string name, string payload, uint timeoutMs = 0, string? id = null, string? user = null)
        {
            var caller = new Client.AppMessageIPC.AppMessageIPCClient(_channel);
            var headers = new Metadata();
            if (user != null) headers.Add(FakeAuthorization.Header, user);
            return await caller.SendAsync(new Client.AppMessageRequest { Id = id ?? View.Id.ToString(), Name = name, Payload = payload, TimeoutMs = timeoutMs },
                headers, deadline: DateTime.UtcNow.AddSeconds(90));
        }

        public async ValueTask DisposeAsync()
        {
            try { await Remote.DisposeAsyncCore(); } catch (Exception) { }
            _channel.Dispose();
            Client.TrustedServerCertificates.Remove(_server.CertificateHash);
            await _server.DisposeAsync();
        }
    }

    private sealed class InlineDispatcher : Microsoft.AspNetCore.Components.Dispatcher
    {
        public override bool CheckAccess() => true;
        public override Task InvokeAsync(Action workItem) { workItem(); return Task.CompletedTask; }
        public override Task InvokeAsync(Func<Task> workItem) => workItem();
        public override Task<TResult> InvokeAsync<TResult>(Func<TResult> workItem) => Task.FromResult(workItem());
        public override Task<TResult> InvokeAsync<TResult>(Func<Task<TResult>> workItem) => workItem();
    }

    private sealed class AppView(Guid id, Uri serverUri, string group, bool withHandlers) : Client.IBlazorWebView
    {
        private int _disconnected;
        public bool DisconnectedFired => Volatile.Read(ref _disconnected) != 0;

        public Client.AppMessageHandlers? AppMessages { get; } = withHandlers ? new Client.AppMessageHandlers() : null;

        public event EventHandler<Client.ConnectedEventArgs>? Connected;
        public event EventHandler<Client.DisconnectedEventArgs>? Disconnected;
        public event EventHandler<Client.RefreshedEventArgs>? Refreshed;
        public event EventHandler<Client.ReadyToConnectEventArgs>? ReadyToConnect;

        public Uri? ServerUri { get; set; } = serverUri;
        public string Group { get; set; } = group;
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
        public void FireDisconnected(Client.DisconnectedEventArgs args) { Interlocked.Exchange(ref _disconnected, 1); Disconnected?.Invoke(this, args); }
        public void FireRefreshed(Client.RefreshedEventArgs args) => Refreshed?.Invoke(this, args);
        public void FireReadyToConnect(Client.ReadyToConnectEventArgs args) => ReadyToConnect?.Invoke(this, args);
    }
}

using System.Collections.Concurrent;
using System.Threading.Channels;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using PeakSWC.RemoteWebView;
using PeakSWC.RemoteWebView.RemoteStaticFiles;
using PeakSWC.RemoteWebView.Services;

namespace StaticContentCache.Tests;

public class PingShutdownTests
{
    [Fact]
    public async Task Ping_finishes_within_a_second_when_the_service_shuts_down()
    {
        var id = Guid.NewGuid().ToString();
        var services = new ConcurrentDictionary<string, TaskCompletionSource<ServiceState>>();
        await using var state = new ServiceState(NullLogger<RemoteWebViewService>.Instance, false)
        {
            Id = id
        };
        var ready = new TaskCompletionSource<ServiceState>(TaskCreationOptions.RunContinuationsAsynchronously);
        ready.SetResult(state);
        services[id] = ready;

        var channels = new ConcurrentDictionary<string, Channel<string>>();
        using var files = new ServerFileSyncManager(NullLogger<ServerFileSyncManager>.Instance);
        var service = new RemoteWebViewService(
            NullLogger<RemoteWebViewService>.Instance,
            services,
            channels,
            new ShutdownService(NullLogger<RemoteWebViewService>.Instance, channels, services),
            files);

        var reader = new ShutdownPingReader(id);
        using var callCancelled = new CancellationTokenSource();
        var ping = service.Ping(reader, new QuietPingWriter(), new CallContext(callCancelled.Token));
        try
        {
            await reader.SecondReadEntered.WaitAsync(TimeSpan.FromSeconds(2));
            state.Cancel();
            await ping.WaitAsync(TimeSpan.FromSeconds(1));
            Assert.True(ping.IsCompletedSuccessfully);
            Assert.False(services.ContainsKey(id));
        }
        finally
        {
            state.Cancel();
            callCancelled.Cancel();
            reader.Release();
            await ping.WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task A_ping_stream_that_names_another_session_and_fails_leaves_that_session_running()
    {
        var services = new ConcurrentDictionary<string, TaskCompletionSource<ServiceState>>();
        var a = Guid.NewGuid().ToString();
        var b = Guid.NewGuid().ToString();
        await using var stateA = new ServiceState(NullLogger<RemoteWebViewService>.Instance, false) { Id = a };
        await using var stateB = new ServiceState(NullLogger<RemoteWebViewService>.Instance, false) { Id = b };
        services[a] = Ready(stateA);
        services[b] = Ready(stateB);

        var channels = new ConcurrentDictionary<string, Channel<string>>();
        using var files = new ServerFileSyncManager(NullLogger<ServerFileSyncManager>.Instance);
        var service = new RemoteWebViewService(
            NullLogger<RemoteWebViewService>.Instance,
            services,
            channels,
            new ShutdownService(NullLogger<RemoteWebViewService>.Instance, channels, services),
            files);

        var reader = new ScriptedPingReader(
            new PingMessageRequest { Id = a, Initialize = true, PingIntervalSeconds = 30 },
            new PingMessageRequest { Id = b });
        using var call = new CancellationTokenSource();
        try
        {
            await service.Ping(reader, new QuietPingWriter(), new CallContext(call.Token)).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            stateA.Cancel();
        }

        Assert.False(services.ContainsKey(a));
        Assert.True(services.ContainsKey(b));
    }

    [Fact]
    public async Task Shutdown_bound_to_an_old_registration_does_not_end_a_newer_one_with_the_same_id()
    {
        var services = new ConcurrentDictionary<string, TaskCompletionSource<ServiceState>>();
        var id = Guid.NewGuid().ToString();
        await using var old = new ServiceState(NullLogger<RemoteWebViewService>.Instance, false) { Id = id };
        await using var current = new ServiceState(NullLogger<RemoteWebViewService>.Instance, false) { Id = id };
        services[id] = Ready(current);
        var channels = new ConcurrentDictionary<string, Channel<string>>();
        var shutdown = new ShutdownService(NullLogger<RemoteWebViewService>.Instance, channels, services);

        await shutdown.Shutdown(id, old, SessionEndReason.PingStreamClosed);
        Assert.True(services.ContainsKey(id));

        await shutdown.Shutdown(id, current, SessionEndReason.PingStreamClosed);
        Assert.False(services.ContainsKey(id));
    }

    [Fact]
    public async Task A_session_that_ends_while_a_signed_in_remote_user_has_control_hands_control_to_that_user_only()
    {
        var services = new ConcurrentDictionary<string, TaskCompletionSource<ServiceState>>();
        var id = Guid.NewGuid().ToString();
        await using var state = new ServiceState(NullLogger<RemoteWebViewService>.Instance, false) { Id = id };
        using var stream = CancellationTokenSource.CreateLinkedTokenSource(state.Token);
        state.IPC.BrowserResponseStream(new BrowserResponseNode(new NullStringWriter(), "tech", true) { UserId = "oid-tech" }, stream);
        state.IPC.BrowserResponseStream(new BrowserResponseNode(new NullStringWriter(), "other", false) { UserId = "oid-other" }, stream);
        state.PrimaryClientId = "tech";
        services[id] = Ready(state);
        var shutdown = new ShutdownService(NullLogger<RemoteWebViewService>.Instance, new ConcurrentDictionary<string, Channel<string>>(), services);

        await shutdown.Shutdown(id, SessionEndReason.RequestedByApp);

        Assert.Equal("oid-tech", shutdown.TakeHandoff(id));
        Assert.Null(shutdown.TakeHandoff(id)); // once
    }

    [Fact]
    public async Task No_handoff_is_kept_when_the_owner_or_nobody_had_control()
    {
        var services = new ConcurrentDictionary<string, TaskCompletionSource<ServiceState>>();
        var id = Guid.NewGuid().ToString();
        await using var state = new ServiceState(NullLogger<RemoteWebViewService>.Instance, false) { Id = id };
        using var stream = CancellationTokenSource.CreateLinkedTokenSource(state.Token);
        state.IPC.BrowserResponseStream(new BrowserResponseNode(new NullStringWriter(), "owner", true) { UserId = "oid-owner" }, stream);
        state.OwnerClientId = "owner";
        state.PrimaryClientId = "owner";
        services[id] = Ready(state);
        var shutdown = new ShutdownService(NullLogger<RemoteWebViewService>.Instance, new ConcurrentDictionary<string, Channel<string>>(), services);

        await shutdown.Shutdown(id, SessionEndReason.RequestedByApp);

        Assert.Null(shutdown.TakeHandoff(id));
    }

    [Fact]
    public async Task A_bound_shutdown_still_tells_the_app_while_that_registration_is_running()
    {
        var (services, id, state, app) = BoundSession();
        var shutdown = new ShutdownService(NullLogger<RemoteWebViewService>.Instance, new ConcurrentDictionary<string, Channel<string>>(), services);

        await shutdown.Shutdown(id, state, SessionEndReason.PingStreamClosed);

        Assert.Contains("shutdown:", app.Messages);
        Assert.False(services.ContainsKey(id));
        Assert.Equal(SessionEndReason.PingStreamClosed, state.EndReason);
    }

    [Fact]
    public async Task A_bound_shutdown_does_not_write_to_the_app_after_that_registration_was_cancelled()
    {
        var (services, id, state, app) = BoundSession();
        state.Cancel();
        var shutdown = new ShutdownService(NullLogger<RemoteWebViewService>.Instance, new ConcurrentDictionary<string, Channel<string>>(), services);

        await shutdown.Shutdown(id, state, SessionEndReason.PingStreamClosed);

        Assert.DoesNotContain("shutdown:", app.Messages);
        Assert.False(services.ContainsKey(id));
        Assert.Equal(SessionEndReason.PingStreamClosed, state.EndReason);
    }

    [Fact]
    public async Task An_unbound_shutdown_still_tells_the_app_after_the_registration_was_cancelled()
    {
        var (services, id, state, app) = BoundSession();
        state.Cancel();
        var shutdown = new ShutdownService(NullLogger<RemoteWebViewService>.Instance, new ConcurrentDictionary<string, Channel<string>>(), services);

        await shutdown.Shutdown(id, SessionEndReason.RequestedByApp);

        Assert.Contains("shutdown:", app.Messages);
        Assert.False(services.ContainsKey(id));
    }

    private static (ConcurrentDictionary<string, TaskCompletionSource<ServiceState>> Services, string Id, ServiceState State, RecordingAppWriter App) BoundSession()
    {
        var services = new ConcurrentDictionary<string, TaskCompletionSource<ServiceState>>();
        var id = Guid.NewGuid().ToString();
        var state = new ServiceState(NullLogger<RemoteWebViewService>.Instance, false) { Id = id };
        var app = new RecordingAppWriter();
        state.IPC.ClientResponseStream = app;
        services[id] = Ready(state);
        return (services, id, state, app);
    }

    private sealed class RecordingAppWriter : IServerStreamWriter<WebMessageResponse>
    {
        public List<string> Messages { get; } = [];
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(WebMessageResponse message)
        {
            Messages.Add(message.Response);
            return Task.CompletedTask;
        }
        public Task WriteAsync(WebMessageResponse message, CancellationToken cancellationToken) => WriteAsync(message);
    }

    private sealed class NullStringWriter : IServerStreamWriter<StringRequest>
    {
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(StringRequest message) => Task.CompletedTask;
    }

    private static TaskCompletionSource<ServiceState> Ready(ServiceState state)
    {
        var ready = new TaskCompletionSource<ServiceState>(TaskCreationOptions.RunContinuationsAsynchronously);
        ready.SetResult(state);
        return ready;
    }

    /// <summary>Hands out the messages in order, then fails the stream as a dropped connection does.</summary>
    private sealed class ScriptedPingReader(params PingMessageRequest[] messages) : IAsyncStreamReader<PingMessageRequest>
    {
        private int _next;
        public PingMessageRequest Current { get; private set; } = new();

        public Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            if (_next < messages.Length)
            {
                Current = messages[_next++];
                return Task.FromResult(true);
            }
            throw new IOException("The connection dropped.");
        }
    }

    private sealed class ShutdownPingReader : IAsyncStreamReader<PingMessageRequest>
    {
        private readonly string _id;
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _moves;
        public PingMessageRequest Current { get; private set; } = new();
        public Task SecondReadEntered => _entered.Task;

        public ShutdownPingReader(string id) => _id = id;

        public Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            if (_moves++ == 0)
            {
                Current = new PingMessageRequest { Id = _id, Initialize = true, PingIntervalSeconds = 30 };
                return Task.FromResult(true);
            }

            _entered.TrySetResult();
            return WaitForEnd(cancellationToken);
        }

        private async Task<bool> WaitForEnd(CancellationToken cancellationToken)
        {
            await _release.Task.WaitAsync(cancellationToken);
            return false;
        }

        public void Release() => _release.TrySetResult();
    }

    private sealed class QuietPingWriter : IServerStreamWriter<PingMessageResponse>
    {
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(PingMessageResponse message) => Task.CompletedTask;
        public Task WriteAsync(PingMessageResponse message, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }

    private sealed class CallContext : ServerCallContext
    {
        private readonly CancellationToken _token;
        public CallContext(CancellationToken token) => _token = token;
        protected override string MethodCore => "Ping";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "peer";
        protected override DateTime DeadlineCore => DateTime.MaxValue;
        protected override Metadata RequestHeadersCore { get; } = new();
        protected override CancellationToken CancellationTokenCore => _token;
        protected override Metadata ResponseTrailersCore { get; } = new();
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore { get; } = new(null, new Dictionary<string, List<AuthProperty>>());
        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) => throw new NotSupportedException();
        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}

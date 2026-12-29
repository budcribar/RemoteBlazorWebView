using System.Collections.Concurrent;
using System.Threading.Channels;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PeakSWC.RemoteWebView;
using PeakSWC.RemoteWebView.EndPoints;
using PeakSWC.RemoteWebView.Services;

namespace StaticContentCache.Tests;

public class ThreadSafetyAuditTests
{
    private sealed class BlockingClientStream : IServerStreamWriter<WebMessageResponse>
    {
        private readonly TaskCompletionSource _writeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly bool _fail;

        public BlockingClientStream(bool fail = false) => _fail = fail;
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteStarted => _writeStarted.Task;
        public void Release() => _releaseWrite.TrySetResult();

        public async Task WriteAsync(WebMessageResponse message)
        {
            _writeStarted.TrySetResult();
            await _releaseWrite.Task.ConfigureAwait(false);
            if (_fail)
                throw new InvalidOperationException("Simulated stream failure");
        }
    }

    private sealed class CapturingStringStream : IServerStreamWriter<StringRequest>
    {
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(StringRequest message) => Task.CompletedTask;
    }

    private static (DefaultHttpContext Context, ServiceState State, Guid Id) CreateStartRequest(
        ServiceState state,
        Guid id,
        ConcurrentDictionary<string, TaskCompletionSource<ServiceState>> dict,
        ConcurrentDictionary<string, Channel<string>> channels,
        string query = "")
    {
        var services = new ServiceCollection()
            .AddSingleton(dict)
            .AddSingleton(channels)
            .BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = $"/app/{id}";
        context.Request.QueryString = new QueryString(query);
        context.Request.RouteValues["id"] = id.ToString();
        context.Response.Body = new MemoryStream();
        return (context, state, id);
    }

    [Fact]
    public async Task Relay4_Concurrent_Start_requests_allow_only_one_non_owner_claim()
    {
        var id = Guid.NewGuid();
        await using var state = new ServiceState(NullLogger<RemoteWebViewService>.Instance, enableMirrors: false) { Id = id.ToString() };
        var stream = new BlockingClientStream();
        state.IPC.ClientResponseStream = stream;

        var dict = new ConcurrentDictionary<string, TaskCompletionSource<ServiceState>>();
        var tcs = new TaskCompletionSource<ServiceState>(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult(state);
        dict[id.ToString()] = tcs;
        var channels = new ConcurrentDictionary<string, Channel<string>>();

        var (ctx1, _, _) = CreateStartRequest(state, id, dict, channels);
        var (ctx2, _, _) = CreateStartRequest(state, id, dict, channels);

        var t1 = Endpoints.Start()(ctx1);
        await stream.WriteStarted.WaitAsync(TimeSpan.FromSeconds(5));

        // While request 1 is awaiting WriteToClientAsync, request 2 arrives and must be rejected with 409 Conflict.
        await Endpoints.Start()(ctx2);
        Assert.Equal(StatusCodes.Status409Conflict, ctx2.Response.StatusCode);

        stream.Release();
        await t1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(StatusCodes.Status302Found, ctx1.Response.StatusCode);
        Assert.True(state.InUse);
    }

    [Fact]
    public async Task Relay4_Start_rolls_back_claim_when_WriteToClientAsync_throws()
    {
        var id = Guid.NewGuid();
        await using var state = new ServiceState(NullLogger<RemoteWebViewService>.Instance, enableMirrors: false) { Id = id.ToString() };
        var failingStream = new BlockingClientStream(fail: true);
        failingStream.Release();
        state.IPC.ClientResponseStream = failingStream;

        var dict = new ConcurrentDictionary<string, TaskCompletionSource<ServiceState>>();
        var tcs = new TaskCompletionSource<ServiceState>(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult(state);
        dict[id.ToString()] = tcs;
        var channels = new ConcurrentDictionary<string, Channel<string>>();

        var (ctx1, _, _) = CreateStartRequest(state, id, dict, channels, "?role=owner");
        await Endpoints.Start()(ctx1);

        Assert.Equal(StatusCodes.Status404NotFound, ctx1.Response.StatusCode);
        Assert.False(state.InUse);
        Assert.False(state.OwnerHoldsApp);
    }

    [Fact]
    public async Task Relay6_IPC_tracks_all_ProcessMessages_tasks_until_completion_and_disposal()
    {
        await using var state = new ServiceState(NullLogger<RemoteWebViewService>.Instance, enableMirrors: true) { Id = Guid.NewGuid().ToString() };
        using var cts1 = CancellationTokenSource.CreateLinkedTokenSource(state.Token);
        using var cts2 = CancellationTokenSource.CreateLinkedTokenSource(state.Token);

        state.IPC.BrowserResponseStream(new BrowserResponseNode(new CapturingStringStream(), "c1", true), cts1);
        state.IPC.BrowserResponseStream(new BrowserResponseNode(new CapturingStringStream(), "c2", false), cts2);

        var active = state.IPC.GetProcessMessagesTasks();
        Assert.Equal(2, active.Length);

        await cts1.CancelAsync();
        await active[0].WaitAsync(TimeSpan.FromSeconds(5));

        // After disposal, all tracked browser tasks have completed.
        await state.DisposeAsync();
        Assert.All(active, t => Assert.True(t.IsCompleted));
        Assert.Empty(state.IPC.GetProcessMessagesTasks());
    }

    [Fact]
    public async Task Relay12_ServerStats_concurrent_record_read_and_reset_is_thread_safe()
    {
        var stats = new ServerStats();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));

        var writers = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
        {
            var r = new Random(i + 1);
            while (!cts.IsCancellationRequested)
                stats.RecordRequest(true, r.NextDouble() * 100.0);
        })).ToArray();

        var readers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                var snap = stats.GetStats();
                var min = (double)snap["MinResponseTime(ms)"];
                Assert.True(min >= 0.0 && min < double.MaxValue);
            }
        })).ToArray();

        var resetter = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
                stats.ResetStats();
        });

        await Task.WhenAll(writers.Concat(readers).Append(resetter));
    }
}

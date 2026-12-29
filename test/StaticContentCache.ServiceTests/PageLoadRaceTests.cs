using System.Collections.Concurrent;
using System.Threading.Channels;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakSWC.RemoteWebView;
using PeakSWC.RemoteWebView.EndPoints;
using PeakSWC.RemoteWebView.RemoteStaticFiles;
using PeakSWC.RemoteWebView.Services;

namespace StaticContentCache.Tests;

/// <summary>Page loads of one session that overlap: who is given the page, and what a failed one leaves behind.</summary>
public class PageLoadRaceTests
{
    [Fact]
    public async Task A_reload_while_the_first_page_is_loading_gets_the_page_and_does_not_restart_the_app()
    {
        var (state, files, host, request) = Make();
        await using var _ = state;
        var first = Endpoints.StartOrRefresh()(request(false));
        var reload = Endpoints.StartOrRefresh()(request(false));
        files.Gates[0].SetResult(Ok);
        files.Gates[1].SetResult(Ok);
        await Task.WhenAll(first, reload).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, state.RestartRequested);
        Assert.DoesNotContain("refreshed:", host.M);
        Assert.True(state.Refresh); // from here on a load is a refresh
        Assert.False(Endpoints.ServesPage(state, request(false)));
    }

    [Fact]
    public async Task A_first_load_that_fails_does_not_undo_the_owners_load()
    {
        var (state, files, _, request) = Make();
        await using var __ = state;
        var other = Endpoints.StartOrRefresh()(request(false));
        var owner = Endpoints.StartOrRefresh()(request(true));
        files.Gates[1].SetResult(Ok);
        await owner.WaitAsync(TimeSpan.FromSeconds(5));
        files.Gates[0].SetException(new TimeoutException());
        await other.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(state.Refresh);
        Assert.False(Endpoints.ServesPage(state, request(true))); // the owner's reload restarts the app
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_app_page_request_frees_the_page_only_when_nobody_else_holds_it(bool ownerSucceeds)
    {
        var (state, _, _, request) = Make();
        await using var __ = state;
        var stream = new TwoWrites();
        state.IPC.ClientResponseStream = stream;

        var first = Endpoints.Start()(request(false));
        await stream.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var ownerRequest = request(false);
        ownerRequest.Request.QueryString = new QueryString("?role=owner&key=k");
        var owner = Endpoints.Start()(ownerRequest);
        Assert.True(state.OwnerHoldsApp); // came in while the first request was still waiting

        stream.First.SetException(new InvalidOperationException("the first request's write fails"));
        await first.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(state.InUse);

        if (ownerSucceeds) stream.Second.SetResult();
        else stream.Second.SetException(new InvalidOperationException("so does the owner's"));
        await owner.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ownerSucceeds, state.InUse);
        Assert.Equal(ownerSucceeds, state.OwnerHoldsApp);
    }

    private sealed class TwoWrites : IServerStreamWriter<WebMessageResponse>
    {
        private int n;
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Second { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(WebMessageResponse message)
        {
            if (Interlocked.Increment(ref n) > 1) return Second.Task;
            FirstStarted.SetResult();
            return First.Task;
        }
        public Task WriteAsync(WebMessageResponse message, CancellationToken cancellationToken) => WriteAsync(message);
    }

    private sealed class Host : IServerStreamWriter<WebMessageResponse>
    {
        public ConcurrentQueue<string> M = new(); public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(WebMessageResponse m) { M.Enqueue(m.Response); return Task.CompletedTask; }
        public Task WriteAsync(WebMessageResponse m, CancellationToken t) => WriteAsync(m);
    }
    private sealed class Files(ServerFileSyncManager m) : RemoteFileResolver(NullLogger<RemoteFileResolver>.Instance, m)
    {
        private int n;
        public List<TaskCompletionSource<FileMetadata>> Gates = [new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)];
        public override Task<FileMetadata> GetFileMetaDataAsync(string c, string s, string? r = null, string? t = null) => Gates[Interlocked.Increment(ref n) - 1].Task;
        public override Task<PeakSWC.RemoteWebView.RemoteStaticFiles.FileStream> GetFileStreamAsync(string c, string s) => Task.FromResult(new PeakSWC.RemoteWebView.RemoteStaticFiles.FileStream { Stream = new MemoryStream("<html/>"u8.ToArray()) });
    }
    private static (ServiceState State, Files Files, Host Host, Func<bool, DefaultHttpContext> Request) Make()
    {
        var id = Guid.NewGuid().ToString();
        var state = new ServiceState(NullLogger<RemoteWebViewService>.Instance, false) { Id = id, HtmlHostPath = "wwwroot/index.html", OwnerKey = "k" };
        state.FileManagerReady.SetResult(true);
        var host = new Host(); state.IPC.ClientResponseStream = host;
        var tcs = new TaskCompletionSource<ServiceState>(); tcs.SetResult(state);
        var dict = new ConcurrentDictionary<string, TaskCompletionSource<ServiceState>> { [id] = tcs };
        var files = new Files(new ServerFileSyncManager(NullLogger<ServerFileSyncManager>.Instance));
        var sp = new ServiceCollection().AddSingleton(dict).AddSingleton(new ConcurrentDictionary<string, Channel<string>>()).AddSingleton<RemoteFileResolver>(files)
            .AddSingleton<ILogger<RemoteWebViewService>>(NullLogger<RemoteWebViewService>.Instance).BuildServiceProvider();
        DefaultHttpContext Ctx(bool owner)
        {
            var c = new DefaultHttpContext { RequestServices = sp }; c.Request.RouteValues["id"] = id; c.Response.Body = new MemoryStream();
            if (owner)
            {
                var g = new DefaultHttpContext(); OwnerAccess.SetOwnerCookie(g, state);
                c.Request.Headers.Cookie = g.Response.Headers.SetCookie.ToString().Split(';')[0];
                if (!OwnerAccess.HasOwnerCookie(c, state)) throw new Exception("cookie setup wrong");
            }
            return c;
        }
        return (state, files, host, Ctx);
    }
    private static FileMetadata Ok => new() { StatusCode = 200, Length = 7 };
}

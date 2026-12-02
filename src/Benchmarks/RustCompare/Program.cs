using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Grpc.Net.Client;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using PeakSWC.RemoteWebView;
using PeakSWC.RemoteWebView.Agent;

AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);

if (args.Length < 2 || args[0] is not ("aot" or "rust"))
{
    Console.Error.WriteLine("Usage: RustCompare <aot|rust> <server-executable>");
    return 2;
}

string serverKind = args[0];
string serverPath = Path.GetFullPath(args[1]);
if (!File.Exists(serverPath))
{
    Console.Error.WriteLine($"Server executable not found: {serverPath}");
    return 2;
}

var scenarios = new List<object>();
foreach (bool clientCache in new[] { false, true })
{
    await using var server = await RunningServer.StartAsync(serverKind, serverPath, clientCache);
    scenarios.Add(await MeasureStatic(server, clientCache, largePayload: false));
    if (!clientCache) scenarios.Add(await MeasureStatic(server, clientCache, largePayload: true));
}
scenarios.Add(await MeasureReconnect(serverKind, serverPath));
scenarios.Add(await MeasureFileWatcher(serverKind, serverPath));
scenarios.Add(await MeasureClientIpc(serverKind, serverPath));
scenarios.Add(await MeasureServerCache(serverKind, serverPath));
Console.WriteLine(JsonSerializer.Serialize(new
{
    server = serverKind == "aot" ? "dotnet-native-aot" : "rust",
    architecture = RuntimeInformation.ProcessArchitecture.ToString(),
    client = ".NET 11",
    scenarios
}));
return 0;

static async Task<object> MeasureStatic(RunningServer server, bool useClientCache, bool largePayload)
{
    var provider = new MemoryFiles(SampleFiles(largePayload));
    string id = Guid.NewGuid().ToString();
    using var channel = GrpcChannel.ForAddress(server.GrpcUrl, new GrpcChannelOptions
    {
        HttpHandler = new SocketsHttpHandler { EnableMultipleHttp2Connections = true, UseCookies = false }
    });
    using var createCall = new WebViewIPC.WebViewIPCClient(channel).CreateWebView(new CreateWebViewRequest
    {
        Id = id,
        HtmlHostPath = "index.html",
        ProcessName = "RustCompare",
        HostName = Environment.MachineName,
        Pid = Environment.ProcessId,
        Group = "hp",
    });
    var created = await createCall.ResponseStream.MoveNext(CancellationToken.None);
    if (!created || createCall.ResponseStream.Current.Response != "created:")
        throw new InvalidOperationException($"Server did not register benchmark session {id}.");

    Exception? clientError = null;
    var sync = new ClientFileSyncManager(
        new WebViewIPC.WebViewIPCClient(channel), Guid.Parse(id), "index.html", provider,
        ex => clientError = ex, NullLogger.Instance, BenchmarkStaticCacheControl);
    sync.HandleServerRequests(CancellationToken.None);
    using var http = new HttpClient(new SocketsHttpHandler()) { BaseAddress = new Uri(server.HttpUrl) };
    var etags = new Dictionary<string, string>(StringComparer.Ordinal);
    await WaitUntilReady(http, id, () => clientError);

    // Warm each file and the metadata/data paths before collecting timings.
    _ = await FetchPass(http, id, etags, conditional: false);
    _ = await FetchPass(http, id, etags, conditional: useClientCache);
    provider.Reset();

    var samples = new List<double>(9);
    long status200 = 0, status304 = 0, bodyBytes = 0;
    long allocatedBefore = GC.GetTotalAllocatedBytes(precise: false);
    for (int i = 0; i < 9; i++)
    {
        var clock = Stopwatch.StartNew();
        var first = await FetchPass(http, id, etags, conditional: false);
        var second = await FetchPass(http, id, etags, conditional: useClientCache);
        clock.Stop();
        samples.Add(clock.Elapsed.TotalMilliseconds);
        status200 += first.Status200 + second.Status200;
        status304 += first.Status304 + second.Status304;
        bodyBytes += first.BodyBytes + second.BodyBytes;
    }
    long driverAllocated = GC.GetTotalAllocatedBytes(precise: false) - allocatedBefore;

    if (clientError is not null) throw new InvalidOperationException("File client failed during the benchmark.", clientError);
    await sync.CloseAsync();
    createCall.Dispose();

    samples.Sort();
    double median = samples[samples.Count / 2];
    return new
    {
        name = useClientCache ? "static-fetch-client-cache" : largePayload ? "static-fetch-large-payload" : "static-fetch-no-cache",
        payload = largePayload ? "1.75-MiB-total" : "448-byte-total",
        iterations = samples.Count,
        medianElapsedMs = median,
        p95ElapsedMs = samples[(int)Math.Ceiling(samples.Count * .95) - 1],
        medianRequestsPerSecond = 6_000.0 / median,
        http200 = status200,
        http304 = status304,
        responseBodyBytes = bodyBytes,
        medianBodyMiBPerSecond = bodyBytes / samples.Count / 1_048_576.0 / (median / 1000.0),
        clientProviderInfoReads = provider.InfoReads,
        clientProviderStreamOpens = provider.StreamOpens,
        clientProviderStreamBytes = provider.StreamBytes,
        driverAllocatedBytes = driverAllocated,
        sampleMs = samples
    };
}

static async Task WaitUntilReady(HttpClient http, string id, Func<Exception?> getClientError)
{
    var until = Stopwatch.StartNew();
    while (until.Elapsed < TimeSpan.FromSeconds(20))
    {
        if (getClientError() is { } clientError) throw new InvalidOperationException("Desktop file stream failed to start.", clientError);
        using var response = await http.GetAsync($"/{id}/images/a.png");
        if (response.StatusCode == HttpStatusCode.OK) return;
        await Task.Delay(20);
    }
    throw new TimeoutException("Desktop file stream did not become ready.");
}

static async Task<FetchTotals> FetchPass(HttpClient http, string id, Dictionary<string, string> etags, bool conditional)
{
    var totals = new FetchTotals();
    foreach (string path in new[] { "images/a.png?cacheable=true", "css/app.css", "scripts/app.js" })
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/{id}/{path}");
        if (conditional && etags.TryGetValue(path, out var etag)) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        using var response = await http.SendAsync(request);
        if (path.Contains("cacheable=true", StringComparison.Ordinal))
        {
            if (response.Headers.CacheControl?.MaxAge != TimeSpan.FromSeconds(120))
                throw new InvalidOperationException($"GET {path} did not carry the net11 provider's public cache policy.");
        }
        else if (response.Headers.CacheControl?.NoStore != true)
        {
            throw new InvalidOperationException($"GET {path} did not carry the net11 provider's default no-store policy.");
        }
        if (response.StatusCode == HttpStatusCode.NotModified) totals.Status304++;
        else if (response.StatusCode == HttpStatusCode.OK) totals.Status200++;
        else throw new InvalidOperationException($"GET {path} returned {(int)response.StatusCode} {response.StatusCode}.");
        var body = await response.Content.ReadAsByteArrayAsync();
        totals.BodyBytes += body.LongLength;
        if (response.Headers.TryGetValues("ETag", out var values)) etags[path] = values.First();
    }
    return totals;
}

static async Task<object> MeasureReconnect(string kind, string path)
{
    await using var server = await RunningServer.StartAsync(kind, path, clientCache: false);
    var samples = new List<double>(9);
    for (int i = 0; i < 9; i++)
    {
        var clock = Stopwatch.StartNew();
        await ConnectAndClose(server);
        await ConnectAndClose(server);
        clock.Stop();
        samples.Add(clock.Elapsed.TotalMilliseconds);
    }
    samples.Sort();
    return new
    {
        name = "connect-reconnect",
        iterations = samples.Count,
        medianElapsedMs = samples[samples.Count / 2],
        p95ElapsedMs = samples[(int)Math.Ceiling(samples.Count * .95) - 1],
        sampleMs = samples
    };
}

static async Task<object> MeasureFileWatcher(string kind, string path)
{
    await using var server = await RunningServer.StartAsync(kind, path, clientCache: false);
    string filePath = Path.Combine(Path.GetTempPath(), $"remote-webview-watch-{Guid.NewGuid():N}.bin");
    byte[] content = Enumerable.Range(0, 1024 * 1024).Select(i => (byte)(i * 31)).ToArray();
    await File.WriteAllBytesAsync(filePath, content);
    try
    {
        using var channel = GrpcChannel.ForAddress(server.GrpcUrl, new GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler { EnableMultipleHttp2Connections = true, UseCookies = false }
        });
        var samples = new List<double>(9);
        for (int iteration = 0; iteration < 9; iteration++)
        {
            var client = new FileWatcherIPC.FileWatcherIPCClient(channel);
            using var call = client.WatchFile(new WatchFileRequest { FilePath = filePath });
            bool notified = false;
            long bytes = 0;
            var clock = Stopwatch.StartNew();
            while (await call.ResponseStream.MoveNext(CancellationToken.None))
            {
                var message = call.ResponseStream.Current;
                if (message.ResponseCase is WatchFileResponse.ResponseOneofCase.Notification)
                    notified = true;
                else if (message.ResponseCase is WatchFileResponse.ResponseOneofCase.Chunk)
                {
                    int count = message.Chunk.Content.Length;
                    if (count == 0) break;
                    bytes += count;
                }
            }
            clock.Stop();
            if (!notified || bytes != content.Length)
                throw new InvalidOperationException($"File watcher returned an invalid initial transfer: notified={notified}, bytes={bytes}.");
            samples.Add(clock.Elapsed.TotalMilliseconds);
        }
        samples.Sort();
        double median = samples[samples.Count / 2];
        return new
        {
            name = "file-watch-initial-transfer",
            payload = "1-MiB-file",
            iterations = samples.Count,
            medianElapsedMs = median,
            p95ElapsedMs = samples[(int)Math.Ceiling(samples.Count * .95) - 1],
            medianMiBPerSecond = 1_000.0 / median,
            responseBodyBytes = content.Length * samples.Count,
            sampleMs = samples
        };
    }
    finally
    {
        File.Delete(filePath);
    }
}

static async Task<object> MeasureClientIpc(string kind, string path)
{
    await using var server = await RunningServer.StartAsync(kind, path, clientCache: false);
    using var channel = GrpcChannel.ForAddress(server.GrpcUrl, new GrpcChannelOptions
    {
        HttpHandler = new SocketsHttpHandler { EnableMultipleHttp2Connections = true, UseCookies = false }
    });
    var client = new ClientIPC.ClientIPCClient(channel);
    var agentAdmin = new AgentAdmin.AgentAdminClient(channel);
    var samples = new List<double>(9);
    int listedSessions = 0;
    for (int iteration = 0; iteration < 9; iteration++)
    {
        var clock = Stopwatch.StartNew();
        var groups = await client.GetUserGroupsAsync(new UserRequest { Oid = "benchmark" });
        if (!groups.Groups.SequenceEqual(new[] { "hp", "test" }))
            throw new InvalidOperationException("ClientIPC returned unexpected no-sign-in groups.");
        using (var listCall = client.GetClients(new UserMessageRequest { Oid = "benchmark" }))
        {
            if (!await listCall.ResponseStream.MoveNext(CancellationToken.None))
                throw new InvalidOperationException("ClientIPC did not send its initial client list.");
            listedSessions = listCall.ResponseStream.Current.ClientResponses.Count;
        }
        var status = await client.GetServerStatusAsync(new Google.Protobuf.WellKnownTypes.Empty());
        if (string.IsNullOrWhiteSpace(status.ServerVersion) || status.UpTime <= 0)
            throw new InvalidOperationException("ClientIPC did not return server status.");
        var agents = await agentAdmin.GetAgentsAsync(new Google.Protobuf.WellKnownTypes.Empty());
        if (agents.Agents.Count != 0)
            throw new InvalidOperationException("AgentAdmin returned unexpected benchmark agents.");
        await client.SetCacheAsync(new CacheRequest { EnableClientCache = false });
        clock.Stop();
        samples.Add(clock.Elapsed.TotalMilliseconds);
    }
    samples.Sort();
    double median = samples[samples.Count / 2];
    return new
    {
        name = "client-ipc-admin-rpcs",
        operations = "groups, client list, server status, cache setting, agent list",
        iterations = samples.Count,
        listedSessions,
        medianElapsedMs = median,
        p95ElapsedMs = samples[(int)Math.Ceiling(samples.Count * .95) - 1],
        sampleMs = samples
    };
}

static async Task<object> MeasureServerCache(string kind, string path)
{
    await using var server = await RunningServer.StartAsync(kind, path, clientCache: false);
    var provider = new MemoryFiles(SampleFiles(largePayload: false));
    string id = Guid.NewGuid().ToString();
    using var channel = GrpcChannel.ForAddress(server.GrpcUrl, new GrpcChannelOptions
    {
        HttpHandler = new SocketsHttpHandler { EnableMultipleHttp2Connections = true, UseCookies = false }
    });
    using var createCall = new WebViewIPC.WebViewIPCClient(channel).CreateWebView(new CreateWebViewRequest
    {
        Id = id, HtmlHostPath = "index.html", ProcessName = "RustCompare", HostName = Environment.MachineName,
        Pid = Environment.ProcessId, Group = "hp"
    });
    if (!await createCall.ResponseStream.MoveNext(CancellationToken.None) || createCall.ResponseStream.Current.Response != "created:")
        throw new InvalidOperationException("Could not create the server-cache benchmark session.");
    Exception? clientError = null;
    var sync = new ClientFileSyncManager(new WebViewIPC.WebViewIPCClient(channel), Guid.Parse(id), "index.html", provider,
        ex => clientError = ex, NullLogger.Instance, BenchmarkStaticCacheControl);
    sync.HandleServerRequests(CancellationToken.None);
    using var http = new HttpClient(new SocketsHttpHandler()) { BaseAddress = new Uri(server.HttpUrl) };
    await WaitUntilReady(http, id, () => clientError);
    var admin = new ClientIPC.ClientIPCClient(channel);
    await admin.SetCacheAsync(new CacheRequest { EnableServerCache = true });
    _ = await FetchPass(http, id, new Dictionary<string, string>(), conditional: false);
    provider.Reset();

    var samples = new List<double>(9);
    long bodyBytes = 0;
    for (int i = 0; i < 9; i++)
    {
        var clock = Stopwatch.StartNew();
        var totals = await FetchPass(http, id, new Dictionary<string, string>(), conditional: false);
        clock.Stop();
        samples.Add(clock.Elapsed.TotalMilliseconds);
        bodyBytes += totals.BodyBytes;
    }
    if (clientError is not null) throw new InvalidOperationException("File client failed during the server-cache benchmark.", clientError);
    int metadataReads = provider.InfoReads;
    int fileStreams = provider.StreamOpens;
    provider.Replace("images/a.png", Enumerable.Repeat((byte)'Z', 128).ToArray());
    using (var changedResponse = await http.GetAsync($"/{id}/images/a.png"))
    {
        byte[] changedBody = await changedResponse.Content.ReadAsByteArrayAsync();
        if (changedResponse.StatusCode != HttpStatusCode.OK || !changedBody.SequenceEqual(Enumerable.Repeat((byte)'Z', 128)))
            throw new InvalidOperationException("Server cache served stale bytes after the client's ETag changed.");
    }
    await sync.CloseAsync();
    createCall.Dispose();
    int dataStreams = fileStreams - metadataReads;
    if (dataStreams != 0)
        throw new InvalidOperationException($"A server-cache hit unexpectedly opened {dataStreams} file-data streams.");

    samples.Sort();
    double median = samples[samples.Count / 2];
    return new
    {
        name = "static-fetch-server-cache",
        payload = "448-byte-total",
        iterations = samples.Count,
        medianElapsedMs = median,
        p95ElapsedMs = samples[(int)Math.Ceiling(samples.Count * .95) - 1],
        medianRequestsPerSecond = 3_000.0 / median,
        responseBodyBytes = bodyBytes,
        clientProviderInfoReads = metadataReads,
        clientProviderStreamOpens = fileStreams,
        clientProviderFileDataStreamOpens = dataStreams,
        sampleMs = samples
    };
}

static async Task ConnectAndClose(RunningServer server)
{
    using var channel = GrpcChannel.ForAddress(server.GrpcUrl, new GrpcChannelOptions { HttpHandler = new SocketsHttpHandler { UseCookies = false } });
    using var createCall = new WebViewIPC.WebViewIPCClient(channel).CreateWebView(new CreateWebViewRequest
    {
        Id = Guid.NewGuid().ToString(), HtmlHostPath = "index.html", ProcessName = "RustCompare", HostName = Environment.MachineName, Pid = Environment.ProcessId, Group = "hp"
    });
    if (!await createCall.ResponseStream.MoveNext(CancellationToken.None) || createCall.ResponseStream.Current.Response != "created:")
        throw new InvalidOperationException("Session registration failed during reconnect benchmark.");
}

static Dictionary<string, byte[]> SampleFiles(bool largePayload) => new()
{
    ["images/a.png"] = Enumerable.Repeat((byte)'A', largePayload ? 1_048_576 : 128).ToArray(),
    ["css/app.css"] = Enumerable.Repeat((byte)'B', largePayload ? 262_144 : 64).ToArray(),
    ["scripts/app.js"] = Enumerable.Repeat((byte)'C', largePayload ? 524_288 : 256).ToArray(),
};

static string? BenchmarkStaticCacheControl(BlazorWebViewStaticContentRequest request) =>
    request.Uri.Query.Contains("cacheable=true", StringComparison.Ordinal)
        ? "public, max-age=120"
        : StaticContentCacheControl.Default;

sealed class FetchTotals { public int Status200; public int Status304; public long BodyBytes; }

sealed class RunningServer : IAsyncDisposable
{
    private readonly Process process;
    public string HttpUrl { get; }
    public string GrpcUrl { get; }

    private RunningServer(Process process, string httpUrl, string grpcUrl) => (this.process, HttpUrl, GrpcUrl) = (process, httpUrl, grpcUrl);

    public static async Task<RunningServer> StartAsync(string kind, string executable, bool clientCache)
    {
        var (httpPort, grpcPort) = FreePorts();
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        if (kind == "aot")
        {
            start.ArgumentList.Add($"--http-port={httpPort}");
            start.ArgumentList.Add($"--grpc-port={grpcPort}");
            start.ArgumentList.Add($"--client-cache={clientCache}");
        }
        else
        {
            start.Environment["REMOTEWEBVIEW_HTTP_ADDR"] = $"127.0.0.1:{httpPort}";
            start.Environment["REMOTEWEBVIEW_GRPC_ADDR"] = $"127.0.0.1:{grpcPort}";
            start.Environment["REMOTEWEBVIEW_GRPC_PUBLIC_URI"] = $"http://127.0.0.1:{grpcPort}";
            start.Environment["REMOTEWEBVIEW_USE_CLIENT_CACHE"] = clientCache.ToString();
        }
        var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {kind} server.");
        var stderrTask = Drain(process.StandardError);
        string httpUrl = $"http://127.0.0.1:{httpPort}/", grpcUrl = $"http://127.0.0.1:{grpcPort}";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(500) };
            var until = Stopwatch.StartNew();
            while (until.Elapsed < TimeSpan.FromSeconds(30))
            {
                if (process.HasExited) throw new InvalidOperationException($"{kind} server exited: {await stderrTask}");
                try
                {
                    using var response = await http.GetAsync(httpUrl + "health");
                    if (response.IsSuccessStatusCode) return new RunningServer(process, httpUrl, grpcUrl);
                }
                catch (HttpRequestException) { }
                catch (TaskCanceledException) { }
                await Task.Delay(25);
            }
            throw new TimeoutException($"{kind} server did not become ready. {await stderrTask}");
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.Dispose();
            throw;
        }
    }

    private static async Task<string> Drain(StreamReader reader)
    {
        var lines = new List<string>();
        while (await reader.ReadLineAsync() is { } line) lines.Add(line);
        return string.Join(Environment.NewLine, lines);
    }

    private static (int Http, int Grpc) FreePorts()
    {
        using var http = new TcpListener(IPAddress.Loopback, 0);
        using var grpc = new TcpListener(IPAddress.Loopback, 0);
        http.Start();
        grpc.Start();
        var ports = (((IPEndPoint)http.LocalEndpoint).Port, ((IPEndPoint)grpc.LocalEndpoint).Port);
        http.Stop();
        grpc.Stop();
        return ports;
    }

    public async ValueTask DisposeAsync()
    {
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
        process.Dispose();
    }
}

sealed class MemoryFiles(Dictionary<string, byte[]> files) : IFileProvider
{
    public int InfoReads;
    public int StreamOpens;
    public long StreamBytes;
    public void Reset() => (InfoReads, StreamOpens, StreamBytes) = (0, 0, 0);
    public void Replace(string path, byte[] bytes) => files[path] = bytes;
    public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;
    public IChangeToken Watch(string filter) => NullChangeToken.Singleton;
    public IFileInfo GetFileInfo(string subpath)
    {
        Interlocked.Increment(ref InfoReads);
        var key = subpath.TrimStart('/');
        return files.TryGetValue(key, out var bytes) ? new MemoryFile(key, bytes, this) : new NotFoundFileInfo(key);
    }
}

sealed class MemoryFile(string path, byte[] bytes, MemoryFiles owner) : IFileInfo
{
    public bool Exists => true;
    public long Length => bytes.Length;
    public string? PhysicalPath => null;
    public string Name => Path.GetFileName(path);
    public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
    public bool IsDirectory => false;
    public Stream CreateReadStream()
    {
        Interlocked.Increment(ref owner.StreamOpens);
        return new CountingStream(bytes, owner);
    }
}

sealed class CountingStream(byte[] bytes, MemoryFiles owner) : MemoryStream(bytes, writable: false)
{
    public override int Read(byte[] buffer, int offset, int count)
    {
        int read = base.Read(buffer, offset, count);
        Interlocked.Add(ref owner.StreamBytes, read);
        return read;
    }
    public override int Read(Span<byte> buffer)
    {
        int read = base.Read(buffer);
        Interlocked.Add(ref owner.StreamBytes, read);
        return read;
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read = await base.ReadAsync(buffer, cancellationToken);
        Interlocked.Add(ref owner.StreamBytes, read);
        return read;
    }
    public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        int read = await base.ReadAsync(buffer, offset, count, cancellationToken);
        Interlocked.Add(ref owner.StreamBytes, read);
        return read;
    }
}

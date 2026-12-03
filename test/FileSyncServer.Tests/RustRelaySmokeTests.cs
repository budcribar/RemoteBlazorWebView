using System.Diagnostics;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using PeakSWC.RemoteWebView;

namespace FileSyncServer.Tests
{
    public sealed class RustOnlyFactAttribute : FactAttribute
    {
        public RustOnlyFactAttribute()
        {
            if (!Utilities.IsRust)
                Skip = "Runs only when Rust=true (RunTests.ps1 -Rust).";
        }
    }

    public class RustRelaySmokeTests
    {
        [RustOnlyFact]
        public async Task RustRelay_ServesHttpGrpcGrpcWebFileSyncAndControlHandoff()
        {
            using var serverProcess = Utilities.StartRustServer();
            var tempDir = Path.Combine(Path.GetTempPath(), $"rbwv-rust-smoke-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            try
            {
                await File.WriteAllTextAsync(
                    Path.Combine(tempDir, "index.html"),
                    "<!doctype html><html><head><base href=\"/\" /></head><body>hello</body></html>",
                    cts.Token);
                await File.WriteAllTextAsync(
                    Path.Combine(tempDir, "hello.txt"),
                    "hello from rust relay",
                    cts.Token);

                using var http = Utilities.Client();

                // 1. /health and /grpcbaseuri
                using (var health = await http.GetAsync("/health", cts.Token))
                {
                    health.StatusCode.Should().Be(HttpStatusCode.OK);
                }

                var grpcBaseJson = await http.GetStringAsync("/grpcbaseuri", cts.Token);
                using (var doc = JsonDocument.Parse(grpcBaseJson))
                {
                    doc.RootElement.GetProperty("grpcBaseUri").GetString().Should().Be(Utilities.GrpcServerUrl);
                }

                // 2. Register a session via WebViewIPC + ClientFileSyncManager over native gRPC
                using var grpcChannel = GrpcChannel.ForAddress(Utilities.GrpcServerUrl);
                var webViewClient = new WebViewIPC.WebViewIPCClient(grpcChannel);
                var sessionId = Guid.NewGuid();
                var sessionIdStr = sessionId.ToString();

                using var createCall = webViewClient.CreateWebView(
                    new CreateWebViewRequest
                    {
                        Id = sessionIdStr,
                        HtmlHostPath = "index.html",
                        Markup = "",
                        Group = "group",
                        HostName = Dns.GetHostName(),
                        Pid = Environment.ProcessId,
                        ProcessName = Process.GetCurrentProcess().ProcessName,
                        EnableMirrors = true,
                        ParticipantEvents = true
                    },
                    cancellationToken: cts.Token);

                await createCall.ResponseHeadersAsync.WaitAsync(cts.Token);

                var fileClient = new ClientFileSyncManager(
                    webViewClient,
                    sessionId,
                    "index.html",
                    new PhysicalFileProvider(tempDir),
                    _ => { },
                    NullLogger<ClientFileSyncManager>.Instance);
                fileClient.HandleServerRequests(cts.Token);

                // Wait until the session appears in GetIds
                var ids = await Utilities.GetIds();
                ids.Should().Contain(sessionIdStr);

                // 3. Static file fetch (200), missing file (404 exact body), and host page rewrite
                using (var okResp = await http.GetAsync($"/{sessionIdStr}/hello.txt", cts.Token))
                {
                    okResp.StatusCode.Should().Be(HttpStatusCode.OK);
                    (await okResp.Content.ReadAsStringAsync(cts.Token)).Should().Be("hello from rust relay");
                }

                using (var missingResp = await http.GetAsync($"/{sessionIdStr}/missing.txt", cts.Token))
                {
                    missingResp.StatusCode.Should().Be(HttpStatusCode.NotFound);
                    (await missingResp.Content.ReadAsStringAsync(cts.Token)).Should().Be("There is no content at missing.txt");
                }

                using (var appResp = await http.GetAsync($"/app/{sessionIdStr}", cts.Token))
                {
                    appResp.StatusCode.Should().Be(HttpStatusCode.OK);
                    var html = await appResp.Content.ReadAsStringAsync(cts.Token);
                    html.Should().Contain($"<base href=\"/{sessionIdStr}/\"");
                    html.Should().NotContain("window.RemoteBlazor.grpcHost");
                }

                // 4. ClientIPC via native gRPC (5002), gRPC-Web on HTTP port (5001), and gRPC-Web on gRPC port (5002)
                var nativeClientIpc = new ClientIPC.ClientIPCClient(grpcChannel);
                var nativeStatus = await nativeClientIpc.GetServerStatusAsync(new Empty(), cancellationToken: cts.Token);
                nativeStatus.ConnectionResponses.Should().ContainSingle(c => c.Id == sessionIdStr && c.TotalFilesRead >= 2 && c.TotalBytesRead > 0);

                using (var httpGrpcWebHandler = new GrpcWebHandler(GrpcWebMode.GrpcWebText, new HttpClientHandler()))
                using (var httpGrpcWebChannel = GrpcChannel.ForAddress(Utilities.HttpServerUrl, new GrpcChannelOptions { HttpHandler = httpGrpcWebHandler }))
                {
                    var httpStatus = await new ClientIPC.ClientIPCClient(httpGrpcWebChannel).GetServerStatusAsync(new Empty(), cancellationToken: cts.Token);
                    httpStatus.ConnectionResponses.Should().ContainSingle(c => c.Id == sessionIdStr);
                }

                using (var grpcGrpcWebHandler = new GrpcWebHandler(GrpcWebMode.GrpcWebText, new HttpClientHandler()))
                using (var grpcGrpcWebChannel = GrpcChannel.ForAddress(Utilities.GrpcServerUrl, new GrpcChannelOptions { HttpHandler = grpcGrpcWebHandler }))
                {
                    var grpcWebStatus = await new ClientIPC.ClientIPCClient(grpcGrpcWebChannel).GetServerStatusAsync(new Empty(), cancellationToken: cts.Token);
                    grpcWebStatus.ConnectionResponses.Should().ContainSingle(c => c.Id == sessionIdStr);
                }

                // 5. Cache toggle RPCs
                await Utilities.SetClientCache(true);
                (await Utilities.GetClientCache()).Should().BeTrue();
                await Utilities.SetClientCache(false);
                (await Utilities.GetClientCache()).Should().BeFalse();

                await Utilities.SetServerCache(true);
                (await Utilities.GetServerCache()).Should().BeTrue();
                await Utilities.SetServerCache(false);
                (await Utilities.GetServerCache()).Should().BeFalse();

                // 6. BrowserIPC over gRPC-Web on HTTP port (5001) + primary disconnect handoff back to owner
                using var browserWebHandler = new GrpcWebHandler(GrpcWebMode.GrpcWebText, new HttpClientHandler());
                using var browserChannel = GrpcChannel.ForAddress(Utilities.HttpServerUrl, new GrpcChannelOptions { HttpHandler = browserWebHandler });
                var browserClient = new BrowserIPC.BrowserIPCClient(browserChannel);

                var ownerId = Guid.NewGuid().ToString();
                var ownerKey = Guid.NewGuid().ToString("N");
                var remoteId = Guid.NewGuid().ToString();
                var remoteKey = Guid.NewGuid().ToString("N");

                using var ownerStream = browserClient.ReceiveMessage(
                    new ReceiveMessageRequest { Id = sessionIdStr, ClientId = ownerId, IsPrimary = true, IsOwner = true, ClientKey = ownerKey },
                    cancellationToken: cts.Token);

                using var remoteCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                using var remoteStream = browserClient.ReceiveMessage(
                    new ReceiveMessageRequest { Id = sessionIdStr, ClientId = remoteId, IsPrimary = false, IsOwner = false, ClientKey = remoteKey },
                    cancellationToken: remoteCts.Token);

                // Wait until both streams are registered and hand control to the remote user
                await Task.Delay(200, cts.Token);
                await browserClient.SetPrimaryAsync(
                    new SetPrimaryRequest { Id = sessionIdStr, ClientId = ownerId, Target = remoteId, ClientKey = ownerKey },
                    cancellationToken: cts.Token);

                // Disconnect the remote primary and verify control returns to the owner via primaryChanged
                remoteCts.Cancel();
                remoteStream.Dispose();

                var sawRemotePrimary = false;
                var sawOwnerReclaimed = false;
                while (await ownerStream.ResponseStream.MoveNext(cts.Token))
                {
                    var msg = ownerStream.ResponseStream.Current.Request;
                    if (msg == $"primaryChanged:{remoteId}")
                        sawRemotePrimary = true;
                    else if (sawRemotePrimary && msg == $"primaryChanged:{ownerId}")
                    {
                        sawOwnerReclaimed = true;
                        break;
                    }
                }
                sawOwnerReclaimed.Should().BeTrue("disconnecting the remote primary must broadcast primaryChanged back to the owner");

                // 7. Shutdown removes the session
                await Utilities.ShutdownAsync(sessionIdStr);
                (await Utilities.GetIds()).Should().NotContain(sessionIdStr);

                await fileClient.CloseAsync();
            }
            finally
            {
                if (!serverProcess.HasExited)
                {
                    serverProcess.Kill(entireProcessTree: true);
                    serverProcess.WaitForExit(5000);
                }
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}

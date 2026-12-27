using Microsoft.Extensions.Logging.Abstractions;
using PeakSWC.RemoteWebView;
using PeakSWC.RemoteWebView.RemoteStaticFiles;
using PeakSWC.RemoteWebView.Services;
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Channels;
using System.Threading.Tasks;
using Xunit;

namespace StaticContentCache.Tests;

public class CacheSettingsPersistenceTests
{
    [Fact]
    public void ResolvePath_respects_precedence_and_opt_out()
    {
        Assert.Equal(
            "/custom/cache.json",
            RemoteFilesCacheSettingsStore.ResolvePath("/custom/cache.json", "/data", "/vol", defaultDataDirExists: true));
        Assert.Null(RemoteFilesCacheSettingsStore.ResolvePath("none", "/data", "/vol", defaultDataDirExists: true));
        Assert.Null(RemoteFilesCacheSettingsStore.ResolvePath("OFF", "/data", "/vol", defaultDataDirExists: true));
        Assert.Equal(
            Path.Combine("/var/lib/rwv", "cache-settings.json"),
            RemoteFilesCacheSettingsStore.ResolvePath(null, "/var/lib/rwv", "/vol", defaultDataDirExists: true));
        Assert.Equal(
            Path.Combine("/vol", "cache-settings.json"),
            RemoteFilesCacheSettingsStore.ResolvePath(null, null, "/vol", defaultDataDirExists: true));
        Assert.Equal(
            "/data/cache-settings.json",
            RemoteFilesCacheSettingsStore.ResolvePath(null, null, null, defaultDataDirExists: true));
        Assert.Null(RemoteFilesCacheSettingsStore.ResolvePath(null, null, null, defaultDataDirExists: false));
    }

    [Fact]
    public void Save_and_ApplyPersisted_roundtrip_and_fallback_on_corrupt_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rwv-cache-test-{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "nested", "cache-settings.json");
        try
        {
            var initial = new RemoteFilesOptions { CacheSettingsPath = path, UseServerCache = false, UseClientCache = true };
            Assert.False(RemoteFilesCacheSettingsStore.ApplyPersisted(initial, NullLogger.Instance));
            Assert.False(initial.UseServerCache);
            Assert.True(initial.UseClientCache);

            initial.UseServerCache = true;
            initial.UseClientCache = false;
            Assert.True(RemoteFilesCacheSettingsStore.TrySave(initial, NullLogger.Instance));

            var reloaded = new RemoteFilesOptions { CacheSettingsPath = path, UseServerCache = false, UseClientCache = true };
            Assert.True(RemoteFilesCacheSettingsStore.ApplyPersisted(reloaded, NullLogger.Instance));
            Assert.True(reloaded.UseServerCache);
            Assert.False(reloaded.UseClientCache);

            // Corrupt JSON falls back to defaults rather than throwing.
            File.WriteAllText(path, "{not-valid-json");
            var fallback = new RemoteFilesOptions { CacheSettingsPath = path, UseServerCache = true, UseClientCache = false };
            Assert.False(RemoteFilesCacheSettingsStore.ApplyPersisted(fallback, NullLogger.Instance));
            Assert.True(fallback.UseServerCache);
            Assert.False(fallback.UseClientCache);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task SetCache_persists_settings_for_next_startup()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"rwv-ipc-cache-test-{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "cache-settings.json");
        try
        {
            var files = new RemoteFilesOptions { CacheSettingsPath = path, UseServerCache = false, UseClientCache = false };
            var ipc = new ClientIPCService(
                NullLogger<ClientIPCService>.Instance,
                new ConcurrentDictionary<string, Channel<string>>(),
                new ConcurrentDictionary<string, TaskCompletionSource<ServiceState>>(),
                new MockUserService(),
                files);

            await ipc.SetCache(new CacheRequest { EnableServerCache = true }, new TestServerCallContext());
            await ipc.SetCache(new CacheRequest { EnableClientCache = true }, new TestServerCallContext());

            var afterRestart = new RemoteFilesOptions { CacheSettingsPath = path, UseServerCache = false, UseClientCache = false };
            Assert.True(RemoteFilesCacheSettingsStore.ApplyPersisted(afterRestart, NullLogger.Instance));
            Assert.True(afterRestart.UseServerCache);
            Assert.True(afterRestart.UseClientCache);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class TestServerCallContext : Grpc.Core.ServerCallContext
    {
        protected override string MethodCore => "/webview.ClientIPC/SetCache";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "ipv4:127.0.0.1:0";
        protected override DateTime DeadlineCore => DateTime.MaxValue;
        protected override Grpc.Core.Metadata RequestHeadersCore { get; } = new();
        protected override System.Threading.CancellationToken CancellationTokenCore => default;
        protected override Grpc.Core.Metadata ResponseTrailersCore { get; } = new();
        protected override Grpc.Core.Status StatusCore { get; set; }
        protected override Grpc.Core.WriteOptions? WriteOptionsCore { get; set; }
        protected override Grpc.Core.AuthContext AuthContextCore => new(null, new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<Grpc.Core.AuthProperty>>());
        protected override Grpc.Core.ContextPropagationToken CreatePropagationTokenCore(Grpc.Core.ContextPropagationOptions? options) => throw new NotSupportedException();
        protected override Task WriteResponseHeadersAsyncCore(Grpc.Core.Metadata responseHeaders) => Task.CompletedTask;
    }
}

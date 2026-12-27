using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Text.Json;

namespace PeakSWC.RemoteWebView.RemoteStaticFiles
{
    /// <summary>
    /// Persists <see cref="RemoteFilesOptions.UseServerCache"/> and <see cref="RemoteFilesOptions.UseClientCache"/>
    /// to a small JSON file so runtime <c>SetCache</c> toggles survive relay restarts.
    /// Uses <see cref="Utf8JsonWriter"/> and <see cref="JsonDocument"/> so it is fully Native AOT / trim safe.
    /// </summary>
    public static class RemoteFilesCacheSettingsStore
    {
        private static readonly object WriteGate = new();

        public static string? ResolvePath(
            string? explicitPath,
            string? dataDir = null,
            string? railwayVolumeMountPath = null,
            bool? defaultDataDirExists = null)
        {
            var trimmedExplicit = explicitPath?.Trim();
            if (!string.IsNullOrEmpty(trimmedExplicit))
            {
                if (trimmedExplicit.Equals("none", StringComparison.OrdinalIgnoreCase)
                    || trimmedExplicit.Equals("off", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
                return trimmedExplicit;
            }

            var dir = !string.IsNullOrWhiteSpace(dataDir) ? dataDir.Trim()
                : !string.IsNullOrWhiteSpace(railwayVolumeMountPath) ? railwayVolumeMountPath.Trim()
                : null;
            if (!string.IsNullOrEmpty(dir))
            {
                return Path.Combine(dir, "cache-settings.json");
            }

            var hasDefaultData = defaultDataDirExists ?? (!OperatingSystem.IsWindows() && Directory.Exists("/data"));
            return hasDefaultData ? "/data/cache-settings.json" : null;
        }

        public static string? ResolvePathFromEnvironment(string? configuredPath)
        {
            var explicitPath = !string.IsNullOrWhiteSpace(configuredPath)
                ? configuredPath
                : Environment.GetEnvironmentVariable("REMOTEWEBVIEW_CACHE_SETTINGS_PATH");
            return ResolvePath(
                explicitPath,
                Environment.GetEnvironmentVariable("REMOTEWEBVIEW_DATA_DIR"),
                Environment.GetEnvironmentVariable("RAILWAY_VOLUME_MOUNT_PATH"));
        }

        public static bool ApplyPersisted(RemoteFilesOptions options, ILogger? logger = null)
        {
            ArgumentNullException.ThrowIfNull(options);
            var path = options.CacheSettingsPath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return false;
            }

            try
            {
                using var stream = File.OpenRead(path);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                if (doc.RootElement.TryGetProperty("useServerCache", out var serverProp)
                    && (serverProp.ValueKind == JsonValueKind.True || serverProp.ValueKind == JsonValueKind.False))
                {
                    options.UseServerCache = serverProp.GetBoolean();
                }

                if (doc.RootElement.TryGetProperty("useClientCache", out var clientProp)
                    && (clientProp.ValueKind == JsonValueKind.True || clientProp.ValueKind == JsonValueKind.False))
                {
                    options.UseClientCache = clientProp.GetBoolean();
                }

                logger?.LogInformation(
                    "Loaded persisted relay cache settings from {Path} (server={ServerCache}, client={ClientCache})",
                    path, options.UseServerCache, options.UseClientCache);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger?.LogWarning(ex, "Failed to load persisted relay cache settings from {Path}; using defaults.", path);
                return false;
            }
        }

        public static bool TrySave(RemoteFilesOptions options, ILogger? logger = null)
        {
            ArgumentNullException.ThrowIfNull(options);
            var path = options.CacheSettingsPath;
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            lock (WriteGate)
            {
                var tmpPath = $"{path}.tmp.{Environment.ProcessId}";
                try
                {
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    using (var fs = new System.IO.FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    using (var writer = new Utf8JsonWriter(fs))
                    {
                        writer.WriteStartObject();
                        writer.WriteBoolean("useServerCache", options.UseServerCache);
                        writer.WriteBoolean("useClientCache", options.UseClientCache);
                        writer.WriteEndObject();
                    }

                    File.Move(tmpPath, path, overwrite: true);
                    logger?.LogInformation(
                        "Persisted relay cache settings to {Path} (server={ServerCache}, client={ClientCache})",
                        path, options.UseServerCache, options.UseClientCache);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    logger?.LogWarning(ex, "Failed to persist relay cache settings to {Path}.", path);
                    return false;
                }
            }
        }
    }
}

using System.Net;
using PeakSWC.RemoteWebView;

var argsByName = args
    .Where(arg => arg.StartsWith("--", StringComparison.Ordinal))
    .Select(arg => arg[2..].Split('=', 2))
    .ToDictionary(pair => pair[0], pair => pair.Length > 1 ? pair[1] : "true", StringComparer.OrdinalIgnoreCase);

int Port(string name) => argsByName.TryGetValue(name, out var value) && int.TryParse(value, out var port) ? port : 0;
bool clientCache = argsByName.TryGetValue("client-cache", out var cache) && bool.TryParse(cache, out var enabled) && enabled;

var serverOptions = new RemoteWebViewServerOptions
{
    Address = IPAddress.Loopback,
    Port = Port("http-port"), // one HTTPS port (the server's own certificate) for browsers and the gRPC client
    MaxClients = 1000,
};
serverOptions.Configuration["RemoteFilesOptions:UseClientCache"] = clientCache.ToString();
serverOptions.Configuration["FileWatcher:Enabled"] = "true";

await using var server = await RemoteWebViewServer.StartAsync(serverOptions);
Console.WriteLine($"{{\"server\":\"dotnet-aot\",\"http\":\"{server.BaseUri}\",\"grpc\":\"{server.BaseUri}\",\"certificate\":\"{server.CertificateHash}\",\"clientCache\":{clientCache.ToString().ToLowerInvariant()}}}");
Console.Out.Flush();
await server.WaitForShutdownAsync();

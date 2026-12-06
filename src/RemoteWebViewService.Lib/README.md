# PeakSWC.RemoteWebViewService.Lib

The RemoteWebViewService as a library. The same code that runs as `RemoteWebViewService.exe` (and in the
Railway container) can be hosted inside your own process, for example a WPF or WinForms app that shows its
RemoteBlazorWebView UI in a local browser or a WebView2 iframe without a separate server process.

## Embedded (in-process)

```csharp
using PeakSWC.RemoteWebView;

// Loopback, one HTTPS port (its own certificate), free port. Returns once Kestrel is listening; does not block.
await using var server = await RemoteWebViewServer.StartAsync(new RemoteWebViewServerOptions
{
    MaxClients = 1,
    FrameAncestors = ["'self'", "https://host.example"],   // optional
    ConfigureLogging = lb => lb.AddDebug(),                 // optional; default is silent
});

TrustedServerCertificates.Add(server.CertificateHash); // the server's own self-signed certificate (RemoteWebView package)
blazorWebView.ServerUri = server.BaseUri;      // browsers and the native gRPC client: https://127.0.0.1:<port>/
// The page for a client is new Uri(server.BaseUri, $"app/{blazorWebView.Id}")

await server.StopAsync();                      // or dispose
```

- `Port = 0` (the default) binds a free port; read the real one from `server.Port` / `server.BaseUri`.
- Always HTTPS on one port: ALPN gives browsers HTTP/1.1 (and gRPC-Web) and the native gRPC client HTTP/2. Plain HTTP
  can't do both on one port, and the client's two-way streams can't use gRPC-Web, so there is no plain-HTTP mode.
- By default the server makes a fresh self-signed certificate for its loopback address each start. Nothing trusts it
  except clients told `server.CertificateHash`: `TrustedServerCertificates.Add(hash)` makes the native client, its health
  check and a RemoteBlazorWebView WPF window's WebView2 (for a page that frames the relay) accept it; another process,
  such as a `RemoteComponentHost`, gets it as `RemoteComponentHostOptions.ServerCertificateHash`; `server.CreateHttpHandler()`
  gives an `HttpClient` handler that accepts it. Set `UseHttps = true` for the ASP.NET Core development certificate
  (browsers that trust it, e.g. a page opened in the user's browser) or `Certificate` for your own.
- The embedded host does not change the current directory or thread pool, does not read the host app's
  `appsettings.json` or environment variables, and does not hook Ctrl+C or process exit.
- `MaxClients` limits concurrent RemoteWebView clients (a new `CreateWebView` gets 503 / `Unavailable`);
  browser requests for connected clients are never blocked. With `MaxClients = 1` the client-list and
  file-watcher services are not mapped. The agent hub (`doc/Agents.md`) is never mapped when embedded.
- `FrameAncestors` adds `Content-Security-Policy: frame-ancestors ...` to HTML responses and rejects
  cross-origin script calls whose `Origin` is not listed. Same-origin calls are always allowed.

## Experimental: agent registry

The agent registry (`AgentHub` / `AgentAdmin`, see `doc/Agents.md` in the repository) is **experimental** and may change or be
removed in any release. Its public types are marked `[Experimental("RWV001")]`, so using them produces compiler diagnostic
`RWV001`; add `<NoWarn>$(NoWarn);RWV001</NoWarn>` to opt in. The rest of this package is not affected.

## Standalone

```csharp
RemoteWebViewServer.Run(args);   // what RemoteWebViewService.exe does
RemoteWebViewServer.Run(5001, maxNumClients: 1, frameAncestors: ["'self'"]);   // blocking, HTTPS on loopback
```

## Two-way voice for WPF sessions

Set `BlazorWebView.EnableVoice = true` before setting `HostPage`. Use HTTPS for the browser and host connections, and deploy a relay built with voice support. Open the controller through `/app/{id}` to get its one-time voice grant. In deployments without sign-in, treat the controller link as a credential. Mirror pages have no voice controls or grant.

The controller can request a call. The person at the PC accepts or declines in a separate local WebView2 window. Both sides can mute or hang up, and closing either endpoint ends the call. Voice uses the default input and output devices. The relay forwards call setup messages and WebRTC carries audio directly or through TURN.

Configure `Voice__StunUrl` for STUN and `Voice__TurnUrl` with `Voice__TurnSecret` for a TURN server that supports shared-secret credentials. For example, use `turns:turn.example.com:443?transport=tcp` for a TURN TLS listener on port 443. Keep the TURN secret on the relay. Configure the HTTPS proxy to forward WebSocket upgrades and preserve the public Host header on `/voice/{id}/signal`.

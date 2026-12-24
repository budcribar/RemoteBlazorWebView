# App messages: call your app from your own services

Your RemoteBlazorWebView app is already connected to the relay so people can use it from a browser. App messages let your other
code, such as a back end, a bot, an AI tool or a test, use that same connection to ask the app to do things. There's no port to
open on the PC, no second channel and no clicking through the UI. Nobody needs control of the app, and the person using it isn't
interrupted.

This package is a source generator. Add it to the app **and** to each project that calls the app (a caller doesn't need any other
RemoteBlazorWebView package).

## 1. Describe what the app can do

Write the contract once, as an interface, and share the file between the app and its callers:

```csharp
using System.Text.Json.Serialization;
using PeakSWC.RemoteWebView.AppMessages;

public record RefreshRequest(string Store);
public record RefreshReply(int Orders);

[JsonSerializable(typeof(RefreshRequest))]
[JsonSerializable(typeof(RefreshReply))]
internal partial class OrderJson : JsonSerializerContext;

[AppMessageContract(typeof(OrderJson))]
public interface IOrderCommands
{
    [AppMessage("orders.refresh", 1)]
    Task<RefreshReply> RefreshAsync(RefreshRequest request, CancellationToken cancellationToken);
}
```

Each method is one message, `Task<TReply> Name(TRequest request, CancellationToken cancellationToken)`. Its name and version
travel as `orders.refresh@1`; change a request or reply in a way old callers can't read, and add version 2 beside it.

## 2. Answer it in the app

Implement the interface and register it once on the control (WPF, WinForms or Photino):

```csharp
webView.AppMessages.MapOrderCommands(new OrderCommands(orders));
```

Handlers run on a background thread, never the UI thread: use the control's Dispatcher for UI work. To answer with an error code
instead of a result, throw `AppMessageException("busy", "Already refreshing.")`.

## 3. Call it

```csharp
var relay = new AppMessageIPC.AppMessageIPCClient(channel);         // from webview.proto
var app = new OrderCommandsClient(new GrpcAppMessageSender(relay, sessionId));
var reply = await app.RefreshAsync(new RefreshRequest("north"), ct);
```

`GrpcAppMessageSender` is generated when the project has the `AppMessageIPC` client (compile `webview.proto` with
`GrpcServices="Client"`). Any other transport works too: implement `IAppMessageSender`.

## What you get

- **Request and reply.** Every call gets one answer, or an `AppMessageFailedException` whose `Code` says why: `timeout`,
  `app_disconnected`, `unknown_command`, `handler_failed`, `invalid_argument`, `not_allowed`, `not_found`, or one the app chose.
- **Signed-in callers only.** The relay checks the caller the same way it checks people opening the app, and tells the app who asked.
- **Typed end to end.** The generator writes the client, the app wiring and the message names (`OrderCommandsMessages`).
  Mistakes are build errors: a method of the wrong shape, a bad or repeated name, a type missing from the JSON context. It uses
  your JsonSerializerContext, so trimming and AOT keep working.
- **Blazor isn't touched.** Messages travel beside the UI on the app's connection to the relay. On WPF and WinForms, setting
  `blazorWebView.DeferLocalWebView = true` before `HostPage` lets a hidden/tray app answer app messages without starting
  local Edge WebView2 until the window is actually shown.

**Long jobs:** reply as soon as the job starts (for example with a run id) and add a status message to check on it later. The
relay waits 30 seconds for a reply by default, 5 minutes at most.

**Requires:** the app and the relay on RemoteBlazorWebView 11.0.0.4 or newer.

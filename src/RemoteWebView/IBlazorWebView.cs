using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace PeakSWC.RemoteWebView
{
    public interface IBlazorWebView
    {
        public event EventHandler<ConnectedEventArgs>? Connected;
        public event EventHandler<DisconnectedEventArgs>? Disconnected;
        public event EventHandler<RefreshedEventArgs>? Refreshed;
        public event EventHandler<ReadyToConnectEventArgs>? ReadyToConnect;
        public void FireConnected(ConnectedEventArgs args);
        public void FireDisconnected(DisconnectedEventArgs args);
        public void FireRefreshed(RefreshedEventArgs args);
        public void FireReadyToConnect(ReadyToConnectEventArgs args);
        /// <summary>Raises ParticipantsChanged on the control. The default does nothing (controls without the event).</summary>
        public void FireParticipantsChanged(ParticipantsChangedEventArgs args) { }
        /// <summary>
        /// A remote browser is waiting for the app's own page, which a control with a deferred local WebView has not loaded yet.
        /// The default does nothing (controls that never defer it).
        /// </summary>
        public void FireLocalPageNeeded() { }
        public Uri? ServerUri { get; set; }
        public string Group { get; set; }
        public Guid Id { get; set; }
        public bool EnableMirrors { get; set; }

        /// <summary>Secret for this app's own owner page; sent to the relay with CreateWebView. Empty: none (see OwnerAccess on the relay).</summary>
        public string OwnerKey { get => string.Empty; set { _ = value; } }

        public uint PingIntervalSeconds { get; set; }

        /// <summary>
        /// The app messages this app answers (callers reach it through the relay's AppMessageIPC.Send). Null: the app answers
        /// none, and every app message gets "unknown_command".
        /// </summary>
        public AppMessageHandlers? AppMessages => null;

        public string Markup { get; set; }

        /// <summary>
        /// Same contract as MAUI <c>BlazorWebView.StaticContentCacheControlProvider</c>.
        /// The callback receives the app-relative request URI and the content type the remote service will send.
        /// A null provider leaves the existing remote cache headers unchanged. A provider that returns null,
        /// empty, or whitespace selects <c>no-cache, max-age=0, must-revalidate, no-store</c>.
        /// A value longer than 1024 characters, or one that contains a carriage return or line feed, also selects that default.
        /// </summary>
        Func<BlazorWebViewStaticContentRequest, string?>? StaticContentCacheControlProvider { get; set; }

        public void Restart();

        /// <summary>
        /// Called on a background thread when a restart was requested (the Refreshed event) but the UI thread did not
        /// respond within a few seconds, so Refreshed could not be raised. Set it to restart the app without the UI
        /// thread: start the new copy, then end this process (a window cannot be closed from here). Unset (the default),
        /// a restart request to an app whose UI thread is stuck does nothing.
        /// </summary>
        public Action? RestartWhenUnresponsive { get => null; set { _ = value; } }
        
        public void NavigateToString(string htmlContent);

        public Task WaitForInitializationComplete();

        public CoreWebView2CookieManager CookieManager {get;}
    }
}

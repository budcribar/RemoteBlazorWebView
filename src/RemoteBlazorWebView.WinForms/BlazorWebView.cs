using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.AspNetCore.Components.WebView.WebView2;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Web.WebView2.Core;
using PeakSWC.RemoteWebView;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using WebView2Control = Microsoft.Web.WebView2.WinForms.WebView2;

namespace PeakSWC.RemoteBlazorWebView.WindowsForms
{
    public partial class BlazorWebView : BlazorWebViewFormBase, IBlazorWebView
    {
        public CoreWebView2CookieManager CookieManager => WebView?.CoreWebView2?.CookieManager!;
        private bool IsRefreshing { get; set; } = false;
        private bool _deferLocalWebView;
        private bool _deferredStartQueued;

        public override IFileProvider CreateFileProvider(string contentRootDir) => RemoteWebView.RemoteWebView.CreateFileProvider(contentRootDir, HostPage);

        private Uri? _serverUri;

        /// <summary>
        /// Uri of the RemoteWebView service.
        /// This property must be set to a valid value for the Blazor components to start.
        /// </summary>

        [TypeConverter(typeof(UriTypeConverter))]
        [Category("Behavior")]
        [Description(@"Uri of the RemoteWebView service.")]
        public Uri? ServerUri
        {
            get => _serverUri;
            set
            {
                if (RequiredStartupPropertiesSet)
                    throw new ArgumentException("ServerUri must be set before HostPage");
                _serverUri = value;
                Invalidate();
            }
        }

        private Guid id = Guid.Empty;

        [Category("Behavior")]
        [Description(@"Id of the connection to the server")]
        [DefaultValue(null)]
        public Guid Id
        {
            get
            {
                if (id == Guid.Empty)
                    throw new Exception("Id not initialized");

                return id;
            }
            set
            {
                if (RequiredStartupPropertiesSet)
                    throw new ArgumentException("Id must be set before HostPage");
                if (value == Guid.Empty)
                    id = Guid.NewGuid();
                else
                    id = value;
            }
        }

        private void ResetServerUri() => ServerUri = new Uri("https://localhost:5001");

        private bool ShouldSerializeServerUri() => ServerUri != null;

        private string _group = "test";

        public void FireConnected(ConnectedEventArgs args)
		{
            Invoke(() => Connected?.Invoke(this, args));
		}

        public void FireDisconnected(DisconnectedEventArgs args)
        {
            if (!IsRefreshing)
                Invoke(() => Disconnected?.Invoke(this, args));
        }

        public void FireRefreshed(RefreshedEventArgs args)
        {
            IsRefreshing = true;
            Invoke(() => Refreshed?.Invoke(this, args));
        }

        public void FireReadyToConnect(ReadyToConnectEventArgs args)
        {
            Invoke(() => ReadyToConnect?.Invoke(this, args));
        }

        public void FireParticipantsChanged(ParticipantsChangedEventArgs args)
        {
            Invoke(() => ParticipantsChanged?.Invoke(this, args));
        }

        /// <summary>Someone joined or left the shared session, or control moved. Needs relay 10.0.15 or later.</summary>
        public event EventHandler<ParticipantsChangedEventArgs>? ParticipantsChanged;

        public void FireLocalPageNeeded()
        {
            Invoke(() =>
            {
                if (!IsLocalWebViewDeferred) return;
                LocalPageNeeded?.Invoke(this, EventArgs.Empty);
                _ = EnsureLocalWebViewAsync();
            });
        }

        /// <summary>
        /// Raised while <see cref="DeferLocalWebView"/> is holding back the local WebView2 and a remote browser asks to see the
        /// session, which it can do only once this app's own page has loaded. May be raised again while the browser waits.
        /// The control then
        /// starts WebView2 by itself; the form does not have to be shown.
        /// </summary>
        public event EventHandler? LocalPageNeeded;


        public event EventHandler<ConnectedEventArgs>? Connected;
        public event EventHandler<DisconnectedEventArgs>? Disconnected;
        public event EventHandler<RefreshedEventArgs>? Refreshed;
        public event EventHandler<ReadyToConnectEventArgs>? ReadyToConnect;

        /// <summary>
        /// Group that the user is a member of when signed in
        /// This property must be set to a valid value for the Blazor components to start.
        /// </summary>
        /// 

        private uint _pingIntervalSeconds = 30;
        [Category("Behavior")]
        [Description(@"Ping interval in seconds")]
        public uint PingIntervalSeconds
        {
            get => _pingIntervalSeconds;
            set
            {
                if (RequiredStartupPropertiesSet)
                    throw new ArgumentException("PingIntervalSeconds must be set before HostPage");
                _pingIntervalSeconds = value;
                Invalidate();
            }
        }
        private void ResetPingIntervalSeconds() => _pingIntervalSeconds = 30;
        private bool ShouldSerializePingIntervalSeconds() => _pingIntervalSeconds != 30;


        [Category("Behavior")]
        [Description(@"Group associated with the user.")]
        public string Group
        {
            get => _group;
            set
            {
                if (RequiredStartupPropertiesSet)
                    throw new ArgumentException("Group must be set before HostPage");
                _group = value;
                Invalidate();
            }
        }
        private void ResetGroup() => _group = "test";
        private bool ShouldSerializeGroup() => _group != "test";
       
        /// <summary>
        /// Markup that is used to identify the client
        /// This property must be set to a valid value for the Blazor components to start.
        /// </summary>

        [Category("Behavior")]
        [Description(@"Html markup associated with the client.")]
        public string Markup
        {
            get => _markup;
            set
            {
                if (RequiredStartupPropertiesSet)
                    throw new ArgumentException("Markup must be set before HostPage");
                _markup = value;
                Invalidate();
            }
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Func<BlazorWebViewStaticContentRequest, string?>? StaticContentCacheControlProvider { get; set; } = StaticContentCacheControl.DefaultProvider;
        private string _markup = "";
        private void ResetMarkup() => _markup = "";
        private bool ShouldSerializeMarkup() => _markup != "";

        private bool _enableMirrors = false;
        private void ResetEnableMirrors() => _enableMirrors = false;
        private bool ShouldSerializeEnableMirrors() => _enableMirrors;

        /// <summary>
        /// Enable GUI mirroring 
        /// </summary>

        [Category("Behavior")]
        [Description(@"Enable GUI Mirroring")]
        /// <summary>
        /// Secret the relay uses to recognise this app's own owner page (/app/{id}?role=owner&amp;key=...). Set it, and open that
        /// page with it, for a shared session; the source generator does both for ShareControl. Empty: ?role=owner is trusted.
        /// </summary>
        [System.ComponentModel.Browsable(false)]
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public string OwnerKey { get; set; } = string.Empty;

        /// <summary>
        /// The app messages this app answers: register a handler per name with Handle. Callers (an admin site, a bot, a test)
        /// reach it through the relay's AppMessageIPC.Send; nobody needs control of the app and Blazor is not involved.
        /// </summary>
        [System.ComponentModel.Browsable(false)]
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
        public AppMessageHandlers AppMessages { get; } = new();

        public bool EnableMirrors
        {
            get => _enableMirrors;
            set
            {
                if (RequiredStartupPropertiesSet)
                    throw new ArgumentException("EnableMirrors must be set before HostPage");
                _enableMirrors = value;
                Invalidate();
            }
        }

        [Category("Behavior")]
        [DefaultValue(null)]
        [Description(@"Path to the host page within the application's static files. Example: wwwroot\index.html.")]
        public override string? HostPage
        {
            get => base.HostPage;
            set
            {
                var markup = Markup;
                // Set a default Markup if necessary
                if (ServerUri != null && Id != Guid.Empty && string.IsNullOrEmpty(markup))
                    Markup = RemoteWebView.RemoteWebView.GenMarkup(ServerUri, Id);

                base.HostPage = value;  
            }
        }

        /// <summary>
        /// When <see langword="true"/> in remote mode (<see cref="ServerUri"/> set), starts the remote relay session and
        /// <see cref="AppMessages"/> without creating or initializing the local Edge WebView2 process while the control is
        /// not visible (for example, a tray app whose <c>Form.Show()</c> has not been called yet). Local WebView2 initializes
        /// automatically when the control becomes visible (replaying any queued <see cref="NavigateToUrl"/> or
        /// <see cref="NavigateToString"/> call), or on demand via <see cref="EnsureLocalWebViewAsync"/>. Ignored in local mode.
        /// </summary>
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool DeferLocalWebView
        {
            get => _deferLocalWebView;
            set
            {
                if (_deferLocalWebView == value) return;
                _deferLocalWebView = value;
                if (!value && WebViewManager is { IsLocalWebViewDeferred: true })
                {
                    _ = EnsureLocalWebViewAsync();
                }
            }
        }

        /// <summary>True when the remote session is running with local WebView2 initialization still deferred.</summary>
        [Browsable(false)]
        public bool IsLocalWebViewDeferred => WebViewManager?.IsLocalWebViewDeferred ?? _deferLocalWebView;

        /// <summary>True once the local WebView2 has finished initializing.</summary>
        [Browsable(false)]
        public bool IsLocalWebViewInitialized => WebViewManager?.IsLocalWebViewInitialized ?? false;

        /// <summary>
        /// Initializes the local WebView2 on demand after starting with <see cref="DeferLocalWebView"/> enabled, replaying
        /// any pending <see cref="NavigateToUrl"/> or <see cref="NavigateToString"/> call once ready.
        /// </summary>
        public Task<bool> EnsureLocalWebViewAsync()
        {
            _deferLocalWebView = false;
            if (WebViewManager is not null)
            {
                return WebViewManager.EnsureLocalWebViewAsync(WebView);
            }
            if (RequiredStartupPropertiesSet)
            {
                base.StartWebViewCoreIfPossible();
                if (WebViewManager is not null)
                {
                    return WebViewManager.EnsureLocalWebViewAsync(WebView);
                }
            }
            return Task.FromResult(false);
        }

        protected override bool RequiredStartupPropertiesSet =>
            (Created || (_deferLocalWebView && ServerUri != null)) &&
            WebView != null &&
            HostPage != null &&
            Services != null;

        protected override void StartWebViewCoreIfPossible()
        {
            if (IsAncestorSiteInDesignMode)
            {
                return;
            }
            if (_deferLocalWebView && ServerUri != null && RequiredStartupPropertiesSet)
            {
                // Visible alone is also true for a control that has no parent yet, so it counts only once the control is created.
                // A control added to a form that is already open gets here (OnCreateControl) without a VisibleChanged.
                if (Created && Visible)
                {
                    _ = EnsureLocalWebViewAsync();
                    return;
                }
                if (WebViewManager != null) return;
                if (_deferredStartQueued) return;
                _deferredStartQueued = true;
                if (!IsHandleCreated)
                {
                    CreateHandle();
                }
                BeginInvoke(new Action(() =>
                {
                    _deferredStartQueued = false;
                    if (!IsDisposed && WebViewManager == null)
                    {
                        base.StartWebViewCoreIfPossible();
                    }
                }));
                return;
            }
            base.StartWebViewCoreIfPossible();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible && _deferLocalWebView && ServerUri != null && !IsAncestorSiteInDesignMode)
            {
                _ = EnsureLocalWebViewAsync();
            }
        }

        public override WebView2WebViewManager CreateWebViewManager(WebView2Control webview, IServiceProvider services, Dispatcher dispatcher, IFileProvider fileProvider, JSComponentConfigurationStore store, string hostPageRelativePath,string hostPagePathWithinFileProvider, Action<UrlLoadingEventArgs> externalNavigationStarting, Action<BlazorWebViewInitializingEventArgs> blazorWebViewInitializing, Action<BlazorWebViewInitializedEventArgs> blazorWebViewInitialized, ILogger logger)
        {
            if (ServerUri == null)
                 return new WebView2WebViewManager(webview, services, dispatcher, fileProvider,store, hostPageRelativePath, hostPagePathWithinFileProvider, externalNavigationStarting,blazorWebViewInitializing,blazorWebViewInitialized,logger);
            else
                 return new RemoteWebView2Manager(this, webview, services, dispatcher, fileProvider, store,hostPageRelativePath, hostPagePathWithinFileProvider, externalNavigationStarting, blazorWebViewInitializing, blazorWebViewInitialized, logger, deferWebViewInit: _deferLocalWebView);
        }

        public void Restart() => RemoteWebView.RemoteWebView.Restart(this);

        /// <inheritdoc cref="IBlazorWebView.RestartWhenUnresponsive"/>
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)] // set in code, never by the designer
        public Action? RestartWhenUnresponsive { get; set; }

        public void NavigateToString(string htmlContent) => WebViewManager.NavigateToString(htmlContent);

        /// <summary>
        /// Loads a page in this control's own WebView, waiting until the WebView is initialized (unlike CoreWebView2.Navigate,
        /// which is a no-op before then). For the relay's session pages, e.g. an owner surface showing the controlling /app page.
        /// </summary>
        public void NavigateToUrl(Uri url) => WebViewManager.NavigateToUrl(url);

        public Task WaitForInitializationComplete() => Task.CompletedTask;
    }
}

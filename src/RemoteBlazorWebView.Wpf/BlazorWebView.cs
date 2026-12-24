using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebView.WebView2;
using Microsoft.Extensions.FileProviders;
using PeakSWC.RemoteWebView;
using System;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using IWebView2 = Microsoft.Web.WebView2.Wpf.IWebView2;
using Microsoft.AspNetCore.Components.WebView;
using System.Runtime.CompilerServices;
using Microsoft.Web.WebView2.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace PeakSWC.RemoteBlazorWebView.Wpf
{

    public class BlazorWebView : BlazorWebViewBase, IBlazorWebView, IVoiceHost
    {
        public BlazorWebView()
        {
            IsVisibleChanged += OnIsVisibleChanged;
        }

        public CoreWebView2CookieManager CookieManager => WebView?.CoreWebView2?.CookieManager!;
        private bool IsRefreshing { get; set; } = false;
        private bool _deferLocalWebView;
        private bool _deferredStartQueued;
        private bool _voicePendingOnInit;

        private ILogger<BlazorWebViewBase> Logger => Services.GetService<ILogger<BlazorWebViewBase>>() ?? NullLogger<BlazorWebViewBase>.Instance;

        #region Properties

        public static readonly DependencyProperty UriProperty = DependencyProperty.Register(
            name: nameof(ServerUri),
            propertyType: typeof(Uri),
            ownerType: typeof(BlazorWebView),
            typeMetadata: new PropertyMetadata(OnServerUriPropertyChanged));

        public static readonly DependencyProperty PingIntervalSecondsProperty = DependencyProperty.Register(
        name: nameof(PingIntervalSeconds),
        propertyType: typeof(uint),
        ownerType: typeof(BlazorWebView),
        typeMetadata: new PropertyMetadata(30U, OnPingIntervalSecondsPropertyChanged));


        public static readonly DependencyProperty GroupProperty = DependencyProperty.Register(
                   name: nameof(Group),
                   propertyType: typeof(string),
                   ownerType: typeof(BlazorWebView),
                   typeMetadata: new PropertyMetadata("test", OnGroupPropertyChanged));

        public static readonly DependencyProperty MarkupProperty = DependencyProperty.Register(
                  name: nameof(Markup),
                  propertyType: typeof(string),
                  ownerType: typeof(BlazorWebView),
                  typeMetadata: new PropertyMetadata(OnMarkupPropertyChanged));

        public static readonly DependencyProperty EnableMirrorsProperty = DependencyProperty.Register(
                 name: nameof(EnableMirrors),
                 propertyType: typeof(bool),
                 ownerType: typeof(BlazorWebView),
                 typeMetadata: new PropertyMetadata(OnEnableMirrorsPropertyChanged));
        #endregion

        public Uri? ServerUri
        {
            get => (Uri?)GetValue(UriProperty);
            set => SetValue(UriProperty, value);
        }

        public uint PingIntervalSeconds
        {
            get => (uint)GetValue(PingIntervalSecondsProperty);
            set => SetValue(PingIntervalSecondsProperty, value);
        }


        public string Group
        {
            get => (string)GetValue(GroupProperty);
            set => SetValue(GroupProperty, value);
        }

        public string Markup
        {
            get => (string)GetValue(MarkupProperty);
            set => SetValue(MarkupProperty, value);
        }

        public Func<BlazorWebViewStaticContentRequest, string?>? StaticContentCacheControlProvider { get; set; } = StaticContentCacheControl.DefaultProvider;

        public override string HostPage
        {
            get => (string)GetValue(HostPageProperty);
            set
            {
                var markup = (string)GetValue(MarkupProperty);
                // Set a default Markup if necessary
                if (ServerUri != null && Id != Guid.Empty && string.IsNullOrEmpty(markup))
                    Markup = RemoteWebView.RemoteWebView.GenMarkup(ServerUri, Id);

                SetValue(HostPageProperty, value);
            }
        }

        /// <summary>
        /// Secret the relay uses to recognise this app's own owner page (/app/{id}?role=owner&amp;key=...). Set it, and open that
        /// page with it, for a shared session; the source generator does both for ShareControl. Empty: ?role=owner is trusted.
        /// </summary>
        public string OwnerKey { get; set; } = string.Empty;

        /// <summary>
        /// The app messages this app answers: register a handler per name with Handle. Callers (an admin site, a bot, a test)
        /// reach it through the relay's AppMessageIPC.Send; nobody needs control of the app and Blazor is not involved.
        /// </summary>
        public AppMessageHandlers AppMessages { get; } = new();

        /// <summary>
        /// When <see langword="true"/> in remote mode (<see cref="ServerUri"/> set), starts the remote relay session and
        /// <see cref="AppMessages"/> without creating or initializing the local Edge WebView2 process while the control is
        /// not visible (for example, a tray or <c>--no-window</c> startup where <c>Window.Show()</c> has not been called).
        /// Local WebView2 initializes automatically when the control becomes visible (replaying any queued
        /// <see cref="NavigateToUrl"/> or <see cref="NavigateToString"/> call), or on demand via
        /// <see cref="EnsureLocalWebViewAsync"/>. Ignored in local mode (<see cref="ServerUri"/> is <see langword="null"/>).
        /// </summary>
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
        public bool IsLocalWebViewDeferred => WebViewManager?.IsLocalWebViewDeferred ?? _deferLocalWebView;

        /// <summary>True once the local WebView2 has finished initializing.</summary>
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

        private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is true && _deferLocalWebView && ServerUri != null)
            {
                _ = EnsureLocalWebViewAsync();
            }
        }

        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            if (_deferLocalWebView && IsVisible && ServerUri != null)
            {
                _ = EnsureLocalWebViewAsync();
            }
        }

        protected override bool RequiredStartupPropertiesSet =>
            ((_deferLocalWebView && ServerUri != null) || WebView != null) &&
            HostPage != null &&
            Services != null;

        protected override void StartWebViewCoreIfPossible()
        {
            if (_deferLocalWebView && ServerUri != null && WebView == null && RequiredStartupPropertiesSet && WebViewManager == null)
            {
                if (_deferredStartQueued) return;
                _deferredStartQueued = true;
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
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

        public bool EnableMirrors
        {
            get => (bool)GetValue(EnableMirrorsProperty);
            set => SetValue(EnableMirrorsProperty, value);
        } 

        private static void OnServerUriPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((BlazorWebView)d).OnServerUriPropertyChanged(e);

        private void OnServerUriPropertyChanged(DependencyPropertyChangedEventArgs e) {
            if (RequiredStartupPropertiesSet)
                throw new ArgumentException("ServerUri must be set before HostPage");
            Logger.LogInformation("ServerUriPropertyChanged {e}", e.NewValue);
        }

        private static void OnPingIntervalSecondsPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((BlazorWebView)d).OnPingIntervalSecondsPropertyChanged(e);

        private void OnPingIntervalSecondsPropertyChanged(DependencyPropertyChangedEventArgs e) {
            if (RequiredStartupPropertiesSet)
                throw new ArgumentException("PingIntervalSeconds must be set before HostPage");
            Logger.LogInformation("PingIntervalSecondsPropertyChanged {e}", e.NewValue); 
        }

        private static void OnIdPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((BlazorWebView)d).OnIdPropertyChanged(e);

        private void OnIdPropertyChanged(DependencyPropertyChangedEventArgs e) { Logger.LogInformation("IdPropertyChanged {e}", e.NewValue); }

        private static void OnGroupPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((BlazorWebView)d).OnGroupPropertyChanged(e);

        private void OnGroupPropertyChanged(DependencyPropertyChangedEventArgs e) {
            if (RequiredStartupPropertiesSet)
                throw new ArgumentException("Group must be set before HostPage");
            Logger.LogInformation("GroupPropertyChanged {e}", e.NewValue);
        }

        private static void OnMarkupPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((BlazorWebView)d).OnMarkupPropertyChanged(e);

        private void OnMarkupPropertyChanged(DependencyPropertyChangedEventArgs e) {
            if (RequiredStartupPropertiesSet)
                throw new ArgumentException("Markup must be set before HostPage");
            Logger.LogInformation("MarkupPropertyChanged {e}", e.NewValue?.ToString()?.Replace("\r\n", "").Replace(" ", "")); 
        }

        private static void OnEnableMirrorsPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((BlazorWebView)d).OnEnableMirrorsPropertyChanged(e);

        private void OnEnableMirrorsPropertyChanged(DependencyPropertyChangedEventArgs e) {
            if (RequiredStartupPropertiesSet)
                throw new ArgumentException("EnableMirrors must be set before HostPage");
            Logger.LogInformation("EnableMirrorsPropertyChanged {e}", e.NewValue);
        }

        private Guid id = Guid.Empty;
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

        public override IFileProvider CreateFileProvider(string contentRootDir) => RemoteWebView.RemoteWebView.CreateFileProvider(contentRootDir,HostPage);

        public override WebView2WebViewManager CreateWebViewManager(IWebView2 webview, IServiceProvider services, Dispatcher dispatcher, IFileProvider fileProvider, JSComponentConfigurationStore store, string hostPageRelativePath,string hostPagePathWithinFileProvider, Action<UrlLoadingEventArgs> externalNavigationStarting,Action<BlazorWebViewInitializingEventArgs> blazorWebViewInitializing, Action<BlazorWebViewInitializedEventArgs> blazorWebViewInitialized,ILogger logger)
        {
            var initialized = blazorWebViewInitialized;
            blazorWebViewInitialized = args =>
            {
                AcceptTrustedServerCertificates(args.WebView?.CoreWebView2);
                if (_voicePendingOnInit && ((IVoiceHost)this).VoiceHostKey is { Length: > 0 } key && ServerUri is Uri server && args.WebView?.CoreWebView2 is not null)
                {
                    _voicePendingOnInit = false;
                    try
                    {
                        StartInSurfaceVoice(server, key);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogWarning(ex, "Unable to start in-surface voice");
                    }
                }
                initialized(args);
            };
            if (ServerUri == null)
                return new WebView2WebViewManager(webview, services, dispatcher, fileProvider, store, hostPageRelativePath, hostPagePathWithinFileProvider, externalNavigationStarting, blazorWebViewInitializing, blazorWebViewInitialized,logger);
            else
                return new RemoteWebView2Manager(this, webview, services, dispatcher, fileProvider, store, hostPageRelativePath, hostPagePathWithinFileProvider, externalNavigationStarting, blazorWebViewInitializing, blazorWebViewInitialized, logger, deferWebViewInit: _deferLocalWebView);
        }

        /// <summary>
        /// A page in this WebView (or a frame in it) on a server whose certificate the app trusts by hash (TrustedServerCertificates, e.g.
        /// an embedded relay's own certificate) loads instead of showing a certificate error.
        /// </summary>
        private static void AcceptTrustedServerCertificates(CoreWebView2? core)
        {
            if (core is null) return;
            core.ServerCertificateErrorDetected += (_, e) =>
            {
                using var certificate = e.ServerCertificate.ToX509Certificate2();
                if (TrustedServerCertificates.Contains(certificate))
                    e.Action = CoreWebView2ServerCertificateErrorAction.AlwaysAllow;
            };
        }

        private string? _voiceHostKey;
        private bool _voiceMicHooked;

        /// <summary>Enables in-session voice for remote sessions (shown in the control bubble). Set before HostPage.</summary>
        public bool EnableVoice
        {
            get => _voiceHostKey is not null;
            set => _voiceHostKey = value
                ? _voiceHostKey ?? Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
                : null;
        }

        string IVoiceHost.VoiceHostKey =>
            ServerUri?.Scheme == Uri.UriSchemeHttps
                ? _voiceHostKey ?? string.Empty
                : string.Empty;

        // In-surface voice: the control bubble renders the voice controls, so the voice client is injected into this
        // same WebView rather than a separate window. The host key is furnished by the locally-injected script (never
        // served over the network — only the host can supply it); the surface grants the mic for the relay origin on
        // first, user-initiated use.
        private void StartInSurfaceVoice(Uri server, string key)
        {
            if (WebView.CoreWebView2 is not { } core)
                return;

            if (!_voiceMicHooked)
            {
                _voiceMicHooked = true;
                var authority = server.GetLeftPart(UriPartial.Authority);
                core.PermissionRequested += (_, e) =>
                {
                    if (e.PermissionKind == CoreWebView2PermissionKind.Microphone && e.IsUserInitiated &&
                        Uri.TryCreate(e.Uri, UriKind.Absolute, out var requester) &&
                        requester.GetLeftPart(UriPartial.Authority) == authority)
                    {
                        e.SavesInProfile = false;
                        e.State = CoreWebView2PermissionState.Default; // prompt the owner on first use
                    }
                };
            }

            var js =
                "(function(){if(document.getElementById('__remote-voice-client'))return;" +
                "var s=document.createElement('script');s.id='__remote-voice-client';s.defer=true;" +
                "s.src='/voice/client.js';s.dataset.session=" + JsString(Id.ToString()) + ";" +
                "s.dataset.host='true';s.dataset.hostKey=" + JsString(key) + ";" +
                "document.body.appendChild(s);})();";
            _ = core.ExecuteScriptAsync(js);
        }

        private static string JsString(string value) => System.Text.Json.JsonSerializer.Serialize(value);

        public void FireConnected(ConnectedEventArgs args)
        {
            Dispatcher.Invoke(() =>
            {
                if (((IVoiceHost)this).VoiceHostKey is { Length: > 0 } key && ServerUri is Uri server)
                {
                    if (WebView?.CoreWebView2 is not null)
                    {
                        try
                        {
                            StartInSurfaceVoice(server, key);
                        }
                        catch (Exception ex)
                        {
                            Logger.LogWarning(ex, "Unable to start in-surface voice");
                        }
                    }
                    else if (_deferLocalWebView)
                    {
                        _voicePendingOnInit = true;
                    }
                }
                Connected?.Invoke(this, args);
            });
        }

        public void FireDisconnected(DisconnectedEventArgs args)
        {
            Dispatcher.Invoke(() =>
            {
                if (!IsRefreshing)
                    Disconnected?.Invoke(this, args);
            });
        }

        public void FireRefreshed(RefreshedEventArgs args)
        {
            IsRefreshing = true;
            Dispatcher.Invoke(() => Refreshed?.Invoke(this, args));
        }

        public void FireReadyToConnect(ReadyToConnectEventArgs args)
        {
            Dispatcher.Invoke(() => ReadyToConnect?.Invoke(this, args));
        }

        public void FireParticipantsChanged(ParticipantsChangedEventArgs args)
        {
            Dispatcher.Invoke(() => ParticipantsChanged?.Invoke(this, args));
        }

        /// <summary>Someone joined or left the shared session, or control moved. Needs relay 10.0.15 or later.</summary>
        public event EventHandler<ParticipantsChangedEventArgs>? ParticipantsChanged;

        public void FireLocalPageNeeded()
        {
            Dispatcher.Invoke(() =>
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
        /// starts WebView2 as soon as it is in a shown window, so an app that never showed its window must show it here (it can be
        /// off-screen, and hidden again after BlazorWebViewInitialized).
        /// </summary>
        public event EventHandler? LocalPageNeeded;

        public event EventHandler<ConnectedEventArgs>? Connected;
        public event EventHandler<DisconnectedEventArgs>? Disconnected;
        public event EventHandler<RefreshedEventArgs>? Refreshed;
        public event EventHandler<ReadyToConnectEventArgs>? ReadyToConnect;

        private void HandleRootComponentsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs eventArgs)
        {
            // TODO wtf?
            Services = this.Services;
            RootComponents.ToList().ForEach(x => RootComponents.Add(x));
            HostPage = HostPage;
            Group = Group;
            Markup = Markup;
            ServerUri = ServerUri;

            // TODO
            if (ServerUri != null)
               Id = Id;
        }

        public void Restart() => RemoteWebView.RemoteWebView.Restart(this);

        /// <inheritdoc cref="IBlazorWebView.RestartWhenUnresponsive"/>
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

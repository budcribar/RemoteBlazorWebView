namespace EditWebView
{
    public class Editor
    {
        private const string BlazorWebViewBaseFile = "BlazorWebViewBase.cs";
        private const string BlazorWebViewFormBaseFile = "BlazorWebViewFormBase.cs";

        private string _text;
        private readonly string _fileName;

        public Editor(string file)
        {
            if (string.IsNullOrWhiteSpace(file))
                throw new ArgumentException("File path cannot be null or empty.", nameof(file));

            if (!File.Exists(file))
                throw new FileNotFoundException($"File not found: {file}");

            _text = File.ReadAllText(file);
            _fileName = DetermineFileName(file);
        }

        private static string DetermineFileName(string file)
        {
            var fileName = Path.GetFileName(file);

            if (string.Equals(fileName, "BlazorWebView.cs", StringComparison.OrdinalIgnoreCase))
            {
                return file.Contains("WindowsForms", StringComparison.OrdinalIgnoreCase) ? BlazorWebViewFormBaseFile : BlazorWebViewBaseFile;
            }

            return fileName;
        }

        public void Edit()
        {
            switch (_fileName)
            {
                case "WebView2WebViewManager.cs":
                    EditWebView2WebViewManager();
                    break;
                case "UrlLoadingEventArgs.cs":
                    EditUrlLoadingEventArgs();
                    break;
                case "BlazorWebViewDeveloperTools.cs":
                case "WpfBlazorMarkerService.cs":
                    MakeClassPublic();
                    break;
                case "BlazorWebViewServiceCollectionExtensions.cs":
                    EditBlazorWebViewServiceCollectionExtensions();
                    break;
                case BlazorWebViewFormBaseFile:
                case BlazorWebViewBaseFile:
                    EditBlazorWebViewBase();
                    break;
                case "StaticContentHotReloadManager.cs":
                    EditStaticContentHotReloadManager();
                    break;
                case "AssemblyInfo.cs":
                    EditAssemblyInfo();
                    break;
            }

            ReplaceNamespaces();
            InsertUsingStatements();
        }

        private void EditWebView2WebViewManager()
        {
            const string newMethod = @"public void NavigateToString(string htmlContent)
        {
            var version = System.Threading.Interlocked.Increment(ref _navigationVersion);
            _ = Dispatcher.InvokeAsync(async () =>
            {
#if WEBVIEW2_WINFORMS || WEBVIEW2_WPF
                var readyTask = _webviewReadyTask;
                if (readyTask is null)
                {
                    if (System.Threading.Volatile.Read(ref _navigationVersion) == version)
                    {
                        _pendingHtml = htmlContent;
                        _pendingUrl = null;
                    }
                    return;
                }
                if (await readyTask && System.Threading.Volatile.Read(ref _navigationVersion) == version && _webview is not null)
                {
                    _pendingHtml = null;
                    _pendingUrl = null;
                    _webview.NavigateToString(htmlContent);
                }
#else
                if (await _webviewReadyTask && System.Threading.Volatile.Read(ref _navigationVersion) == version)
                    _webview.NavigateToString(htmlContent);
#endif
            });
        }
        /// <summary>Loads a URL in this control's WebView once it is initialized (CoreWebView2 is null until then).</summary>
        public void NavigateToUrl(Uri url)
        {
            var version = System.Threading.Interlocked.Increment(ref _navigationVersion);
            _ = Dispatcher.InvokeAsync(async () =>
            {
#if WEBVIEW2_WINFORMS || WEBVIEW2_WPF
                var readyTask = _webviewReadyTask;
                if (readyTask is null)
                {
                    if (System.Threading.Volatile.Read(ref _navigationVersion) == version)
                    {
                        _pendingUrl = url;
                        _pendingHtml = null;
                    }
                    return;
                }
                if (await readyTask && System.Threading.Volatile.Read(ref _navigationVersion) == version && _webview is not null)
                {
                    _pendingUrl = null;
                    _pendingHtml = null;
                    _webview.CoreWebView2.Navigate(url.AbsoluteUri);
                }
#else
                if (await _webviewReadyTask && System.Threading.Volatile.Read(ref _navigationVersion) == version)
                    _webview.CoreWebView2.Navigate(url.AbsoluteUri);
#endif
            });
        }";

            Patch("volatile bool _isDisposing;",
                "volatile bool _isDisposing;\n\t\tprivate int _navigationVersion;",
                "superseded startup navigation counter");
            Replace("protected override void SendMessage(string message)", newMethod + "\n        protected override void SendMessage(string message)");
            Replace("using Microsoft.AspNetCore.Components.WebView.WindowsForms;", "using PeakSWC.RemoteBlazorWebView.WindowsForms;");
            Replace("using Microsoft.AspNetCore.Components.WebView.Wpf;", "using PeakSWC.RemoteBlazorWebView.Wpf;");
            Replace("AddWindowsFormsBlazorWebView", "AddRemoteWindowsFormsBlazorWebView");
            Replace("AddWpfBlazorWebView", "AddRemoteWpfBlazorWebView");
            Replace("internal class WebView2WebViewManager", "public class WebView2WebViewManager");
            ReplaceFirst("#elif WEBVIEW2_MAUI", "using Microsoft.AspNetCore.Components.WebView;\nusing Microsoft.AspNetCore.Components;\n#elif WEBVIEW2_MAUI");

            AddBrowserArgumentsFromEnvironment();
            AddDeferredLocalWebViewSupport();
        }

        /// <summary>
        /// Supports opt-in deferred local WebView2 initialization (DeferLocalWebView) for headless/--no-window remote sessions:
        /// keeps _webview/_webviewReadyTask nullable until EnsureLocalWebViewAsync() + AttachLocalWebView() run.
        /// </summary>
        private void AddDeferredLocalWebViewSupport()
        {
            Patch(
                "\t\tprivate readonly WebView2Control _webview;\n\t\tprivate readonly Task<bool> _webviewReadyTask;",
                "#if WEBVIEW2_WINFORMS || WEBVIEW2_WPF\n" +
                "\t\tprivate WebView2Control? _webview;\n" +
                "\t\tprivate Task<bool>? _webviewReadyTask;\n" +
                "\t\tprivate TaskCompletionSource<bool>? _deferredReadyTcs;\n" +
                "\t\tprivate bool _localWebViewRequested;\n" +
                "\t\tprivate Uri? _pendingUrl;\n" +
                "\t\tprivate string? _pendingHtml;\n" +
                "#else\n" +
                "\t\tprivate readonly WebView2Control _webview;\n" +
                "\t\tprivate readonly Task<bool> _webviewReadyTask;\n" +
                "#endif",
                "deferred local WebView2 fields");

            PatchFirst(
                "\t\tinternal WebView2WebViewManager(\n\t\t\tWebView2Control webview,",
                "\t\tinternal WebView2WebViewManager(\n\t\t\tWebView2Control? webview,",
                "nullable webview ctor parameter for deferred init");

            PatchFirst(
                "\t\t\tAction<BlazorWebViewInitializedEventArgs> blazorWebViewInitialized,\n\t\t\tILogger logger)",
                "\t\t\tAction<BlazorWebViewInitializedEventArgs> blazorWebViewInitialized,\n\t\t\tILogger logger,\n\t\t\tbool deferWebViewInit = false)",
                "deferWebViewInit ctor parameter");

            PatchFirst(
                "\t\t\tArgumentNullException.ThrowIfNull(webview);",
                "\t\t\tif (!deferWebViewInit)\n\t\t\t{\n\t\t\t\tArgumentNullException.ThrowIfNull(webview);\n\t\t\t}",
                "deferWebViewInit null guard");

            const string deferredMethods =
                "\t\t\t// When deferWebViewInit is true (e.g. a remote headless/--no-window session), skip launching\n" +
                "\t\t\t// the local Edge WebView2 process until EnsureLocalWebViewAsync() is called.\n" +
                "\t\t\tif (!deferWebViewInit)\n" +
                "\t\t\t{\n" +
                "\t\t\t\t_localWebViewRequested = true;\n" +
                "\t\t\t\t_webviewReadyTask = TryInitializeWebView2();\n" +
                "\t\t\t}\n" +
                "\t\t}\n\n" +
                "\t\t/// <summary>True when local WebView2 initialization has not been started yet (deferred).</summary>\n" +
                "\t\tpublic bool IsLocalWebViewDeferred => _webviewReadyTask is null;\n\n" +
                "\t\t/// <summary>True once the local WebView2 has finished initializing.</summary>\n" +
                "\t\tpublic bool IsLocalWebViewInitialized => _webviewReadyTask is { IsCompletedSuccessfully: true, Result: true };\n\n" +
                "\t\t/// <summary>\n" +
                "\t\t/// Attaches the local <see cref=\"WebView2Control\"/> once the control template is applied. If\n" +
                "\t\t/// <see cref=\"EnsureLocalWebViewAsync\"/> was already requested while the window was hidden, starts WebView2 initialization immediately.\n" +
                "\t\t/// </summary>\n" +
                "\t\tinternal void AttachLocalWebView(WebView2Control webview)\n" +
                "\t\t{\n" +
                "\t\t\tArgumentNullException.ThrowIfNull(webview);\n" +
                "\t\t\tif (_webview is null)\n" +
                "\t\t\t{\n" +
                "\t\t\t\t_webview = webview;\n" +
                "\t\t\t}\n" +
                "\t\t\tif (_localWebViewRequested && _webviewReadyTask is null && !_isDisposing)\n" +
                "\t\t\t{\n" +
                "\t\t\t\tStartDeferredWebView2OnUiThread();\n" +
                "\t\t\t}\n" +
                "\t\t}\n\n" +
                "\t\t/// <summary>\n" +
                "\t\t/// Initializes the local WebView2 on demand when it was deferred at startup, and replays the most recent\n" +
                "\t\t/// <see cref=\"NavigateToUrl\"/> or <see cref=\"NavigateToString\"/> call once ready. If the control has not been\n" +
                "\t\t/// attached to a visual tree yet, the returned task completes once the window is shown and WebView2 finishes initializing.\n" +
                "\t\t/// </summary>\n" +
                "\t\tpublic Task<bool> EnsureLocalWebViewAsync(WebView2Control? webview = null)\n" +
                "\t\t{\n" +
                "\t\t\tif (_isDisposing)\n" +
                "\t\t\t{\n" +
                "\t\t\t\treturn Task.FromResult(false);\n" +
                "\t\t\t}\n\n" +
                "\t\t\tvar ready = _webviewReadyTask;\n" +
                "\t\t\tif (ready is not null)\n" +
                "\t\t\t{\n" +
                "\t\t\t\treturn ready;\n" +
                "\t\t\t}\n\n" +
                "\t\t\tvar tcs = _deferredReadyTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);\n" +
                "\t\t\t_ = Dispatcher.InvokeAsync(() =>\n" +
                "\t\t\t{\n" +
                "\t\t\t\tif (_isDisposing)\n" +
                "\t\t\t\t{\n" +
                "\t\t\t\t\ttcs.TrySetResult(false);\n" +
                "\t\t\t\t\treturn;\n" +
                "\t\t\t\t}\n" +
                "\t\t\t\tif (webview is not null && _webview is null)\n" +
                "\t\t\t\t{\n" +
                "\t\t\t\t\t_webview = webview;\n" +
                "\t\t\t\t}\n" +
                "\t\t\t\t_localWebViewRequested = true;\n" +
                "\t\t\t\tif (_webviewReadyTask is not null)\n" +
                "\t\t\t\t{\n" +
                "\t\t\t\t\tLinkDeferredReadyTask(_webviewReadyTask, tcs);\n" +
                "\t\t\t\t\treturn;\n" +
                "\t\t\t\t}\n" +
                "\t\t\t\tif (_webview is not null)\n" +
                "\t\t\t\t{\n" +
                "\t\t\t\t\tStartDeferredWebView2OnUiThread();\n" +
                "\t\t\t\t}\n" +
                "\t\t\t}).ObserveExceptionsAsync(_logger);\n\n" +
                "\t\t\treturn tcs.Task;\n" +
                "\t\t}\n\n" +
                "\t\tprivate void StartDeferredWebView2OnUiThread()\n" +
                "\t\t{\n" +
                "\t\t\tif (_webviewReadyTask is not null || _webview is null || _isDisposing)\n" +
                "\t\t\t{\n" +
                "\t\t\t\treturn;\n" +
                "\t\t\t}\n" +
                "\t\t\tvar task = InitializeDeferredWebView2Async();\n" +
                "\t\t\t_webviewReadyTask = task;\n" +
                "\t\t\tif (_deferredReadyTcs is { } tcs)\n" +
                "\t\t\t{\n" +
                "\t\t\t\tLinkDeferredReadyTask(task, tcs);\n" +
                "\t\t\t}\n" +
                "\t\t}\n\n" +
                "\t\tprivate static void LinkDeferredReadyTask(Task<bool> source, TaskCompletionSource<bool> target)\n" +
                "\t\t{\n" +
                "\t\t\t_ = source.ContinueWith(\n" +
                "\t\t\t\tstatic (t, state) =>\n" +
                "\t\t\t\t{\n" +
                "\t\t\t\t\tvar dest = (TaskCompletionSource<bool>)state!;\n" +
                "\t\t\t\t\tif (t.IsCanceled) dest.TrySetCanceled();\n" +
                "\t\t\t\t\telse if (t.IsFaulted) dest.TrySetException(t.Exception!.InnerExceptions);\n" +
                "\t\t\t\t\telse dest.TrySetResult(t.Result);\n" +
                "\t\t\t\t},\n" +
                "\t\t\t\ttarget,\n" +
                "\t\t\t\tTaskScheduler.Default);\n" +
                "\t\t}\n\n" +
                "\t\tprivate async Task<bool> InitializeDeferredWebView2Async()\n" +
                "\t\t{\n" +
                "\t\t\tvar versionAtStart = System.Threading.Volatile.Read(ref _navigationVersion);\n" +
                "\t\t\tvar pendingUrl = _pendingUrl;\n" +
                "\t\t\tvar pendingHtml = _pendingHtml;\n" +
                "\t\t\t_pendingUrl = null;\n" +
                "\t\t\t_pendingHtml = null;\n" +
                "\t\t\tvar ok = await TryInitializeWebView2().ConfigureAwait(true);\n" +
                "\t\t\tif (!ok || _isDisposing || _webview is null)\n" +
                "\t\t\t{\n" +
                "\t\t\t\treturn ok;\n" +
                "\t\t\t}\n" +
                "\t\t\t// If a newer NavigateToUrl / NavigateToString ran while WebView2 was initializing,\n" +
                "\t\t\t// that call is already awaiting _webviewReadyTask and will apply itself.\n" +
                "\t\t\tif (System.Threading.Volatile.Read(ref _navigationVersion) != versionAtStart)\n" +
                "\t\t\t{\n" +
                "\t\t\t\treturn true;\n" +
                "\t\t\t}\n" +
                "\t\t\tif (pendingUrl is not null)\n" +
                "\t\t\t{\n" +
                "\t\t\t\t_webview.CoreWebView2.Navigate(pendingUrl.AbsoluteUri);\n" +
                "\t\t\t}\n" +
                "\t\t\telse if (pendingHtml is not null)\n" +
                "\t\t\t{\n" +
                "\t\t\t\t_webview.NavigateToString(pendingHtml);\n" +
                "\t\t\t}\n" +
                "\t\t\treturn true;\n" +
                "\t\t}";

            PatchFirst(
                "\t\t\t_webviewReadyTask = TryInitializeWebView2();\n\t\t}",
                deferredMethods,
                "deferred local WebView2 initialization methods");

            Patch(
                "\t\t\t\tvar isWebviewInitialized = await _webviewReadyTask;\n\n\t\t\t\tif (isWebviewInitialized)",
                "\t\t\t\tvar readyTask = _webviewReadyTask;\n\t\t\t\tif (readyTask is null)\n\t\t\t\t{\n\t\t\t\t\treturn;\n\t\t\t\t}\n\t\t\t\tvar isWebviewInitialized = await readyTask;\n\n\t\t\t\tif (isWebviewInitialized && _webview is not null)",
                "null-safe NavigateCore while deferred");

            Patch(
                "\t\t\tvar coreWebView = _webview.CoreWebView2;",
                "\t\t\tvar coreWebView = _webview?.CoreWebView2;",
                "null-safe SendMessage while deferred");

            Patch(
                "\t\tinternal void MarkAsDisposing()\n\t\t{\n\t\t\t_isDisposing = true;\n\t\t}",
                "\t\tinternal void MarkAsDisposing()\n\t\t{\n\t\t\t_isDisposing = true;\n#if WEBVIEW2_WINFORMS || WEBVIEW2_WPF\n\t\t\t_deferredReadyTcs?.TrySetResult(false);\n#endif\n\t\t}",
                "complete deferred readiness TCS on dispose");
        }

        /// <summary>
        /// The tests give WebView2 its DevTools port in WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS. Upstream leaves that variable to
        /// the WebView2 runtime; here the same arguments also go on the environment options, so they are on the browser command line.
        /// </summary>
        private void AddBrowserArgumentsFromEnvironment()
        {
            const string what = "browser arguments from WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS";

            const string createEnvironment = "\t\t\tvar userDataFolder = args.UserDataFolder ?? GetWebView2UserDataFolder();";
            const string userDataFolderMethod = "\t\tprivate static string? GetWebView2UserDataFolder()";
            const string method =
                "\t\t// The DevTools port is supplied as an environment variable by the tests.\n" +
                "\t\t// Put the same arguments on the environment options so they are part of the\n" +
                "\t\t// browser command line even when that variable is only appended by the runtime.\n" +
                "\t\tprivate static void ApplyAdditionalBrowserArguments(BlazorWebViewInitializingEventArgs args)\n" +
                "\t\t{\n" +
                "\t\t\tvar fromEnvironment = Environment.GetEnvironmentVariable(\"WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS\");\n" +
                "\t\t\tif (string.IsNullOrWhiteSpace(fromEnvironment))\n" +
                "\t\t\t\treturn;\n" +
                "\n" +
                "\t\t\targs.EnvironmentOptions ??= new CoreWebView2EnvironmentOptions();\n" +
                "\t\t\tvar existing = args.EnvironmentOptions.AdditionalBrowserArguments;\n" +
                "\t\t\tif (string.IsNullOrWhiteSpace(existing))\n" +
                "\t\t\t\targs.EnvironmentOptions.AdditionalBrowserArguments = fromEnvironment;\n" +
                "\t\t\telse if (existing.IndexOf(fromEnvironment, StringComparison.Ordinal) < 0)\n" +
                "\t\t\t\targs.EnvironmentOptions.AdditionalBrowserArguments = existing + \" \" + fromEnvironment;\n" +
                "\t\t}\n" +
                "\n";

            // Both places or neither: the call without the method does not compile.
            if (Count(createEnvironment) != 1 || Count(userDataFolderMethod) != 1)
            {
                ChangeReport.Patches.Add((_fileName, $"NOT APPLIED, {what}: upstream changed the lines this is attached to", true));
                return;
            }

            Replace(createEnvironment, "\t\t\tApplyAdditionalBrowserArguments(args);\n" + createEnvironment);
            Replace(userDataFolderMethod, method + userDataFolderMethod);
            ChangeReport.Patches.Add((_fileName, $"applied, {what}", false));
        }

        /// <summary>A time limit on the regex and System.Threading.Lock fields, matching this repository's static analysis rules.</summary>
        private void EditStaticContentHotReloadManager()
        {
            Patch("new Regex(\"^_content/(?<AssemblyName>[^/]+)/(?<RelativePath>.*)\");",
                "new Regex(\"^_content/(?<AssemblyName>[^/]+)/(?<RelativePath>.*)\", RegexOptions.None, TimeSpan.FromSeconds(1));",
                "regex time limit");
            Patch("private static readonly object _updatedContentLock = new();",
                "private static readonly Lock _updatedContentLock = new();",
                "System.Threading.Lock for _updatedContentLock");
            Patch("private readonly object _lock = new();",
                "private readonly Lock _lock = new();",
                "System.Threading.Lock for AttachmentState._lock");
        }

        /// <summary>
        /// Upstream lets its own unit-test assembly see internals. That is nothing to this repository: the line goes, and with
        /// it the using it needed. <see cref="HasContent"/> then says whether anything is left worth writing.
        /// </summary>
        private void EditAssemblyInfo()
        {
            _text = System.Text.RegularExpressions.Regex.Replace(_text,
                @"^[^\r\n]*InternalsVisibleTo\(""Microsoft\.[^\r\n]*(\r?\n|$)", "", System.Text.RegularExpressions.RegexOptions.Multiline, TimeSpan.FromSeconds(5));

            if (!_text.Contains("InternalsVisibleTo", StringComparison.Ordinal))
            {
                _text = System.Text.RegularExpressions.Regex.Replace(_text,
                    @"^using System\.Runtime\.CompilerServices;[^\S\r\n]*(\r?\n|$)", "", System.Text.RegularExpressions.RegexOptions.Multiline, TimeSpan.FromSeconds(5));
            }
        }

        /// <summary>False when the edits left nothing but usings and blank lines, so there is no file to write.</summary>
        public bool HasContent =>
            _text.Split('\n').Any(line => line.Trim() is { Length: > 0 } trimmed && !trimmed.StartsWith("using ", StringComparison.Ordinal));

        private void EditUrlLoadingEventArgs()
        {
            Replace("var strategy = appOriginUri.IsBaseOf(urlToLoad) ?",
                "var split = urlToLoad.AbsolutePath.Split('/');\n" +
                "\t\t\t// The relay's own pages for a session load in the WebView: the read-only /mirror/<id> page, the controlling\n" +
                "\t\t\t// /app/<id>?role=owner page and the /<id>/... app page it redirects to (an owner surface shows the app here and hands\n" +
                "\t\t\t// remote users the mirror link). Anything else is an external link.\n" +
                "\t\t\t// A plain /app/<id> link (the \"open in your browser\" link apps show) still opens in the system browser, as before.\n" +
                "\t\t\tvar isOwnerApp = split.Length == 3 && split[1] == \"app\" && urlToLoad.Query.Contains(\"role=owner\", StringComparison.Ordinal);\n" +
                "\t\t\tvar isSessionPage = (split.Length == 3 && (split[1] == \"mirror\" || isOwnerApp) && Guid.TryParse(split[2], out Guid _))\n" +
                "\t\t\t\t|| (split.Length >= 2 && Guid.TryParse(split[1], out Guid _));\n" +
                "\t\t\tvar strategy = (appOriginUri.IsBaseOf(urlToLoad) || urlToLoad.Scheme == \"data\" || isSessionPage) ?");
            Replace("internal static", "public static");
        }

        private void MakeClassPublic()
        {
            Replace("internal class", "public class");
        }

        private void EditBlazorWebViewServiceCollectionExtensions()
        {
            Replace("using Microsoft.AspNetCore.Components.WebView.WindowsForms;", "using PeakSWC.RemoteBlazorWebView.WindowsForms;");
            Replace("using Microsoft.AspNetCore.Components.WebView.Wpf;", "using PeakSWC.RemoteBlazorWebView.Wpf;");
            Replace("namespace Microsoft.Extensions.DependencyInjection", "namespace PeakSWC.RemoteBlazorWebView");
            Replace("AddWindowsFormsBlazorWebView", "AddRemoteWindowsFormsBlazorWebView");
            Replace("AddWpfBlazorWebView", "AddRemoteWpfBlazorWebView");
            Replace("AddBlazorWebViewDeveloperTools", "AddRemoteBlazorWebViewDeveloperTools");
        }

        private void EditBlazorWebViewBase()
        {
            Comment("#pragma warning disable CA1816");
            Comment("#pragma warning restore CA1816");

            Replace("Dock = DockStyle.Fill,", "Dock = DockStyle.Fill, AllowExternalDrop = false");
            // Pre-#34869 WPF assigned the template child with a WebView2Control cast. That cast no longer
            // matches, so the replacement below is what still disables file drops.
            Replace("_webview = (WebView2Control)GetTemplateChild(WebViewTemplateChildName);",
                "_webview = (WebView2Control)GetTemplateChild(WebViewTemplateChildName);\n\t\t\t\t_webview.AllowExternalDrop = false;");
            // MAUI #34869: OnApplyTemplate binds `GetTemplateChild(...) is not IWebView2 webView`.
            // MAUI defaults UseCompositionControl to true. That selects WebView2CompositionControl,
            // whose D3D path loads Microsoft.Windows.SDK.NET. A normal WPF publish does not ship
            // that assembly, so Show() throws FileNotFoundException. Keep the HWND WebView2 unless
            // the app opts in, and keep XML docs/comments accurate for that default.
            Replace(
                "\t\t\ttypeMetadata: new PropertyMetadata(true, OnUseCompositionControlPropertyChanged));",
                "\t\t\t// Composition is opt-in. WebView2CompositionControl.TryInitializeD3DImage requires\n" +
                "\t\t\t// Microsoft.Windows.SDK.NET, which a normal WPF publish does not deploy, so the\n" +
                "\t\t\t// default HWND WebView2 is what actually starts.\n" +
                "\t\t\ttypeMetadata: new PropertyMetadata(false, OnUseCompositionControlPropertyChanged));");
            Replace(
                "new PropertyMetadata(true, OnUseCompositionControlPropertyChanged)",
                "new PropertyMetadata(false, OnUseCompositionControlPropertyChanged)");
            Replace(
                "\t\t\t// Default to the composition control; OnUseCompositionControlPropertyChanged will\n" +
                "\t\t\t// update this if UseCompositionControl is set to false before the control is initialized.",
                "\t\t\t// Use the HWND WebView2 unless UseCompositionControl was set before this constructor.");
            Replace(
                "\t\t/// When <see cref=\"UseCompositionControl\"/> is <see langword=\"true\"/> (the default), this is a\n" +
                "\t\t/// <see cref=\"WebView2CompositionControl\"/>; otherwise it is a <see cref=\"WebView2Control\"/>.",
                "\t\t/// When <see cref=\"UseCompositionControl\"/> is <see langword=\"true\"/>, this is a\n" +
                "\t\t/// <see cref=\"WebView2CompositionControl\"/>; otherwise (the default) it is a <see cref=\"WebView2Control\"/>.");
            Replace(
                "\t\t/// Defaults to <see langword=\"true\"/>.",
                "\t\t/// Defaults to <see langword=\"false\"/>. Set this to <see langword=\"true\"/> only when the\n" +
                "\t\t/// application also deploys Microsoft.Windows.SDK.NET, which the composition control loads\n" +
                "\t\t/// while creating its D3D image.");
            // UseCompositionControl defaults to true in the MAUI source, so the child is a WebView2CompositionControl and the
            // WebView2Control cast above does not match. IWebView2.AllowExternalDrop exists in the pinned
            // Microsoft.Web.WebView2 1.0.4258.31 package and maps to CoreWebView2Controller.AllowExternalDrop
            // (default true). Set it on the interface so both concrete controls reject external drops.
            Replace(
                "if (GetTemplateChild(WebViewTemplateChildName) is not IWebView2 webView)\n\t\t\t\t{\n\t\t\t\t\tthrow new InvalidOperationException($\"Template child '{WebViewTemplateChildName}' was not found or does not implement {nameof(IWebView2)}. Ensure the control template contains a WebView2 or WebView2CompositionControl element named '{WebViewTemplateChildName}'.\");\n\t\t\t\t}\n\t\t\t\t_webview = webView;",
                "if (GetTemplateChild(WebViewTemplateChildName) is not IWebView2 webView)\n\t\t\t\t{\n\t\t\t\t\tthrow new InvalidOperationException($\"Template child '{WebViewTemplateChildName}' was not found or does not implement {nameof(IWebView2)}. Ensure the control template contains a WebView2 or WebView2CompositionControl element named '{WebViewTemplateChildName}'.\");\n\t\t\t\t}\n\t\t\t\twebView.AllowExternalDrop = false;\n\t\t\t\t_webview = webView;");
            if (_fileName == BlazorWebViewBaseFile)
            {
                Replace(
                    "\t\t\t\t_webview = webView;\n\t\t\t\tStartWebViewCoreIfPossible();",
                    "\t\t\t\t_webview = webView;\n\t\t\t\tif (_webviewManager != null)\n\t\t\t\t{\n\t\t\t\t\t_webviewManager.AttachLocalWebView(webView);\n\t\t\t\t}\n\t\t\t\telse\n\t\t\t\t{\n\t\t\t\t\tStartWebViewCoreIfPossible();\n\t\t\t\t}");
            }

            Replace("public WebView2Control WebView => _webview;",
                "public WebView2Control WebView => _webview;\n        [Browsable(false)]\n        public WebView2WebViewManager WebViewManager => _webviewManager;");
            Replace("public WebView2Control WebView => _webview!;",
                "public WebView2Control WebView => _webview!;\n        [Browsable(false)]\n        public WebView2WebViewManager WebViewManager => _webviewManager;");
            // .NET 11 WPF exposes the inner control as IWebView2 (WebView2 or WebView2CompositionControl).
            Replace("public IWebView2 WebView => _webview!;",
                "public IWebView2 WebView => _webview!;\n        [Browsable(false)]\n        public WebView2WebViewManager WebViewManager => _webviewManager;");

            Replace("new WebView2WebViewManager", "CreateWebViewManager");
            var webViewParameterType = _fileName == BlazorWebViewBaseFile ? "IWebView2" : "WebView2Control";
            Replace("private void StartWebViewCoreIfPossible()",
                $@"public virtual WebView2WebViewManager CreateWebViewManager({webViewParameterType} webview, IServiceProvider services, Dispatcher dispatcher, IFileProvider fileProvider, JSComponentConfigurationStore store, string hostPageRelativePath,string hostPagePathWithinFileProvider,Action<UrlLoadingEventArgs> externalNavigationStarting,Action<BlazorWebViewInitializingEventArgs> blazorWebViewInitializing, Action<BlazorWebViewInitializedEventArgs> blazorWebViewInitialized, ILogger logger)
		{{
			return new WebView2WebViewManager(webview, services, dispatcher, fileProvider, store, hostPageRelativePath, hostPagePathWithinFileProvider, externalNavigationStarting,blazorWebViewInitializing,blazorWebViewInitialized,logger);
		}}
		protected virtual void StartWebViewCoreIfPossible()");

            Replace("BlazorWebView", Path.GetFileNameWithoutExtension(_fileName));

            Replace("BlazorWebViewBaseInit", "BlazorWebViewInit");
            Replace("BlazorWebViewFormBaseInit", "BlazorWebViewInit");

            InsertUsing("Microsoft.AspNetCore.Components.Web");
            InsertUsing("Microsoft.AspNetCore.Components.WebView");

            Replace("public string HostPage", "public virtual string? HostPage");
            Replace("public string? HostPage", "public virtual string? HostPage");
            Replace("private bool RequiredStartupPropertiesSet =>", "protected virtual bool RequiredStartupPropertiesSet =>");
            if (_fileName == BlazorWebViewBaseFile)
            {
                Replace("private bool _isDisposed;", "private bool _isDisposed;\n\t\tprotected bool IsDisposed => _isDisposed;");
            }
        }

        private void ReplaceNamespaces()
        {
            Replace("namespace Microsoft.AspNetCore.Components.WebView.WindowsForms", "namespace PeakSWC.RemoteBlazorWebView.WindowsForms");
            Replace("namespace Microsoft.AspNetCore.Components.WebView.Wpf", "namespace PeakSWC.RemoteBlazorWebView.Wpf");
            Replace("namespace Microsoft.AspNetCore.Components.WebView.WebView2", "namespace PeakSWC.RemoteBlazorWebView");
            Replace("namespace Microsoft.AspNetCore.Components.WebView", "namespace PeakSWC.RemoteBlazorWebView");
            Replace("using Microsoft.Web.WebView2;", "using Microsoft.Web.WebView2;\nusing Microsoft.AspNetCore.Components.WebView;\nusing Microsoft.AspNetCore.Components;");
        }

        private void InsertUsingStatements()
        {
            if (_fileName == "RootComponent.cs" || _fileName == "WpfDispatcher.cs" || _fileName == BlazorWebViewBaseFile ||
                _fileName == "WindowsFormsDispatcher.cs" || _fileName == BlazorWebViewFormBaseFile || _fileName == "RootComponentCollectionExtensions.cs")
            {
                InsertUsing("Microsoft.AspNetCore.Components");
            }

            if (_fileName == "RootComponent.cs")
            {
                InsertUsing("Microsoft.AspNetCore.Components.WebView");
            }

            if (_fileName == "RootComponent.cs" || _fileName == BlazorWebViewFormBaseFile || _fileName == BlazorWebViewBaseFile)
            {
                Replace("using Microsoft.AspNetCore.Components.WebView.WebView2;", "using WebView2 = Microsoft.AspNetCore.Components.WebView.WebView2;");
            }

            if (_fileName == "StaticContentHotReloadManager.cs")
            {
                Replace("Microsoft.AspNetCore.Components.WebView.StaticContentHotReloadManager", "PeakSWC.RemoteBlazorWebView.StaticContentHotReloadManager");
                InsertUsing("Microsoft.AspNetCore.Components");
                InsertUsing("Microsoft.AspNetCore.Components.WebView");
            }
        }

        public void WriteAllText(string outputDir)
        {
            if (string.IsNullOrWhiteSpace(outputDir))
                throw new ArgumentException("Output directory cannot be null or empty.", nameof(outputDir));

            Directory.CreateDirectory(outputDir);
            File.WriteAllText(Path.Combine(outputDir, _fileName), _text);
        }

        public void Replace(string oldValue, string newValue)
        {
            _text = _text.Replace(oldValue, newValue);
        }

        /// <summary>
        /// A replacement that must find its upstream text. When it does not, upstream changed and the edit made in this
        /// repository is missing from the result: that goes in the run's summary instead of passing silently.
        /// </summary>
        private void Patch(string upstream, string ours, string what)
        {
            if (Count(upstream) == 0)
            {
                ChangeReport.Patches.Add((_fileName, $"NOT APPLIED, {what}: upstream no longer has the text it replaces", true));
                return;
            }

            Replace(upstream, ours);
            ChangeReport.Patches.Add((_fileName, $"applied, {what}", false));
        }

        private void PatchFirst(string upstream, string ours, string what)
        {
            if (Count(upstream) == 0)
            {
                ChangeReport.Patches.Add((_fileName, $"NOT APPLIED, {what}: upstream no longer has the text it replaces", true));
                return;
            }

            ReplaceFirst(upstream, ours);
            ChangeReport.Patches.Add((_fileName, $"applied, {what}", false));
        }

        private int Count(string value)
        {
            int count = 0;
            for (int at = _text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = _text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
            {
                count++;
            }

            return count;
        }

        public void ReplaceFirst(string search, string replace)
        {
            int pos = _text.IndexOf(search);
            if (pos < 0)
            {
                return;
            }
            _text = _text[..pos] + replace + _text[(pos + search.Length)..];
        }

        public void Comment(string target)
        {
            _text = _text.Replace(target, $"//{target}");
        }

        public void InsertUsing(string nameSpace)
        {
            _text = _text.Replace("using System;", $"using System;\nusing {nameSpace};");
        }
    }
}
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
                if (await _webviewReadyTask && System.Threading.Volatile.Read(ref _navigationVersion) == version)
                    _webview.NavigateToString(htmlContent);
            });
        }
        /// <summary>Loads a URL in this control's WebView once it is initialized (CoreWebView2 is null until then).</summary>
        public void NavigateToUrl(Uri url)
        {
            var version = System.Threading.Interlocked.Increment(ref _navigationVersion);
            _ = Dispatcher.InvokeAsync(async () =>
            {
                if (await _webviewReadyTask && System.Threading.Volatile.Read(ref _navigationVersion) == version)
                    _webview.CoreWebView2.Navigate(url.AbsoluteUri);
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
		protected void StartWebViewCoreIfPossible()");

            Replace("BlazorWebView", Path.GetFileNameWithoutExtension(_fileName));

            Replace("BlazorWebViewBaseInit", "BlazorWebViewInit");
            Replace("BlazorWebViewFormBaseInit", "BlazorWebViewInit");

            InsertUsing("Microsoft.AspNetCore.Components.Web");
            InsertUsing("Microsoft.AspNetCore.Components.WebView");

            Replace("public string HostPage", "public virtual string? HostPage");
            Replace("public string? HostPage", "public virtual string? HostPage");
            Replace("private bool RequiredStartupPropertiesSet =>", "protected bool RequiredStartupPropertiesSet =>");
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
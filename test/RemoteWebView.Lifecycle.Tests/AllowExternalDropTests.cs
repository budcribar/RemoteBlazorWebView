using EditWebView;

namespace RemoteWebView.Lifecycle.Tests;

public class AllowExternalDropTests
{
    // Same tabs the MAUI WPF BlazorWebView.cs uses for this block. Editor.cs matches it literally.
    private const string WpfTemplateChild =
        "if (GetTemplateChild(WebViewTemplateChildName) is not IWebView2 webView)\n" +
        "\t\t\t\t{\n" +
        "\t\t\t\t\tthrow new InvalidOperationException($\"Template child '{WebViewTemplateChildName}' was not found or does not implement {nameof(IWebView2)}. Ensure the control template contains a WebView2 or WebView2CompositionControl element named '{WebViewTemplateChildName}'.\");\n" +
        "\t\t\t\t}\n" +
        "\t\t\t\t_webview = webView;";

    [Fact]
    public void Editor_sets_AllowExternalDrop_on_the_wpf_IWebView2_template_child()
    {
        var output = RunEditor(
            inputRelativeDirectory: "",
            inputFileName: "BlazorWebView.cs",
            outputFileName: "BlazorWebViewBase.cs",
            source: "using System;\n" + WpfTemplateChild.Replace("\r\n", "\n"));

        var assignment = output.IndexOf("webView.AllowExternalDrop = false;", StringComparison.Ordinal);
        var store = output.IndexOf("_webview = webView;", StringComparison.Ordinal);
        Assert.True(assignment >= 0, "Converter did not emit webView.AllowExternalDrop = false.");
        Assert.True(store > assignment, "AllowExternalDrop must be set after the IWebView2 check and before the field is stored.");
        Assert.Contains("is not IWebView2 webView", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Editor_sets_AllowExternalDrop_on_the_winforms_constructor()
    {
        var output = RunEditor(
            inputRelativeDirectory: "WindowsForms",
            inputFileName: "BlazorWebView.cs",
            outputFileName: "BlazorWebViewFormBase.cs",
            source: "using System;\n_webview = new WebView2Control()\n{\n\tDock = DockStyle.Fill,\n};\n");

        Assert.Contains("Dock = DockStyle.Fill, AllowExternalDrop = false", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Checked_in_sources_disable_external_drop_for_wpf_and_winforms()
    {
        var root = RepoRoot();
        var wpf = File.ReadAllText(Path.Combine(root, "src", "RemoteBlazorWebView.Wpf", "BlazorWebViewBase.cs"));
        var winforms = File.ReadAllText(Path.Combine(root, "src", "RemoteBlazorWebView.WinForms", "BlazorWebViewFormBase.cs"));

        var check = wpf.IndexOf("is not IWebView2 webView", StringComparison.Ordinal);
        var assignment = wpf.IndexOf("webView.AllowExternalDrop = false;", StringComparison.Ordinal);
        var store = wpf.IndexOf("_webview = webView;", assignment >= 0 ? assignment : 0, StringComparison.Ordinal);
        Assert.True(check >= 0 && assignment > check && store > assignment);

        Assert.Contains("AllowExternalDrop = false", winforms, StringComparison.Ordinal);
        Assert.Contains("new PropertyMetadata(false, OnUseCompositionControlPropertyChanged)", wpf, StringComparison.Ordinal);
        Assert.DoesNotContain("new PropertyMetadata(true, OnUseCompositionControlPropertyChanged)", wpf, StringComparison.Ordinal);
    }

    [Fact]
    public void Editor_keeps_the_hwnd_webview_as_the_wpf_default()
    {
        var output = RunEditor(
            inputRelativeDirectory: "",
            inputFileName: "BlazorWebView.cs",
            outputFileName: "BlazorWebViewBase.cs",
            source: "using System;\nnew PropertyMetadata(true, OnUseCompositionControlPropertyChanged);\n");

        Assert.Contains("new PropertyMetadata(false, OnUseCompositionControlPropertyChanged)", output, StringComparison.Ordinal);
        Assert.DoesNotContain("new PropertyMetadata(true, OnUseCompositionControlPropertyChanged)", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Editor_preserves_lazy_local_webview_hooks_for_wpf_and_webview2_manager()
    {
        var wpfOutput = RunEditor(
            inputRelativeDirectory: "",
            inputFileName: "BlazorWebView.cs",
            outputFileName: "BlazorWebViewBase.cs",
            source: "using System;\n" +
                "private bool _isDisposed;\n" +
                "private bool RequiredStartupPropertiesSet => _webview != null;\n" +
                WpfTemplateChild.Replace("\r\n", "\n") + "\n\t\t\t\tStartWebViewCoreIfPossible();\n" +
                "private void StartWebViewCoreIfPossible()\n");

        Assert.Contains("protected virtual bool RequiredStartupPropertiesSet =>", wpfOutput, StringComparison.Ordinal);
        Assert.Contains("protected virtual void StartWebViewCoreIfPossible()", wpfOutput, StringComparison.Ordinal);
        Assert.Contains("protected bool IsDisposed => _isDisposed;", wpfOutput, StringComparison.Ordinal);
        Assert.Contains("_webviewManager.AttachLocalWebView(webView);", wpfOutput, StringComparison.Ordinal);

        var winFormsOutput = RunEditor(
            inputRelativeDirectory: "WindowsForms",
            inputFileName: "BlazorWebView.cs",
            outputFileName: "BlazorWebViewFormBase.cs",
            source: "using System;\n" +
                "private bool RequiredStartupPropertiesSet => Created && _webview != null;\n" +
                "private void StartWebViewCoreIfPossible()\n");

        Assert.Contains("protected virtual bool RequiredStartupPropertiesSet =>", winFormsOutput, StringComparison.Ordinal);
        Assert.Contains("protected virtual void StartWebViewCoreIfPossible()", winFormsOutput, StringComparison.Ordinal);

        const string upstreamManager =
            "using System;\n" +
            "namespace Microsoft.AspNetCore.Components.WebView.WebView2\n{\n" +
            "\tinternal class WebView2WebViewManager\n\t{\n" +
            "\t\tprivate readonly WebView2Control _webview;\n" +
            "\t\tprivate readonly Task<bool> _webviewReadyTask;\n" +
            "\t\tvolatile bool _isDisposing;\n" +
            "#if WEBVIEW2_WINFORMS || WEBVIEW2_WPF\n" +
            "\t\tinternal WebView2WebViewManager(\n" +
            "\t\t\tWebView2Control webview,\n" +
            "\t\t\tAction<BlazorWebViewInitializedEventArgs> blazorWebViewInitialized,\n" +
            "\t\t\tILogger logger)\n" +
            "\t\t{\n" +
            "\t\t\tArgumentNullException.ThrowIfNull(webview);\n" +
            "\t\t\t_webviewReadyTask = TryInitializeWebView2();\n" +
            "\t\t}\n" +
            "#elif WEBVIEW2_MAUI\n" +
            "\t\tinternal WebView2WebViewManager(WebView2Control webview)\n" +
            "\t\t{\n" +
            "\t\t\tArgumentNullException.ThrowIfNull(webview);\n" +
            "\t\t\t_webviewReadyTask = TryInitializeWebView2();\n" +
            "\t\t}\n" +
            "#endif\n" +
            "\t\tprotected override void NavigateCore(Uri absoluteUri)\n\t\t{\n" +
            "\t\t\t\tvar isWebviewInitialized = await _webviewReadyTask;\n\n" +
            "\t\t\t\tif (isWebviewInitialized)\n\t\t\t\t{\n\t\t\t\t}\n" +
            "\t\t}\n" +
            "\t\tprotected override void SendMessage(string message)\n\t\t{\n" +
            "\t\t\tvar coreWebView = _webview.CoreWebView2;\n" +
            "\t\t}\n" +
            "\t\tinternal void MarkAsDisposing()\n\t\t{\n\t\t\t_isDisposing = true;\n\t\t}\n" +
            "\t}\n}\n";

        ChangeReport.Patches.Clear();
        var mgrOutput = RunEditor(
            inputRelativeDirectory: "SharedSource",
            inputFileName: "WebView2WebViewManager.cs",
            outputFileName: "WebView2WebViewManager.cs",
            source: upstreamManager);

        Assert.Contains("bool deferWebViewInit = false", mgrOutput, StringComparison.Ordinal);
        Assert.Contains("public Task<bool> EnsureLocalWebViewAsync(WebView2Control? webview = null)", mgrOutput, StringComparison.Ordinal);
        Assert.Contains("internal void AttachLocalWebView(WebView2Control webview)", mgrOutput, StringComparison.Ordinal);
        Assert.Contains("_pendingUrl = url;", mgrOutput, StringComparison.Ordinal);
        Assert.Contains("_pendingHtml = htmlContent;", mgrOutput, StringComparison.Ordinal);
        Assert.Contains("var coreWebView = _webview?.CoreWebView2;", mgrOutput, StringComparison.Ordinal);
        Assert.Contains("_deferredReadyTcs?.TrySetResult(false);", mgrOutput, StringComparison.Ordinal);
        // MAUI constructor must remain untouched.
        var mauiIdx = mgrOutput.IndexOf("#elif WEBVIEW2_MAUI", StringComparison.Ordinal);
        Assert.True(mauiIdx > 0);
        Assert.DoesNotContain("deferWebViewInit", mgrOutput[mauiIdx..], StringComparison.Ordinal);
        Assert.DoesNotContain(ChangeReport.Patches, p => p.Problem && !p.Result.Contains("WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", StringComparison.Ordinal));
    }

    private static string RunEditor(string inputRelativeDirectory, string inputFileName, string outputFileName, string source)
    {
        var root = Path.Combine(Path.GetTempPath(), "editwebview-allow-drop", Guid.NewGuid().ToString("n"));
        var inputDir = Path.Combine(root, "in", inputRelativeDirectory);
        var outputDir = Path.Combine(root, "out");
        Directory.CreateDirectory(inputDir);
        Directory.CreateDirectory(outputDir);
        File.WriteAllText(Path.Combine(inputDir, inputFileName), source.Replace("\r\n", "\n"));

        var editor = new Editor(Path.Combine(inputDir, inputFileName));
        editor.Edit();
        editor.WriteAllText(outputDir);
        return File.ReadAllText(Path.Combine(outputDir, outputFileName));
    }

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RemoteBlazorWebView.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Could not find the repository root from the test output directory.");
    }
}

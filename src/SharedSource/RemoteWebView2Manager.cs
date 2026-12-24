//using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
//using Microsoft.AspNetCore.Components.WebView.WebView2;
using Microsoft.Extensions.FileProviders;
using System;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using PeakSWC.RemoteBlazorWebView;
using Microsoft.Extensions.Logging;
using System.Threading.Tasks;

#if WEBVIEW2_WINFORMS
using Microsoft.Web.WebView2;
using Microsoft.Web.WebView2.Core;
using Microsoft.AspNetCore.Components.WebView.WebView2;
using WebView2Control = Microsoft.Web.WebView2.WinForms.WebView2;
//using Microsoft.AspNetCore.Components.WebView;
using Microsoft.AspNetCore.Components;
#elif WEBVIEW2_WPF
using Microsoft.Web.WebView2;
using Microsoft.Web.WebView2.Core;
using WebView2Control = Microsoft.Web.WebView2.Wpf.IWebView2;
using Microsoft.AspNetCore.Components;
//using Microsoft.AspNetCore.Components.WebView;
#endif 

namespace PeakSWC.RemoteWebView
{
    public class RemoteWebView2Manager : PeakSWC.RemoteBlazorWebView.WebView2WebViewManager
    {
        Uri url;
        private readonly RenderAckFilter renderAcks = new();
        private RemoteWebView RemoteWebView { get; }
        private IBlazorWebView BlazorWebView { get; }
        public RemoteWebView2Manager(IBlazorWebView blazorWebView, WebView2Control? webview, IServiceProvider services, Dispatcher dispatcher, IFileProvider fileProvider, JSComponentConfigurationStore store, string hostPageRelativePath, string hostPagePathWithinFileProvider, Action<UrlLoadingEventArgs> externalNavigationStarting, Action<BlazorWebViewInitializingEventArgs> blazorWebViewInitializing, Action<BlazorWebViewInitializedEventArgs> blazorWebViewInitialized, ILogger logger, bool deferWebViewInit = false) : base(webview, services, dispatcher, fileProvider,store, hostPageRelativePath, hostPagePathWithinFileProvider, externalNavigationStarting, blazorWebViewInitializing, blazorWebViewInitialized,logger, deferWebViewInit)
        {
            BlazorWebView = blazorWebView;
            RemoteWebView = new RemoteWebView(
                blazorWebView,
                hostPageRelativePath + "/" + hostPagePathWithinFileProvider,
                dispatcher,
                new OptimizedCompositeFileProvider(new EmbeddedFileProvider(typeof(RemoteWebView).Assembly), StaticWebAssetsLoader.UseStaticWebAssets(fileProvider)),
                logger
                );

            RemoteWebView.OnWebMessageReceived += RemoteOnWebMessageReceived;
            RemoteWebView.Initialize();
            
            this.url = new Uri($"https://{HostAddressHelper.GetAppHostAddress()}/");
        }
        private void RemoteOnWebMessageReceived(object? sender, string e)
        {
            this.Dispatcher.InvokeAsync(() =>
            {
                var source = RemoteMessageUrl.Rewrite(sender?.ToString(), BlazorWebView.ServerUri, BlazorWebView.Id, RemoteWebView.HostHtmlPath, this.url);
                // Control can move between browsers mid-batch; keep render acknowledgements one per batch, in order.
                foreach (var message in renderAcks.OnReceived(e))
                    MessageReceived(source, message);
            });
        }

        protected override void NavigateCore(Uri absoluteUri)
        {
            this.url = absoluteUri;
            RemoteWebView.NavigateToUrl(absoluteUri.AbsoluteUri);
        }

        protected override void SendMessage(string message)
        {
            renderAcks.OnSending(message);
            RemoteWebView.SendMessage(message);
        }

        protected override async ValueTask DisposeAsyncCore()
        {
            await base.DisposeAsyncCore();
            await RemoteWebView.DisposeAsyncCore();
        }
    }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Channels;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.Extensions.FileProviders;
using PeakSWC.RemoteBlazorWebView;
using Photino.NET;

namespace PeakSWC.RemoteWebView
{
    public class PhotinoWebViewManager : WebViewManager
    {
        private readonly PhotinoWindow _window;
        private readonly RenderAckFilter _renderAcks = new();
        private readonly Channel<string> _webMessages = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        // On Windows, we can't use a custom scheme to host the initial HTML,
        // because webview2 won't let you do top-level navigation to such a URL.
        // On Linux/Mac, we must use a custom scheme, because their webviews
        // don't have a way to intercept http:// scheme requests.
        public static readonly string BlazorAppScheme = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? "http"
            : "app";

        public static readonly string AppBaseUri = $"{BlazorAppScheme}://{HostAddressHelper.GetAppHostAddress()}/";

        public PhotinoWebViewManager(PhotinoWindow window, IServiceProvider provider, Dispatcher dispatcher, Uri appBaseUri, IFileProvider fileProvider, JSComponentConfigurationStore jsComponents, string hostPageRelativePath)
            : base(provider, dispatcher, appBaseUri, fileProvider, jsComponents, hostPageRelativePath)
        {
            _window = window ?? throw new ArgumentNullException(nameof(window));
            _window.WebMessageReceived += OnWebMessageReceived;

            // WebViewManager processes IPC on its dispatcher. Dispatching each native event through a separate task
            // can reorder WebView messages (including render acknowledgements and event invocations). A single reader
            // keeps Photino's native arrival order while still moving work off the browser UI thread, which is needed
            // while AttachPage is awaiting initialization.
            _ = Task.Run(ProcessWebMessagesAsync);
        }

        private void OnWebMessageReceived(object? sender, string message)
        {
            _webMessages.Writer.TryWrite(message);
        }

        private async Task ProcessWebMessagesAsync()
        {
            await foreach (var message in _webMessages.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                // TODO: Fix this. Photino should ideally tell us the URL that the message comes from so we
                // know whether to trust it. Currently it's hardcoded to trust messages from any source, including
                // if the webview is somehow navigated to an external URL.
                foreach (var orderedMessage in _renderAcks.OnReceived(message))
                    MessageReceived(new Uri(AppBaseUri), orderedMessage);
            }
        }

        public Stream? HandleWebRequest(object sender, string schema, string url, out string? contentType)
        {
            // It would be better if we were told whether or not this is a navigation request, but
            // since we're not, guess.
            var hasFileExtension = url.LastIndexOf('.') > url.LastIndexOf('/');

            if (url.StartsWith(AppBaseUri, StringComparison.Ordinal)
                && TryGetResponseContent(url, !hasFileExtension, out var _, out var _, out var content, out var headers))
            {
                if (headers.TryGetValue("Content-Type", out contentType))
                {
                    return content;
                }
                else
                {
                    contentType = "text/html; charset=utf-8";
                    return content;
                }  
            }
            else
            {
                contentType = default;
                return null;
            }
        }

        protected override void NavigateCore(Uri absoluteUri)
        {
            _window.Load(absoluteUri);
        }

        protected override void SendMessage(string message)
        {
            _renderAcks.OnSending(message);
            _window.SendWebMessage(message);
        }

        protected override ValueTask DisposeAsyncCore()
        {
            _window.WebMessageReceived -= OnWebMessageReceived;
            _webMessages.Writer.TryComplete();
            return base.DisposeAsyncCore();
        }
    }
}

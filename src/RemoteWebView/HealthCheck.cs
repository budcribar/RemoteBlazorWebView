using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http.Headers;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace PeakSWC.RemoteWebView
{
    internal static class HealthCheck
    {
        /// <summary>
        /// Waits until the server's health endpoint returns a successful response or until a timeout occurs.
        /// </summary>
        /// <param name="healthCheckUrl">The URL of the server's health check endpoint.</param>
        /// <param name="httpHandler">The HTTP handler configured to bypass SSL certificate validation.</param>
        /// <param name="timeoutSeconds">Maximum time to wait for the server to become healthy.</param>
        /// <param name="retryIntervalSeconds">Time interval between health check attempts.</param>
        /// <returns>True if the server is healthy within the timeout; otherwise, false.</returns>
        public static async Task<bool> WaitAsync(string healthCheckUrl, int timeoutSeconds = 30, int retryIntervalSeconds = 1)
        {
            if (!TryGetHealthUri(healthCheckUrl, timeoutSeconds, out var uri))
                return false;

            using var httpClient = new HttpClient(new SocketsHttpHandler
            {
                SslOptions = { RemoteCertificateValidationCallback = TrustedServerCertificates.Validate },
            }) { Timeout = TimeSpan.FromSeconds(2) };
            httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var timeout = TimeSpan.FromSeconds(timeoutSeconds);
            var delay = TimeSpan.FromSeconds(Math.Max(1, retryIntervalSeconds));
            var startTime = DateTime.UtcNow;

            while (DateTime.UtcNow - startTime < timeout)
            {
                if (await TryOnceAsync(httpClient, uri, delay).ConfigureAwait(false))
                    return true;

                await Task.Delay(delay).ConfigureAwait(false);
            }

            Console.WriteLine("Server health check timed out.");
            return false;
        }

        private static bool TryGetHealthUri(string healthCheckUrl, int timeoutSeconds, out Uri uri)
        {
            if (string.IsNullOrWhiteSpace(healthCheckUrl) ||
                timeoutSeconds <= 0 ||
                !Uri.TryCreate(healthCheckUrl, UriKind.Absolute, out uri!) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                uri = null!;
                return false;
            }

            return true;
        }

        private static async Task<bool> TryOnceAsync(HttpClient httpClient, Uri uri, TimeSpan delay)
        {
            try
            {
                using var response = await httpClient.GetAsync(uri).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                    return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                if (uri.Scheme != Uri.UriSchemeHttp)
                    Console.WriteLine($"Health check request failed: {ex.Message}. Retrying in {delay.Seconds} seconds...");
            }

            if (uri.Scheme != Uri.UriSchemeHttp)
                return false;

            try
            {
                using var h2Request = new HttpRequestMessage(HttpMethod.Get, uri)
                {
                    Version = System.Net.HttpVersion.Version20,
                    VersionPolicy = HttpVersionPolicy.RequestVersionExact
                };
                using var h2Response = await httpClient.SendAsync(h2Request).ConfigureAwait(false);
                if (h2Response.IsSuccessStatusCode)
                    return true;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                Console.WriteLine($"Health check request failed: {ex.Message}. Retrying in {delay.Seconds} seconds...");
            }

            return false;
        }
    }
}

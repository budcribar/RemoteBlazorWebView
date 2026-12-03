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
            if (string.IsNullOrWhiteSpace(healthCheckUrl) ||
                !Uri.TryCreate(healthCheckUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                timeoutSeconds <= 0)
            {
                return false;
            }

            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var timeout = TimeSpan.FromSeconds(timeoutSeconds);
            var delay = TimeSpan.FromSeconds(Math.Max(1, retryIntervalSeconds));
            var startTime = DateTime.UtcNow;

            while (DateTime.UtcNow - startTime < timeout)
            {
                try
                {
                    using var response = await httpClient.GetAsync(uri);
                    if (response.IsSuccessStatusCode)
                    {
                        return true;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
                {
                    if (uri.Scheme != Uri.UriSchemeHttp)
                        Console.WriteLine($"Health check request failed: {ex.Message}. Retrying in {delay.Seconds} seconds...");
                }

                if (uri.Scheme == Uri.UriSchemeHttp)
                {
                    try
                    {
                        using var h2Request = new HttpRequestMessage(HttpMethod.Get, uri)
                        {
                            Version = System.Net.HttpVersion.Version20,
                            VersionPolicy = HttpVersionPolicy.RequestVersionExact
                        };
                        using var h2Response = await httpClient.SendAsync(h2Request);
                        if (h2Response.IsSuccessStatusCode)
                        {
                            return true;
                        }
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
                    {
                        Console.WriteLine($"Health check request failed: {ex.Message}. Retrying in {delay.Seconds} seconds...");
                    }
                }

                await Task.Delay(delay);
            }

            Console.WriteLine("Server health check timed out.");
            return false;
        }
    }
}

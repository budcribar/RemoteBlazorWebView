using Grpc.Net.Client;
using PeakSWC.RemoteWebView; // Essential for accessing WebViewIPC and related classes
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.FileProviders;
using System.Diagnostics;
using System.Net;

namespace Client
{
    static class Program
    {
        private const string DefaultServerAddress = "https://localhost:5001";

        private static (string HttpAddress, string GrpcAddress) ResolveServerAddresses()
        {
            bool isRust = string.Equals(Environment.GetEnvironmentVariable("Rust"), "true", StringComparison.OrdinalIgnoreCase);
            string httpAddress = Environment.GetEnvironmentVariable("REMOTEWEBVIEW_HTTP_URI")
                ?? (isRust ? "http://127.0.0.1:5001" : DefaultServerAddress);
            string grpcAddress = Environment.GetEnvironmentVariable("REMOTEWEBVIEW_GRPC_URI")
                ?? (isRust ? "http://127.0.0.1:5002" : httpAddress);

            if (grpcAddress.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
            }

            return (httpAddress.TrimEnd('/'), grpcAddress.TrimEnd('/'));
        }

        static async Task<int> Main(string[] args)
        {
            using CancellationTokenSource cts = new();
            Console.WriteLine("Starting FileClient...");

            Console.CancelKeyPress += (sender, eventArgs) =>
            {
                Console.WriteLine("Ctrl+C pressed. Cancelling...");
                cts.Cancel();  // Signal cancellation
                eventArgs.Cancel = true;  // Prevent immediate termination
            };

            // Parse and validate command-line arguments
            if (args.Length < 1)
            {
                Console.WriteLine("Usage: FileClientApp <clientId>");
                Console.WriteLine("Example: FileClientApp 1e32d82e-2333-49ff-8675-15aa1a088bf1");
                return 1; // Exit with error code
            }

            string clientIdInput = args[0];
            if (!Guid.TryParse(clientIdInput, out Guid clientGuid))
            {
                Console.WriteLine($"Error: '{clientIdInput}' is not a valid GUID.");
                Console.WriteLine("Please provide a valid GUID as the clientId.");
                return 1; // Exit with error code
            }

            var (httpServerAddress, grpcServerAddress) = ResolveServerAddresses();

            // Replace fixed delay with health check
            bool serverIsHealthy = await Utilities.WaitForServerHealthAsync($"{httpServerAddress}/health");

            if (!serverIsHealthy)
            {
                Console.WriteLine("Server health check failed. Exiting application.");
                return 1; // Exit with error code
            }

            // Default certificate validation. The health check above already required a trusted certificate.
            using var channel = GrpcChannel.ForAddress(grpcServerAddress);

            // Create the WebViewIPC client
            var grpcClient = new WebViewIPC.WebViewIPCClient(channel);

            var tempDirectory = Path.Combine(AppContext.BaseDirectory, "client_cache");
            Directory.CreateDirectory(tempDirectory);

            using var loggerFactory = LoggerFactory.Create(builder =>
            {
                builder.AddConsole();
            });
            ILogger<ClientFileSyncManager> logger = loggerFactory.CreateLogger<ClientFileSyncManager>();

            var client = new WebViewIPC.WebViewIPCClient(channel);
            client.CreateWebView(new CreateWebViewRequest { Id = clientGuid.ToString(), HtmlHostPath = "index.html", Markup = "", Group = "group", HostName = Dns.GetHostName(), Pid = Environment.ProcessId, ProcessName = Process.GetCurrentProcess().ProcessName, EnableMirrors = true }, cancellationToken: cts.Token);

            // Instantiate the FileClient with the provided client GUID
            var fileClient = new ClientFileSyncManager(grpcClient, clientGuid,"index.html", new PhysicalFileProvider(tempDirectory),(e)=> Console.Write(e.Message),  logger);

            // Define the list of files to synchronize by creating them in a temp directory
            Utilities.CreateTestFiles(tempDirectory);
            Utilities.CreateTestEnvironment(tempDirectory);
          
            try
            {
                // Start handling file synchronization requests from the server
                fileClient.HandleServerRequests(cts.Token);

                Console.WriteLine("File synchronization initiated.");
                
                await Task.Delay(Timeout.Infinite, cts.Token);

                // Initiate shutdown
                await fileClient.CloseAsync();
            }
            catch (Grpc.Core.RpcException rpcEx)
            {
                Console.WriteLine($"gRPC Error: {rpcEx.Status.Detail}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Unexpected Error: {ex.Message}");
            }

            Console.WriteLine("FileClient has exited.");
            return 0; 
        }

        

    }
}

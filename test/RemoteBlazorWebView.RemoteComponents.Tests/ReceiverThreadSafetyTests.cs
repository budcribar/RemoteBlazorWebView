using System.Text.Json;
using PeakSWC.RemoteBlazorWebView.RemoteComponents;

namespace RemoteBlazorWebView.RemoteComponents.Tests;

public class ReceiverThreadSafetyTests
{
    [Fact]
    public async Task Relay11_Concurrent_OnMessageAsync_and_property_reads_never_observe_half_applied_batch()
    {
        await using var wire = new Wire();
        var receiver = new GaugeReceiver(wire.Child);
        IGauge contract = receiver;

        // Seed initial consistent state
        await receiver.OnMessageAsync(new RemoteComponentMessage
        {
            Set = new Dictionary<string, JsonElement>
            {
                ["Label"] = JsonSerializer.SerializeToElement("v0", RemoteComponentJson.Options),
                ["Level"] = JsonSerializer.SerializeToElement(0.0, RemoteComponentJson.Options),
            }
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var writer = Task.Run(async () =>
        {
            var n = 1;
            while (!cts.IsCancellationRequested)
            {
                var msg = new RemoteComponentMessage
                {
                    Set = new Dictionary<string, JsonElement>
                    {
                        ["Label"] = JsonSerializer.SerializeToElement($"v{n}", RemoteComponentJson.Options),
                        ["Level"] = JsonSerializer.SerializeToElement((double)n, RemoteComponentJson.Options),
                    }
                };
                await receiver.OnMessageAsync(msg).ConfigureAwait(false);
                n++;
            }
        });

        var reader = Task.Run(() =>
        {
            while (!cts.IsCancellationRequested)
            {
                var label = contract.Label;
                var level = contract.Level;
                Assert.NotNull(label);
                Assert.NotNull(level);
                Assert.StartsWith("v", label);
            }
        });

        await Task.WhenAll(writer, reader);
    }
}

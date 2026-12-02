using PeakSWC.RemoteWebView.Agent;
using PeakSWC.RemoteWebView.Agents;

namespace StaticContentCache.Tests;

public class AgentUninstallTests
{
    private static AgentHello Hello(string id, string name = "PC-1") => new()
    {
        MachineId = id,
        MachineName = name,
        AgentVersion = "1.2.0",
        ConsentCeiling = ConsentMode.ConsentAlwaysAsk,
    };

    [Fact]
    public async Task UninstallRpcd_forwards_flags_and_returns_first_progress()
    {
        var registry = new AgentRegistry();
        var conn = registry.Register(Hello("m-1"), "10.0.0.1", null, group: "shop-a");

        var call = registry.UninstallRpcdAsync("m-1", removeApp: true, removeAgent: true, removeSavedState: false, approved: true, approvedBy: "shop", adminKeyConfigured: true, adminKeyValid: true, groupScope: "shop-a", CancellationToken.None);

        var cmd = await conn.Commands.ReadAsync();
        Assert.Equal(HubCommand.BodyOneofCase.UninstallRpcd, cmd.BodyCase);
        Assert.True(cmd.UninstallRpcd.RemoveApp);
        Assert.True(cmd.UninstallRpcd.RemoveAgent);
        Assert.False(cmd.UninstallRpcd.RemoveSavedState);
        Assert.True(cmd.UninstallRpcd.Approved);
        Assert.Equal("shop", cmd.UninstallRpcd.ApprovedBy);

        registry.OnUninstallProgress(conn, new UninstallRpcdProgress
        {
            RequestId = "uninst-1",
            Stage = "waiting",
            Detail = "Waiting for RPCD to become idle.",
            RemoveApp = true,
            RemoveAgent = true,
            RemoveSavedState = false,
        });

        var outcome = await call;
        Assert.NotNull(outcome.Progress);
        Assert.Equal("uninst-1", outcome.Progress!.RequestId);
        Assert.Equal("waiting", outcome.Progress.Stage);
        Assert.False(outcome.Progress.Terminal);
    }

    [Fact]
    public async Task UninstallRpcd_disconnect_during_agent_removal_completes_watchers_as_succeeded()
    {
        var registry = new AgentRegistry();
        var conn = registry.Register(Hello("m-1"), "10.0.0.1", null, group: "shop-a");

        var call = registry.UninstallRpcdAsync("m-1", true, true, true, approved: true, approvedBy: "shop", true, true, "shop-a", CancellationToken.None);
        _ = await conn.Commands.ReadAsync();

        registry.OnUninstallProgress(conn, new UninstallRpcdProgress
        {
            RequestId = "uninst-2",
            Stage = "uninstalling",
            Detail = "Uninstalling RPCD.",
            RemoveApp = true,
            RemoveAgent = true,
            RemoveSavedState = true,
        });
        var outcome = await call;
        Assert.Equal("uninstalling", outcome.Progress!.Stage);

        var watch = registry.OpenUninstallWatch("m-1", "uninst-2", true, true, "shop-a");
        Assert.NotNull(watch.Subscription);
        using var sub = watch.Subscription!;

        var replayed = await sub.Reader.ReadAsync();
        Assert.Equal("uninstalling", replayed.Stage);

        registry.Disconnect(conn);

        var completed = await sub.Reader.ReadAsync();
        Assert.Equal("succeeded", completed.Stage);
        Assert.True(completed.Terminal);
        Assert.False(await sub.Reader.WaitToReadAsync());
        Assert.Equal("succeeded", registry.GetLatestUninstall("m-1")?.Stage);
    }

    [Fact]
    public async Task UninstallRpcd_times_out_as_too_old_when_agent_does_not_answer()
    {
        var registry = new AgentRegistry { UpdateAckTimeout = TimeSpan.FromMilliseconds(40) };
        _ = registry.Register(Hello("m-old"), "10.0.0.1", null, group: "shop-a");

        var outcome = await registry.UninstallRpcdAsync("m-old", true, true, true, approved: true, approvedBy: "shop", true, true, "shop-a", CancellationToken.None);
        Assert.True(outcome.TooOld);
        Assert.Equal(AgentRegistry.TooOldForUninstallError, outcome.Error);
    }

    [Fact]
    public async Task UninstallRpcd_checks_auth_group_and_offline()
    {
        var registry = new AgentRegistry();
        var conn = registry.Register(Hello("m-1"), "10.0.0.1", null, group: "shop-a");

        var denied = await registry.UninstallRpcdAsync("m-1", true, true, true, true, "shop", adminKeyConfigured: true, adminKeyValid: false, groupScope: null, CancellationToken.None);
        Assert.True(denied.Denied);

        var wrongGroup = await registry.UninstallRpcdAsync("m-1", true, true, true, true, "shop", true, true, groupScope: "shop-b", CancellationToken.None);
        Assert.True(wrongGroup.NotFound);

        registry.Disconnect(conn);
        var offline = await registry.UninstallRpcdAsync("m-1", true, true, true, true, "shop", true, true, groupScope: "shop-a", CancellationToken.None);
        Assert.True(offline.Offline);
        Assert.False(registry.CancelUninstallRpcd("m-1", "uninst-1", "shop-a", out var cancelError));
        Assert.Equal(AgentRegistry.OfflineError, cancelError);
    }

    [Fact]
    public async Task CancelUninstallRpcd_queues_command_for_online_agent()
    {
        var registry = new AgentRegistry();
        var conn = registry.Register(Hello("m-1"), "10.0.0.1", null, group: "shop-a");

        Assert.True(registry.CancelUninstallRpcd("m-1", "req-9", "shop-a", out var error));
        Assert.Equal(string.Empty, error);

        var cmd = await conn.Commands.ReadAsync();
        Assert.Equal(HubCommand.BodyOneofCase.CancelUninstallRpcd, cmd.BodyCase);
        Assert.Equal("req-9", cmd.CancelUninstallRpcd.RequestId);
    }
}

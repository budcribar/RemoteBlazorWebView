using PeakSWC.RemoteWebView.Agent;
using PeakSWC.RemoteWebView.Agents;

namespace StaticContentCache.Tests;

/// <summary>The shop test list version a PC saved (RPCD's test-settings.json) reaches Admin's agent list, so the portal can count the PCs that have it.</summary>
public class AgentTestPlanRevisionTests
{
    [Fact]
    public void TheSavedTestPlanRevision_IsListed_FromHelloAndHeartbeat()
    {
        var registry = new AgentRegistry();
        var connection = registry.Register(new AgentHello { MachineId = "m-1", MachineName = "PC-1", AgentVersion = "1.0.0", TestPlanRevision = 3 }, "10.0.0.1", null);
        Assert.Equal(3, registry.GetAgent("m-1")!.TestPlanRevision);

        registry.OnHeartbeat(connection, new Heartbeat { TestPlanRevision = 4 });
        Assert.Equal(4, registry.GetAgent("m-1")!.TestPlanRevision);

        registry.OnHeartbeat(connection, new Heartbeat());
        Assert.Equal(0, registry.GetAgent("m-1")!.TestPlanRevision);
    }
}

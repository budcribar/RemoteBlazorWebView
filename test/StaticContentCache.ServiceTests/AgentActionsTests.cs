using System.Security.Claims;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using PeakSWC.RemoteWebView;
using PeakSWC.RemoteWebView.Agent;
using PeakSWC.RemoteWebView.Agents;

namespace StaticContentCache.Tests;

/// <summary>WatchActions: what technicians did on each computer, for the shop's activity log in Admin.</summary>
public class AgentActionsTests
{
    private static AgentHello Hello(string machineId) => new() { MachineId = machineId, MachineName = "PC-" + machineId, AgentVersion = "1.0.0", ConsentCeiling = ConsentMode.ConsentUnattendedAllowed };

    private static AgentAdminService Service(AgentRegistry registry, string? groupScope) =>
        new(NullLogger<AgentAdminService>.Instance, registry, AgentOptions.Create(null, null),
            new FixedPolicy(new AgentAdminAccessDecision(Allowed: true, GroupScope: groupScope, UnattendedAuthorized: true)));

    private static List<TechnicianAction> Drain(ActionsSubscription subscription)
    {
        var list = new List<TechnicianAction>();
        while (subscription.Reader.TryRead(out var action))
            list.Add(action);
        return list;
    }

    [Fact]
    public async Task Start_and_end_record_the_signed_in_user_not_the_name_the_caller_sent()
    {
        var registry = new AgentRegistry();
        registry.Register(Hello("m-1"), "10.0.0.1", null, group: "shop-a");
        var service = Service(registry, "shop-a");
        var pat = new CallContext("u-1", "Pat Lee");
        using var live = registry.SubscribeActions();

        Assert.True((await service.StartSession(new StartSessionRequest { MachineId = "m-1", Unattended = true, Requester = "Somebody Else" }, pat)).Accepted);
        // Refused: a start is already in progress. Nothing happened, so nothing is recorded.
        Assert.False((await service.StartSession(new StartSessionRequest { MachineId = "m-1", Unattended = true }, pat)).Accepted);
        await service.EndSession(new EndSessionRequest { MachineId = "m-1", Requester = "Pat Lee (AI connector)" }, pat);
        await service.EndSession(new EndSessionRequest { MachineId = "nope" }, pat);

        var actions = Drain(live);
        Assert.Equal([AgentRegistry.ActionSessionStarted, AgentRegistry.ActionSessionEnded], actions.Select(a => a.Action));
        Assert.Equal(["Pat Lee", "Pat Lee (AI connector)"], actions.Select(a => a.Requester));
        Assert.Equal("Unattended", actions[0].Detail);
        Assert.All(actions, a => Assert.Equal(("u-1", "m-1", "PC-m-1", "shop-a"), (a.UserId, a.MachineId, a.MachineName, a.Group)));

        // A subscriber that was away gets the same actions, with the same ids.
        using var later = registry.SubscribeActions();
        Assert.Equal(actions.Select(a => a.ActionId), Drain(later).Select(a => a.ActionId));
    }

    [Fact]
    public async Task Cancelled_start_names_the_computer()
    {
        var registry = new AgentRegistry();
        registry.Register(Hello("m-1"), "10.0.0.1", null, group: "shop-a");
        var service = Service(registry, "shop-a");
        var pat = new CallContext("u-1", "Pat Lee");
        var start = await service.StartSession(new StartSessionRequest { MachineId = "m-1" }, pat);
        await service.CancelLaunch(new CancelCommand { RequestId = start.RequestId }, pat);

        using var subscription = registry.SubscribeActions();
        var cancelled = Drain(subscription).Last();
        Assert.Equal((AgentRegistry.ActionSessionStartCancelled, "m-1", "u-1"), (cancelled.Action, cancelled.MachineId, cancelled.UserId));
    }

    [Fact]
    public async Task Update_and_uninstall_say_what_was_asked_and_whether_the_computer_refused()
    {
        var registry = new AgentRegistry();
        var connection = registry.Register(Hello("m-1"), "10.0.0.1", null, group: "shop-a");
        var service = Service(registry, "shop-a");
        var pat = new CallContext("u-1", "Pat Lee");

        var update = service.UpdateRpcd(new UpdateRpcdAdminRequest { MachineId = "m-1", Channel = "stable", Approved = true, ApprovedBy = "admin-website" }, pat);
        var sent = await connection.Commands.ReadAsync();
        registry.OnUpdateProgress(connection, new UpdateRpcdProgress { RequestId = sent.UpdateRpcd.RequestId, Stage = "refused" });
        await update;

        var uninstall = service.UninstallRpcd(new UninstallRpcdAdminRequest { MachineId = "m-1", RemoveApp = true, RemoveAgent = true, Approved = true }, pat);
        sent = await connection.Commands.ReadAsync();
        registry.OnUninstallProgress(connection, new UninstallRpcdProgress { RequestId = sent.UninstallRpcd.RequestId, Stage = "uninstalling" });
        await uninstall;

        using var subscription = registry.SubscribeActions();
        var actions = Drain(subscription);
        Assert.Equal([(AgentRegistry.ActionUpdateRequested, "stable (refused by the computer)", "admin-website"),
            (AgentRegistry.ActionUninstallRequested, "app, agent", "")], actions.Select(a => (a.Action, a.Detail, a.ApprovedBy)));
    }

    [Fact]
    public void A_fix_is_recorded_once_for_whoever_started_the_session()
    {
        var registry = new AgentRegistry();
        var connection = registry.Register(Hello("m-1"), "10.0.0.1", null, group: "shop-a");
        using var live = registry.SubscribeActions();
        Heartbeat Fix(string session, string title) => new() { SessionRunning = true, SessionId = session, ActivityKind = "fix", ActivitySummary = title };

        // Someone at the PC, with no technician's session.
        registry.OnHeartbeat(connection, Fix("local", "Applying fix · Clear temp files"));
        Assert.Empty(Drain(live));
        registry.OnHeartbeat(connection, new Heartbeat());

        var started = registry.StartSession("m-1", true, "Pat Lee", "https://relay.example", true, true, "shop-a", "u-1").Response;
        registry.OnProgress(connection, new LaunchProgress { RequestId = started.RequestId, SessionId = started.SessionId, Stage = LaunchStage.StageReady });
        registry.OnHeartbeat(connection, new Heartbeat { SessionRunning = true, SessionId = started.SessionId });
        registry.OnHeartbeat(connection, Fix(started.SessionId, "Applying fix · Clear temp files"));
        registry.OnHeartbeat(connection, Fix(started.SessionId, "Applying fix · Clear temp files"));
        registry.OnHeartbeat(connection, Fix(started.SessionId, "Applying fix · Reset network"));

        var fixes = Drain(live);
        Assert.Equal(["Applying fix · Clear temp files", "Applying fix · Reset network"], fixes.Select(a => a.Detail));
        Assert.All(fixes, a => Assert.Equal((AgentRegistry.ActionFixStarted, "u-1", "Pat Lee"), (a.Action, a.UserId, a.Requester)));
    }

    [Fact]
    public void Only_the_newest_actions_are_kept()
    {
        var registry = new AgentRegistry();
        registry.Register(Hello("m-1"), "10.0.0.1", null);
        registry.RecordAction("unknown", "x", null, null);
        for (int i = 0; i < AgentRegistry.MaxRecentActions + 5; i++)
            registry.RecordAction("m-1", "x", null, null, i.ToString());
        using var subscription = registry.SubscribeActions();
        var kept = Drain(subscription);
        Assert.Equal(AgentRegistry.MaxRecentActions, kept.Count);
        Assert.Equal("5", kept[0].Detail);
    }

    [Fact]
    public async Task WatchActions_refuses_a_shops_own_ticket_and_replays_to_the_admin_site()
    {
        var registry = new AgentRegistry();
        registry.Register(Hello("m-1"), "10.0.0.1", null, group: "shop-a");
        registry.RecordAction("m-1", AgentRegistry.ActionSessionStarted, "u-1", "Pat Lee");

        var refused = await Assert.ThrowsAsync<RpcException>(() => Service(registry, "shop-a").WatchActions(new Empty(), new Writer(null), new CallContext("u-1", "Pat Lee")));
        Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);

        using var stop = new CancellationTokenSource();
        var writer = new Writer(stop);
        await Service(registry, null).WatchActions(new Empty(), writer, new CallContext("svc", "Admin", stop.Token));
        Assert.Equal("Pat Lee", Assert.Single(writer.Written).Requester);
    }

    /// <summary>Ends the call after the first message.</summary>
    private sealed class Writer(CancellationTokenSource? stop) : IServerStreamWriter<TechnicianAction>
    {
        public List<TechnicianAction> Written { get; } = [];
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(TechnicianAction message)
        {
            Written.Add(message);
            stop?.Cancel();
            return Task.CompletedTask;
        }
        public Task WriteAsync(TechnicianAction message, CancellationToken cancellationToken) => WriteAsync(message);
    }

    private sealed class FixedPolicy(AgentAdminAccessDecision decision) : IAgentTenantPolicy
    {
        public AgentEnrollmentDecision CheckEnrollment(string? enrollmentKey, AgentOptions options) => throw new NotSupportedException();
        public AgentAdminAccessDecision CheckAdminAccess(HttpContext? httpContext, string? adminKeyHeader, AgentOptions options) => decision;
    }

    private sealed class CallContext : ServerCallContext
    {
        private readonly CancellationToken token;
        public CallContext(string userId, string name, CancellationToken token = default)
        {
            this.token = token;
            UserState["__HttpContext"] = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", userId), new Claim("name", name)], "test")),
            };
        }
        protected override string MethodCore => "test";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "peer";
        protected override DateTime DeadlineCore => DateTime.MaxValue;
        protected override Metadata RequestHeadersCore { get; } = new();
        protected override CancellationToken CancellationTokenCore => token;
        protected override Metadata ResponseTrailersCore { get; } = new();
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore { get; } = new(null, new Dictionary<string, List<AuthProperty>>());
        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) => throw new NotSupportedException();
        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}

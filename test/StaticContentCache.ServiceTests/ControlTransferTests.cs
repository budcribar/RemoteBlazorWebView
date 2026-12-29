using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using PeakSWC.RemoteWebView;
using PeakSWC.RemoteWebView.Services;

namespace StaticContentCache.Tests;

[CollectionDefinition("RestartGracePeriod", DisableParallelization = true)]
public sealed class RestartGracePeriodCollection
{
}

/// <summary>
/// Sharing control: who controls a session, who may hand it over or take it, what happens when the controller leaves,
/// and the roster every browser is sent. Drives BrowserIPCService directly, with one fake browser stream per connection.
/// </summary>
[Collection("RestartGracePeriod")]
public class ControlTransferTests
{
    [Fact]
    public async Task The_session_goes_on_when_the_owner_connects_just_after_the_controller_left()
    {
        await using var s = new Session();
        var remote = s.Join("remote");
        await s.Send("remote", 1);
        await WaitFor(() => s.State.PrimaryClientId == "remote");
        remote.Leave();
        await Task.Delay(BrowserIPCService.PrimaryStreamRestartHandoff / 4);
        s.Join("owner", owner: true);
        await WaitFor(() => s.State.PrimaryClientId == "owner");
        await Task.Delay(BrowserIPCService.PrimaryStreamRestartHandoff + TimeSpan.FromSeconds(1));
        Assert.True(s.IsRegistered, "The session was shut down although the owner is attached and in control");
    }

    [Fact]
    public async Task When_the_app_sent_an_owner_key_an_owner_claim_without_the_token_is_ignored()
    {
        await using var s = new Session(ownerKey: "app-secret");
        var remote = s.Join("remote");
        await s.Send("remote", 1);
        await WaitFor(() => s.State.PrimaryClientId == "remote");

        // A remote user who adds ?role=owner to the mirror link: the page claims to be the owner, but has no token.
        s.Join("spoof", owner: true);
        await WaitFor(() => remote.LastRoster()?.Any(p => p.Id == "spoof") == true); // joined and announced
        await s.SetPrimary("spoof", "spoof"); // "Take control"

        Assert.Equal("", s.State.OwnerClientId);
        Assert.Equal("remote", s.State.PrimaryClientId);
        Assert.DoesNotContain(remote.LastRoster()!, p => p.Owner);
    }

    [Fact]
    public async Task When_the_app_sent_an_owner_key_the_owner_page_with_the_token_is_the_owner()
    {
        await using var s = new Session(ownerKey: "app-secret");
        s.Join("owner", owner: true, ownerToken: s.State.OwnerToken);

        await WaitFor(() => s.State.OwnerClientId == "owner" && s.State.PrimaryClientId == "owner");
    }

    [Fact]
    public async Task The_app_hears_the_roster_when_it_asked_for_it()
    {
        await using var s = new Session();
        var host = s.CaptureHost();
        s.State.IPC.ParticipantEvents = true;

        s.Join("owner", owner: true);

        await WaitFor(() => host.Messages.Any(m => m.StartsWith("participants:", StringComparison.Ordinal) && m.Contains("\"owner\"", StringComparison.Ordinal)));
        Assert.Contains(host.Messages, m => m.Contains("\"name\":\"\"", StringComparison.Ordinal)); // no sign-in here: empty name
    }

    [Fact]
    public async Task An_app_that_did_not_ask_never_gets_the_roster()
    {
        await using var s = new Session();
        var host = s.CaptureHost();
        var owner = s.Join("owner", owner: true);

        await WaitFor(() => owner.LastRoster() is not null); // the browsers have had it
        Assert.DoesNotContain(host.Messages, m => m.StartsWith("participants:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_first_connection_to_send_claims_control()
    {
        await using var s = new Session();
        s.Join("a");

        Assert.Equal("", s.State.PrimaryClientId);
        Assert.True((await s.Send("a", 1)).Success);

        Assert.Equal("a", s.State.PrimaryClientId);
        Assert.Equal(2u, s.State.BrowserIPC.SequenceNum);
    }

    [Fact]
    public async Task Input_from_a_connection_without_control_is_dropped()
    {
        await using var s = new Session();
        s.Join("a");
        s.Join("b");
        await s.Send("a", 1);

        var response = await s.Send("b", 2); // the number the relay expects next, but b does not have control

        Assert.True(response.Success);
        Assert.Equal("a", s.State.PrimaryClientId);
        Assert.Equal(2u, s.State.BrowserIPC.SequenceNum); // not forwarded
        Assert.Empty(s.State.BrowserIPC.MessageDictionary); // and not parked either
    }

    [Fact]
    public async Task Input_that_was_waiting_its_turn_when_control_moved_is_dropped()
    {
        await using var s = new Session();
        var host = s.CaptureHost();
        s.Join("a");
        s.Join("b");
        await s.Send("a", 1);

        // Hold the relay's ordering lock so a's next message passes the control check and then waits.
        var turn = s.State.BrowserIPC.Semaphore;
        await turn.WaitAsync();
        var late = s.Send("a", 2);
        await Task.Delay(100);
        var handOff = s.SetPrimary("a", "b"); // control moves while that message is still waiting
        await WaitFor(() => s.State.PrimaryClientId == "b");
        turn.Release();
        Assert.True((await late).Success);
        await handOff;

        await s.Send("b", 1);
        await WaitFor(() => host.Messages.Contains("m1-b"));
        Assert.DoesNotContain("m2-a", host.Messages);          // not forwarded to the app
        Assert.Empty(s.State.BrowserIPC.MessageDictionary);    // and not parked to take b's number 2 later
        Assert.Equal(2u, s.State.BrowserIPC.SequenceNum);
    }

    [Fact]
    public async Task Give_and_take_at_the_same_moment_leave_everyone_agreeing_on_who_has_control()
    {
        for (var round = 0; round < 25; round++)
        {
            await using var s = new Session();
            var owner = s.Join("owner", owner: true);
            var remote = s.Join("remote");
            await WaitFor(() => s.State.PrimaryClientId == "owner");
            await s.SetPrimary("owner", "remote");

            // The remote user gives control back while the owner takes it, and the owner gives it again at once.
            await Task.WhenAll(
                Task.Run(() => s.SetPrimary("remote", "owner")),
                Task.Run(() => s.SetPrimary("owner", "owner")),
                Task.Run(() => s.SetPrimary("owner", "remote")));

            // Whatever order the three were handled in, the last thing each browser is told matches the relay.
            var actual = s.State.PrimaryClientId;
            bool Agrees(Connection browser) =>
                browser.LastRoster()?.SingleOrDefault(p => p.Primary)?.Id == actual &&
                browser.Messages.LastOrDefault(m => m.StartsWith("primaryChanged:", StringComparison.Ordinal)) == $"primaryChanged:{actual}"; // none yet: not agreed yet
            await WaitFor(() => Agrees(owner) && Agrees(remote));
            await Task.Delay(50); // nothing later contradicts it
            Assert.True(Agrees(owner) && Agrees(remote));
            Assert.Equal(actual, s.State.PrimaryClientId);
        }
    }

    [Fact]
    public async Task The_controller_can_restart_the_app_and_every_browser_is_told()
    {
        await using var s = new Session();
        var host = s.CaptureHost();
        var owner = s.Join("owner", owner: true);
        var remote = s.Join("remote");
        await WaitFor(() => s.State.PrimaryClientId == "owner");
        await s.SetPrimary("owner", "remote");

        await s.Restart("remote");

        await WaitFor(() => host.Messages.Contains("refreshed:")); // what a browser refresh sends: apps need nothing new
        await WaitFor(() => owner.Messages.Contains("restarting:") && remote.Messages.Contains("restarting:"));
    }

    [Fact]
    public async Task The_owner_can_restart_the_app_without_having_control()
    {
        await using var s = new Session();
        var host = s.CaptureHost();
        s.Join("owner", owner: true);
        s.Join("remote");
        await WaitFor(() => s.State.PrimaryClientId == "owner");
        await s.SetPrimary("owner", "remote");

        await s.Restart("owner");

        await WaitFor(() => host.Messages.Contains("refreshed:"));
    }

    [Fact]
    public async Task A_connection_without_control_cannot_restart_the_app()
    {
        await using var s = new Session();
        var host = s.CaptureHost();
        s.Join("owner", owner: true);
        var remote = s.Join("remote");
        var viewer = s.Join("viewer");
        await WaitFor(() => s.State.PrimaryClientId == "owner");

        await s.Restart("remote");   // attached, but neither the controller nor the owner
        await s.Restart("viewer");
        await s.Restart("stranger"); // not attached at all
        await s.Restart("");
        await Task.Delay(200);

        Assert.DoesNotContain("refreshed:", host.Messages);
        Assert.DoesNotContain("restarting:", remote.Messages);
        Assert.DoesNotContain("restarting:", viewer.Messages);
    }

    [Fact]
    public async Task Pressing_restart_twice_restarts_once()
    {
        await using var s = new Session();
        var host = s.CaptureHost();
        s.Join("owner", owner: true);
        await WaitFor(() => s.State.PrimaryClientId == "owner");

        await s.Restart("owner");
        await s.Restart("owner");
        await WaitFor(() => host.Messages.Contains("refreshed:"));
        await Task.Delay(200);

        Assert.Single(host.Messages, m => m == "refreshed:");
    }

    [Fact]
    public async Task An_app_that_does_not_shut_down_after_a_restart_request_is_dropped()
    {
        var before = BrowserIPCService.RestartGracePeriod;
        BrowserIPCService.RestartGracePeriod = TimeSpan.FromMilliseconds(300);
        try
        {
            await using var s = new Session();
            s.Join("owner", owner: true);
            await WaitFor(() => s.State.PrimaryClientId == "owner");

            await s.Restart("owner");

            await WaitFor(() => !s.IsRegistered); // the relay gave up on it, as it does after a refresh
        }
        finally
        {
            BrowserIPCService.RestartGracePeriod = before;
        }
    }

    [Fact]
    public async Task Restart_for_an_unknown_session_does_nothing()
    {
        await using var s = new Session();
        var ex = await Record.ExceptionAsync(() => s.Ipc.Restart(new RestartRequest { Id = Guid.NewGuid().ToString(), ClientId = "a" }, new CallContext(CancellationToken.None)));
        Assert.Null(ex);
    }

    [Fact]
    public async Task Primary_disconnect_waits_for_a_concurrent_restart_instead_of_shutting_down()
    {
        var before = BrowserIPCService.PrimaryStreamRestartHandoff;
        BrowserIPCService.PrimaryStreamRestartHandoff = TimeSpan.FromSeconds(2);
        try
        {
            await using var s = new Session();
            var host = s.CaptureHost();
            var primary = s.Join("primary", owner: true);
            await WaitFor(() => s.State.PrimaryClientId == "primary");

            primary.Leave();
            await Task.Delay(100);
            Assert.True(s.IsRegistered);

            Assert.True(s.State.TryRequestRestart());
            await primary.Stream.WaitAsync(TimeSpan.FromSeconds(1));

            Assert.True(s.IsRegistered);
            Assert.DoesNotContain("shutdown:", host.Messages);
        }
        finally
        {
            BrowserIPCService.PrimaryStreamRestartHandoff = before;
        }
    }

    [Fact]
    public async Task Primary_disconnect_shuts_down_when_no_restart_arrives_in_the_handoff_window()
    {
        var before = BrowserIPCService.PrimaryStreamRestartHandoff;
        BrowserIPCService.PrimaryStreamRestartHandoff = TimeSpan.FromMilliseconds(150);
        try
        {
            await using var s = new Session();
            var host = s.CaptureHost();
            var primary = s.Join("primary", owner: true);
            await WaitFor(() => s.State.PrimaryClientId == "primary");

            primary.Leave();
            await primary.Stream.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.False(s.IsRegistered);
            Assert.Equal(SessionEndReason.ControllerLeft, s.State.EndReason);
            await WaitFor(() => host.Messages.Contains("shutdown:"));
        }
        finally
        {
            BrowserIPCService.PrimaryStreamRestartHandoff = before;
        }
    }

    [Fact]
    public async Task The_owner_takes_control_when_it_joins_after_someone_else_claimed_it()
    {
        await using var s = new Session();
        var remote = s.Join("remote");
        await s.Send("remote", 1);
        await s.Send("remote", 2);
        Assert.Equal("remote", s.State.PrimaryClientId);

        s.Join("owner", owner: true);

        await WaitFor(() => s.State.PrimaryClientId == "owner");
        Assert.Equal("owner", s.State.OwnerClientId);
        Assert.Equal(1u, s.State.BrowserIPC.SequenceNum); // a hand-off: the new controller starts at 1
        await WaitFor(() => remote.Messages.Contains("primaryChanged:owner"));
    }

    [Fact]
    public async Task An_owner_that_is_already_in_control_keeps_its_message_numbering()
    {
        // The owner's own surface is the /app page: it sends its first messages before its stream opens. Resetting the
        // numbering at that point would strand everything it sends afterwards.
        await using var s = new Session();
        await s.Send("owner", 1);
        await s.Send("owner", 2);
        Assert.Equal(3u, s.State.BrowserIPC.SequenceNum);

        s.Join("owner", owner: true);
        await WaitFor(() => s.State.OwnerControlInitialized);

        Assert.Equal("owner", s.State.PrimaryClientId);
        Assert.Equal(3u, s.State.BrowserIPC.SequenceNum);
        await s.Send("owner", 3);
        Assert.Equal(4u, s.State.BrowserIPC.SequenceNum); // forwarded, not parked
        Assert.Empty(s.State.BrowserIPC.MessageDictionary);
    }

    [Fact]
    public async Task An_owner_that_joins_first_is_the_controller_without_sending_anything()
    {
        await using var s = new Session();
        var owner = s.Join("owner", owner: true);

        await WaitFor(() => s.State.PrimaryClientId == "owner");
        Assert.Equal(1u, s.State.BrowserIPC.SequenceNum);
        await WaitFor(() => owner.Messages.Contains("primaryChanged:owner"));
    }

    [Fact]
    public async Task The_owner_only_takes_control_automatically_once()
    {
        await using var s = new Session();
        var first = s.Join("owner", owner: true);
        s.Join("remote");
        await WaitFor(() => s.State.PrimaryClientId == "owner");
        await s.SetPrimary("owner", "remote");
        Assert.Equal("remote", s.State.PrimaryClientId);

        // The owner's page reconnects (same client id): it must not grab control back on its own.
        first.Leave();
        await WaitFor(() => !s.State.IPC.HasConnection("owner"));
        s.Join("owner", owner: true);
        await WaitFor(() => s.State.IPC.HasConnection("owner"));
        await Task.Delay(200);

        Assert.Equal("remote", s.State.PrimaryClientId);
    }

    [Fact]
    public async Task The_controller_can_give_control_and_the_numbering_restarts()
    {
        await using var s = new Session();
        var owner = s.Join("owner", owner: true);
        var remote = s.Join("remote");
        await WaitFor(() => s.State.PrimaryClientId == "owner");
        await s.Send("owner", 1);
        Assert.Equal(2u, s.State.BrowserIPC.SequenceNum);

        await s.SetPrimary(requester: "owner", target: "remote");

        Assert.Equal("remote", s.State.PrimaryClientId);
        Assert.Equal(1u, s.State.BrowserIPC.SequenceNum);
        await WaitFor(() => owner.Messages.Contains("primaryChanged:remote") && remote.Messages.Contains("primaryChanged:remote"));

        // The previous controller is muted at once; the new one is heard from 1.
        await s.Send("owner", 2);
        Assert.Equal(1u, s.State.BrowserIPC.SequenceNum);
        await s.Send("remote", 1);
        Assert.Equal(2u, s.State.BrowserIPC.SequenceNum);
    }

    [Fact]
    public async Task A_remote_connection_cannot_take_control()
    {
        await using var s = new Session();
        s.Join("owner", owner: true);
        s.Join("remote");
        s.Join("viewer");
        await WaitFor(() => s.State.PrimaryClientId == "owner");

        await s.SetPrimary(requester: "remote", target: "remote");
        Assert.Equal("owner", s.State.PrimaryClientId);

        await s.SetPrimary(requester: "viewer", target: "viewer");
        Assert.Equal("owner", s.State.PrimaryClientId);

        await s.SetPrimary(requester: "viewer", target: "remote"); // nor hand it to someone else
        Assert.Equal("owner", s.State.PrimaryClientId);

        await s.SetPrimary(requester: "nobody", target: "nobody"); // nor can a connection that is not in the session
        Assert.Equal("owner", s.State.PrimaryClientId);
    }

    [Fact]
    public async Task The_owner_can_always_take_control_back_but_only_for_itself()
    {
        await using var s = new Session();
        s.Join("owner", owner: true);
        s.Join("remote");
        s.Join("viewer");
        await WaitFor(() => s.State.PrimaryClientId == "owner");
        await s.SetPrimary("owner", "remote");
        Assert.Equal("remote", s.State.PrimaryClientId);

        await s.SetPrimary(requester: "owner", target: "viewer"); // not the controller now: can't pass it around
        Assert.Equal("remote", s.State.PrimaryClientId);

        await s.SetPrimary(requester: "owner", target: "owner");
        Assert.Equal("owner", s.State.PrimaryClientId);
    }

    [Fact]
    public async Task A_remote_user_who_handed_control_to_the_owner_can_take_it_back()
    {
        await using var s = new Session();
        var owner = s.Join("owner", owner: true);
        s.Join("remote");
        s.Join("viewer");
        await WaitFor(() => s.State.PrimaryClientId == "owner");
        await s.SetPrimary("owner", "remote");

        await s.SetPrimary(requester: "remote", target: "owner"); // lends it to the person at the PC
        Assert.Equal("owner", s.State.PrimaryClientId);
        await WaitFor(() => owner.LastRoster()?.SingleOrDefault(p => p.Lender)?.Id == "remote");

        await s.SetPrimary(requester: "viewer", target: "viewer"); // nobody else can
        Assert.Equal("owner", s.State.PrimaryClientId);
        await s.SetPrimary(requester: "remote", target: "viewer"); // and the lender only for itself
        Assert.Equal("owner", s.State.PrimaryClientId);

        await s.SetPrimary(requester: "remote", target: "remote"); // nobody at the PC: takes it back
        Assert.Equal("remote", s.State.PrimaryClientId);
        await WaitFor(() => owner.LastRoster() is { } r && r.Single(p => p.Primary).Id == "remote" && !r.Any(p => p.Lender));
    }

    [Fact]
    public async Task The_loan_ends_when_the_owner_moves_control_on()
    {
        await using var s = new Session();
        s.Join("owner", owner: true);
        s.Join("remote");
        s.Join("viewer");
        await WaitFor(() => s.State.PrimaryClientId == "owner");
        await s.SetPrimary("owner", "remote");
        await s.SetPrimary("remote", "owner");

        await s.SetPrimary("owner", "viewer"); // the owner hands it to someone else
        await s.SetPrimary("viewer", "owner"); // who gives it back

        await s.SetPrimary(requester: "remote", target: "remote"); // the old loan is over
        Assert.Equal("owner", s.State.PrimaryClientId);
    }

    [Fact]
    public async Task Control_is_not_given_to_a_connection_that_is_not_attached()
    {
        await using var s = new Session();
        s.Join("owner", owner: true);
        await WaitFor(() => s.State.PrimaryClientId == "owner");

        await s.SetPrimary("owner", "ghost");
        Assert.Equal("owner", s.State.PrimaryClientId);

        await s.SetPrimary("owner", "");
        Assert.Equal("owner", s.State.PrimaryClientId);
    }

    [Fact]
    public async Task SetPrimary_for_an_unknown_session_does_nothing()
    {
        await using var s = new Session();
        await s.Ipc.SetPrimary(new SetPrimaryRequest { Id = Guid.NewGuid().ToString(), ClientId = "a", Target = "a" }, new CallContext(CancellationToken.None));
        Assert.Equal("", s.State.PrimaryClientId);
    }

    [Fact]
    public async Task When_the_controller_leaves_control_returns_to_the_owner()
    {
        await using var s = new Session();
        var owner = s.Join("owner", owner: true);
        var remote = s.Join("remote");
        await WaitFor(() => s.State.PrimaryClientId == "owner");
        await s.SetPrimary("owner", "remote");
        await s.Send("remote", 1);

        remote.Leave(); // the remote user's tab closes while it has control

        await WaitFor(() => s.State.PrimaryClientId == "owner");
        await WaitFor(() => s.State.BrowserIPC.SequenceNum == 1u); // reset just after control moves
        Assert.False(s.State.Token.IsCancellationRequested); // the session goes on
        await WaitFor(() => owner.Messages.Contains("primaryChanged:owner"));
        await WaitFor(() => owner.LastRoster() is { } r && r.Select(p => p.Id).SequenceEqual(["owner"]));
    }

    [Fact]
    public async Task A_browser_that_leaves_as_soon_as_it_has_joined_is_not_left_in_the_session()
    {
        await using var s = new Session();
        for (int i = 0; i < 50; i++) // the relay has had no time to start serving it
            s.Join("gone-" + i).Leave();

        await WaitFor(() => !Enumerable.Range(0, 50).Any(i => s.State.IPC.HasConnection("gone-" + i)));
    }

    [Fact]
    public async Task A_viewer_leaving_changes_nothing_but_the_roster()
    {
        await using var s = new Session();
        var owner = s.Join("owner", owner: true);
        await WaitFor(() => s.State.PrimaryClientId == "owner");
        var viewer = s.Join("viewer");
        await WaitFor(() => owner.LastRoster()?.Count == 2);

        viewer.Leave();

        await WaitFor(() => owner.LastRoster()?.Count == 1);
        Assert.Equal("owner", s.State.PrimaryClientId);
        Assert.False(s.State.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task The_roster_lists_connections_in_the_order_they_joined_with_their_roles()
    {
        // The first remote connection is the one control is shared with; later ones are read-only viewers. Browsers work
        // that out from the order of this list.
        await using var s = new Session();
        var owner = s.Join("owner", owner: true);
        await WaitFor(() => s.State.PrimaryClientId == "owner");
        var names = new[] { "remote", "viewer-1", "viewer-2", "viewer-3", "viewer-4" };
        foreach (var name in names)
        {
            s.Join(name);
            await WaitFor(() => s.State.IPC.HasConnection(name));
        }

        await WaitFor(() => owner.LastRoster()?.Count == 6);
        var roster = owner.LastRoster()!;
        Assert.Equal(new[] { "owner" }.Concat(names), roster.Select(p => p.Id));
        Assert.Equal(new[] { true, false, false, false, false, false }, roster.Select(p => p.Owner));
        Assert.Equal(new[] { true, false, false, false, false, false }, roster.Select(p => p.Primary));

        await s.SetPrimary("owner", "remote");
        await WaitFor(() => owner.LastRoster() is { } r && r.Single(p => p.Primary).Id == "remote");
        Assert.Equal(new[] { "owner" }.Concat(names), owner.LastRoster()!.Select(p => p.Id)); // order is unchanged by a hand-off
    }

    [Fact]
    public async Task Every_connection_is_sent_the_same_roster()
    {
        await using var s = new Session();
        var owner = s.Join("owner", owner: true);
        await WaitFor(() => s.State.PrimaryClientId == "owner");
        var remote = s.Join("remote");
        await WaitFor(() => s.State.IPC.HasConnection("remote"));
        var viewer = s.Join("viewer");

        foreach (var c in new[] { owner, remote, viewer })
            await WaitFor(() => c.LastRoster() is { Count: 3 } r && r[0].Id == "owner" && r[1].Id == "remote" && r[2].Id == "viewer");
    }

    [Fact]
    public async Task A_client_id_with_quotes_cannot_break_the_roster()
    {
        await using var s = new Session();
        const string odd = "a\"b\\c<d>";
        var c = s.Join(odd, owner: true);

        await WaitFor(() => c.LastRoster()?.Count == 1);
        Assert.Equal(odd, c.LastRoster()![0].Id);
    }

    // ---- helpers ----

    // ---- A clientId is public (the roster sends every one to every browser); the key is what makes a request a connection's own ----

    [Fact]
    public async Task A_viewer_cannot_take_control_by_naming_the_controller_as_the_requester()
    {
        await using var s = new Session();
        s.Join("owner", owner: true);
        s.Join("remote");
        var viewer = s.Join("viewer");
        await WaitFor(() => s.State.PrimaryClientId == "owner" && viewer.LastRoster()?.Count == 3);
        await s.SetPrimary("owner", "remote");
        await WaitFor(() => viewer.LastRoster()!.Single(p => p.Primary).Id == "remote");
        var controller = viewer.LastRoster()!.Single(p => p.Primary).Id; // what the viewer's own roster tells it

        await s.SetPrimary(requester: controller, target: "viewer", key: Session.KeyOf("viewer")); // with its own key
        await s.SetPrimary(requester: controller, target: "viewer", key: "");                      // with none
        await s.SetPrimary(requester: "owner", target: "owner", key: Session.KeyOf("viewer"));     // or as the owner taking it back

        Assert.Equal("remote", s.State.PrimaryClientId);
    }

    [Fact]
    public async Task Input_that_names_the_controller_without_its_key_is_refused()
    {
        await using var s = new Session();
        var host = s.CaptureHost();
        s.Join("owner", owner: true);
        s.Join("viewer");
        await WaitFor(() => s.State.PrimaryClientId == "owner");

        var forged = await s.Send("owner", 1, key: Session.KeyOf("viewer"));
        var keyless = await s.Send("owner", 1, key: "");

        Assert.False(forged.Success);
        Assert.False(keyless.Success);
        Assert.Equal(1u, s.State.BrowserIPC.SequenceNum); // nothing reached the app
        Assert.Empty(s.State.BrowserIPC.MessageDictionary);

        Assert.True((await s.Send("owner", 1)).Success); // the controller itself is unaffected
        await WaitFor(() => host.Messages.Contains("m1-owner"));
    }

    [Fact]
    public async Task A_viewer_cannot_restart_the_app_by_naming_the_owner_or_the_controller()
    {
        await using var s = new Session();
        var host = s.CaptureHost();
        s.Join("owner", owner: true);
        s.Join("remote");
        s.Join("viewer");
        await WaitFor(() => s.State.PrimaryClientId == "owner");
        await s.SetPrimary("owner", "remote");

        await s.Restart("owner", key: Session.KeyOf("viewer"));
        await s.Restart("remote", key: Session.KeyOf("viewer"));
        await s.Restart("remote", key: "");

        Assert.Equal(0, s.State.RestartRequested);
        Assert.DoesNotContain(host.Messages, m => m.StartsWith("refreshed:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_second_stream_under_a_known_clientId_needs_its_key()
    {
        await using var s = new Session();
        var owner = s.Join("owner", owner: true);
        await WaitFor(() => s.State.PrimaryClientId == "owner" && owner.LastRoster()?.Count == 1);

        var impostor = s.Join("owner", key: "not-the-owners-key");
        await impostor.Stream.WaitAsync(TimeSpan.FromSeconds(5)); // refused: the stream ends at once

        Assert.Null(impostor.LastRoster());              // it was told nothing
        Assert.Single(owner.LastRoster()!);              // and nobody was told about it
        Assert.Equal("owner", s.State.PrimaryClientId);  // its leaving is not the controller leaving
        Assert.True(s.IsRegistered);
    }

    [Fact]
    public async Task The_owners_clientId_cannot_be_taken_over_after_the_owner_has_left()
    {
        await using var s = new Session();
        var owner = s.Join("owner", owner: true);
        var remote = s.Join("remote");
        await WaitFor(() => s.State.PrimaryClientId == "owner" && remote.LastRoster()?.Count == 2);
        await s.SetPrimary("owner", "remote");
        owner.Leave();
        await owner.Stream.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("owner", s.State.OwnerClientId); // the session still names it

        var impostor = s.Join("owner", key: Session.KeyOf("viewer"));
        await impostor.Stream.WaitAsync(TimeSpan.FromSeconds(5));
        await s.SetPrimary(requester: "owner", target: "owner", key: Session.KeyOf("viewer"));

        Assert.Equal("remote", s.State.PrimaryClientId);
    }

    [Fact]
    public async Task Before_anyone_has_control_a_request_with_no_clientId_cannot_hand_it_out()
    {
        await using var s = new Session();
        var viewer = s.Join("viewer");
        await WaitFor(() => viewer.LastRoster()?.Count == 1);
        Assert.Equal("", s.State.PrimaryClientId);

        await s.SetPrimary(requester: "", target: "viewer", key: "");

        Assert.Equal("", s.State.PrimaryClientId);
    }

    [Fact]
    public async Task The_first_message_of_the_controlling_page_fixes_its_key_before_its_stream_opens()
    {
        await using var s = new Session();
        Assert.True((await s.Send("a", 1)).Success); // "connected:" goes out before the page opens its stream

        var impostor = s.Join("a", key: "another-key");
        await impostor.Stream.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False((await s.Send("a", 2, key: "another-key")).Success);

        var page = s.Join("a");
        await WaitFor(() => page.LastRoster()?.Count == 1);
        Assert.True((await s.Send("a", 2)).Success);
        Assert.Equal(3u, s.State.BrowserIPC.SequenceNum);
    }

    [Fact]
    public async Task Pages_that_send_no_key_work_as_before()
    {
        await using var s = new Session();
        s.Join("owner", owner: true, key: "");
        var remote = s.Join("remote", key: "");
        await WaitFor(() => s.State.PrimaryClientId == "owner" && remote.LastRoster()?.Count == 2);

        await s.SetPrimary("owner", "remote", key: "");
        Assert.Equal("remote", s.State.PrimaryClientId);
        Assert.True((await s.Send("remote", 1, key: "")).Success);
        Assert.Equal(2u, s.State.BrowserIPC.SequenceNum);

        await s.SetPrimary("owner", "owner", key: "");
        Assert.Equal("owner", s.State.PrimaryClientId);
    }

    private static async Task WaitFor(Func<bool> condition, int milliseconds = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting for the relay.");
            await Task.Delay(20);
        }
    }

    private sealed record Participant(string Id, bool Owner, bool Primary, bool Lender = false);

    private sealed class Connection(Task stream, CancellationTokenSource cancel, Writer writer) : IDisposable
    {
        public Task Stream => stream;
        public IReadOnlyCollection<string> Messages => writer.Messages;
        public void Leave()
        {
            try { cancel.Cancel(); } catch (ObjectDisposedException) { }
        }
        public void Dispose() => cancel.Dispose();

        /// <summary>The most recent "participants:" message this browser was sent, or null if none yet.</summary>
        public List<Participant>? LastRoster()
        {
            var last = writer.Messages.LastOrDefault(m => m.StartsWith("participants:", StringComparison.Ordinal));
            if (last is null) return null;
            using var doc = JsonDocument.Parse(last["participants:".Length..]);
            return [.. doc.RootElement.EnumerateArray().Select(e =>
                new Participant(e.GetProperty("id").GetString()!, e.GetProperty("owner").GetBoolean(), e.GetProperty("primary").GetBoolean(),
                    e.TryGetProperty("lender", out var lender) && lender.GetBoolean()))];
        }
    }

    private sealed class Session : IAsyncDisposable
    {
        private readonly List<Connection> connections = [];
        private readonly ConcurrentDictionary<string, TaskCompletionSource<ServiceState>> services;
        public string Id { get; } = Guid.NewGuid().ToString();
        public ServiceState State { get; }
        public BrowserIPCService Ipc { get; }

        public Session(string ownerKey = "")
        {
            services = new ConcurrentDictionary<string, TaskCompletionSource<ServiceState>>();
            State = new ServiceState(NullLogger<RemoteWebViewService>.Instance, true) { Id = Id, OwnerKey = ownerKey };
            var source = new TaskCompletionSource<ServiceState>(TaskCreationOptions.RunContinuationsAsynchronously);
            source.SetResult(State);
            services[Id] = source;
            var channels = new ConcurrentDictionary<string, Channel<string>>();
            var shutdown = new ShutdownService(NullLogger<RemoteWebViewService>.Instance, channels, services);
            Ipc = new BrowserIPCService(NullLogger<RemoteWebViewService>.Instance, services, shutdown);
        }

        /// <summary>Records what the relay forwards to the app (browser input that was accepted).</summary>
        public HostWriter CaptureHost()
        {
            var writer = new HostWriter();
            State.IPC.ClientResponseStream = writer;
            return writer;
        }

        /// <summary>
        /// The secret a page sends with its own requests. Every call below sends the named connection's own key unless
        /// the test passes another: what a different browser, which only knows the clientId, would have to guess.
        /// </summary>
        public static string KeyOf(string clientId) => "key-of-" + clientId;

        /// <summary>A browser opens its stream from the relay (what a page does once, when it starts).</summary>
        public Connection Join(string clientId, bool owner = false, string ownerToken = "", string? key = null)
        {
            var cancel = new CancellationTokenSource();
            var writer = new Writer();
            var stream = Ipc.ReceiveMessage(new ReceiveMessageRequest { Id = Id, ClientId = clientId, ClientKey = key ?? KeyOf(clientId), IsOwner = owner, OwnerToken = ownerToken }, writer, new CallContext(cancel.Token));
            var connection = new Connection(stream, cancel, writer);
            connections.Add(connection);
            return connection;
        }

        /// <summary>A browser sends one message to the app. Every page believes it is the controller until told otherwise.</summary>
        public Task<SendMessageResponse> Send(string clientId, uint sequence, string? key = null) =>
            Ipc.SendMessage(new SendSequenceMessageRequest { Id = Id, ClientId = clientId, ClientKey = key ?? KeyOf(clientId), Sequence = sequence, IsPrimary = true, Message = $"m{sequence}-{clientId}" },
                new CallContext(CancellationToken.None));

        public Task<Google.Protobuf.WellKnownTypes.Empty> Restart(string requester, string? key = null) =>
            Ipc.Restart(new RestartRequest { Id = Id, ClientId = requester, ClientKey = key ?? KeyOf(requester) }, new CallContext(CancellationToken.None));

        /// <summary>The relay still has this session (false once it has been shut down or dropped).</summary>
        public bool IsRegistered => services.ContainsKey(Id);

        public Task<Google.Protobuf.WellKnownTypes.Empty> SetPrimary(string requester, string target, string? key = null) =>
            Ipc.SetPrimary(new SetPrimaryRequest { Id = Id, ClientId = requester, ClientKey = key ?? KeyOf(requester), Target = target }, new CallContext(CancellationToken.None));

        public async ValueTask DisposeAsync()
        {
            services.TryRemove(Id, out _);
            foreach (var c in connections) c.Leave();
            try { await Task.WhenAll(connections.Select(c => c.Stream)).WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* best effort */ }
            await State.DisposeAsync();
            foreach (var c in connections) c.Dispose();
        }
    }

    private sealed class Writer : IServerStreamWriter<StringRequest>
    {
        private readonly ConcurrentQueue<string> messages = new();
        public IReadOnlyCollection<string> Messages => messages;
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(StringRequest message) { messages.Enqueue(message.Request); return Task.CompletedTask; }
        // The relay writes with a token; the interface's default for this overload throws when the token can be cancelled.
        public Task WriteAsync(StringRequest message, CancellationToken cancellationToken) => WriteAsync(message);
    }

    private sealed class HostWriter : IServerStreamWriter<WebMessageResponse>
    {
        private readonly ConcurrentQueue<string> messages = new();
        public IReadOnlyCollection<string> Messages => messages;
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(WebMessageResponse message) { messages.Enqueue(message.Response); return Task.CompletedTask; }
        public Task WriteAsync(WebMessageResponse message, CancellationToken cancellationToken) => WriteAsync(message);
    }

    private sealed class CallContext(CancellationToken token) : ServerCallContext
    {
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

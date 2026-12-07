using Grpc.Core;
using Microsoft.Extensions.Logging;
using PeakSWC.RemoteWebView.Agents;
using System;
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

namespace PeakSWC.RemoteWebView.Services
{
    /// <summary>
    /// AppMessageIPC: a caller asks a connected app to do something and gets one reply. The request goes down the app's
    /// CreateWebView stream as "appMessage:" + <see cref="AppMessageEnvelope"/>; the app's "appReply:" comes back through
    /// <see cref="RemoteWebViewService.SendMessage"/> and is matched here by correlation id. Nobody needs control of the
    /// session, and nothing reaches Blazor or the session's browsers.
    /// </summary>
    public class AppMessageService(
        ILogger<AppMessageService> logger,
        ConcurrentDictionary<string, TaskCompletionSource<ServiceState>> serviceDictionary,
        IRelayAuthorization? authorization = null,
        IUserService? users = null,
        IAgentTenantPolicy? tenantPolicy = null,
        AgentOptions? agentOptions = null) : AppMessageIPC.AppMessageIPCBase
    {
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(5);

        public override async Task<AppMessageReply> Send(AppMessageRequest request, ServerCallContext context)
        {
            if (string.IsNullOrWhiteSpace(request.Id) || !AppMessageWire.IsValidName(request.Name))
                return Fail(AppMessageErrors.InvalidArgument, "A session id and a message name are required.");
            if (request.Payload.Length > AppMessageWire.MaxPayloadLength)
                return Fail(AppMessageErrors.TooLarge, $"The payload is over {AppMessageWire.MaxPayloadLength} characters.");

            if (!serviceDictionary.TryGetValue(request.Id, out var source) || !source.Task.IsCompletedSuccessfully)
                return Fail(AppMessageErrors.NotFound, "No session has that id.");
            var state = source.Task.Result;

            var caller = await CallerAsync(context, state).ConfigureAwait(false);
            if (caller is null)
            {
                logger.LogWarning("App message {Name} to session {Id} refused: the caller may not use this session.", request.Name, request.Id);
                return Fail(AppMessageErrors.NotAllowed, "You may not use this session.");
            }

            if (state.IPC.ClientResponseStream is null || state.Token.IsCancellationRequested)
                return Fail(AppMessageErrors.AppDisconnected, "The app is not connected.");

            var correlationId = Guid.NewGuid().ToString("N");
            var pending = state.AppMessages.TryAdd(correlationId);
            if (pending is null)
                return Fail(AppMessageErrors.TooManyRequests, $"{PendingAppMessages.MaxPending} messages are already waiting on this app.");

            var timeout = request.TimeoutMs == 0 ? DefaultTimeout : TimeSpan.FromMilliseconds(Math.Min(request.TimeoutMs, MaxTimeout.TotalMilliseconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, state.Token);
            try
            {
                var envelope = new AppMessageEnvelope { CorrelationId = correlationId, Name = request.Name, Caller = caller, Payload = request.Payload };
                await state.IPC.WriteToClientAsync(new WebMessageResponse { Response = AppMessageWire.MessagePrefix + AppMessageWire.Format(envelope) }, linked.Token).ConfigureAwait(false);

                var reply = await pending.Task.WaitAsync(timeout, linked.Token).ConfigureAwait(false);
                return new AppMessageReply { Ok = reply.Ok, Payload = reply.Payload, Error = reply.Error, Message = reply.Message };
            }
            catch (TimeoutException ex)
            {
                logger.LogInformation(ex, "App message {Name} to session {Id} timed out after {Timeout}.", request.Name, request.Id, timeout);
                return Fail(AppMessageErrors.Timeout, $"The app did not answer within {timeout.TotalSeconds:0.#} s.");
            }
            catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
            {
                return Fail(AppMessageErrors.AppDisconnected, "The app's connection ended before it answered.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The write failed: the app's stream was completed under it (the session is ending or its call dropped).
                logger.LogDebug(ex, "App message {Name} to session {Id} could not be sent.", request.Name, request.Id);
                return Fail(AppMessageErrors.AppDisconnected, "The app's connection ended before it answered.");
            }
            finally
            {
                state.AppMessages.Remove(correlationId);
            }
        }

        /// <summary>
        /// Who is asking, as the app will be told, or null when they may not use the session. A relay without sign-in lets every
        /// call through (as the browser calls do). Otherwise: a signed-in member of the session's group (the rule for its pages),
        /// or a caller the agent tenant policy (the admin site) scopes to that group, or an unscoped service or admin-key caller.
        /// </summary>
        private async Task<string?> CallerAsync(ServerCallContext context, ServiceState state)
        {
            var http = CallContexts.Http(context);
            var user = http?.User;
            var name = AuthenticatedName(user);

            if (authorization?.Enabled != true)
                return name;

            if (users is not null && await SessionMembership.IsMemberAsync(user, state, users).ConfigureAwait(false))
                return name;

            if (tenantPolicy is not null && agentOptions is not null)
            {
                var decision = await tenantPolicy.CheckAdminAccessAsync(http, AgentAdminService.GetAdminKey(context), agentOptions, context.CancellationToken).ConfigureAwait(false);
                if (MayUseSession(decision, state.Group))
                    return CallerLabel(name, decision);
            }
            return null;
        }

        private static string AuthenticatedName(ClaimsPrincipal? user) =>
            user?.Identity?.IsAuthenticated == true
                ? user.FindFirst("name")?.Value ?? user.Identity.Name ?? string.Empty
                : string.Empty;

        /// <summary>An unscoped service or admin-key caller, or a caller the tenant policy scopes to this session's group.</summary>
        private static bool MayUseSession(AgentAdminAccessDecision decision, string group) =>
            decision.Allowed && (decision.GroupScope is null
                ? decision.UnattendedAuthorized || decision.CallerRole is "service" or "admin"
                : string.Equals(decision.GroupScope, group, StringComparison.Ordinal));

        private static string CallerLabel(string name, AgentAdminAccessDecision decision) =>
            name.Length > 0 ? name : decision.CallerRole ?? "service";

        private static AppMessageReply Fail(string error, string message) => new() { Ok = false, Error = error, Message = message };
    }
}

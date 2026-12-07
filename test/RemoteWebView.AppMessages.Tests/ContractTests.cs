using System.Text.Json.Serialization;
using Grpc.Core;
using PeakSWC.RemoteWebView;
using PeakSWC.RemoteWebView.AppMessages;

namespace RemoteWebView.AppMessages.Tests;

public sealed record RefreshRequest(string Store);
public sealed record RefreshReply(int Orders, string Store);
public sealed record Nothing;

[JsonSerializable(typeof(RefreshRequest))]
[JsonSerializable(typeof(RefreshReply))]
[JsonSerializable(typeof(Nothing))]
internal sealed partial class OrderJson : JsonSerializerContext;

[AppMessageContract(typeof(OrderJson))]
public interface IOrderCommands
{
    [AppMessage("orders.refresh", 1)]
    Task<RefreshReply> RefreshAsync(RefreshRequest request, CancellationToken cancellationToken);

    [AppMessage("orders.refresh", 2)]
    Task<RefreshReply> RefreshV2Async(RefreshRequest request, CancellationToken cancellationToken);

    [AppMessage("orders.busy", 1)]
    Task<Nothing> BusyAsync(Nothing request, CancellationToken cancellationToken);

    [AppMessage("orders.wait", 1)]
    Task<Nothing> WaitAsync(Nothing request, CancellationToken cancellationToken);
}

/// <summary>The app's implementation, as an app would write it.</summary>
internal sealed class OrderCommands : IOrderCommands
{
    public CancellationToken LastToken;

    public Task<RefreshReply> RefreshAsync(RefreshRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new RefreshReply(3, request.Store));

    public Task<RefreshReply> RefreshV2Async(RefreshRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new RefreshReply(30, request.Store.ToUpperInvariant()));

    public Task<Nothing> BusyAsync(Nothing request, CancellationToken cancellationToken) =>
        throw new AppMessageException("busy", "Already refreshing.");

    public Task<Nothing> WaitAsync(Nothing request, CancellationToken cancellationToken)
    {
        LastToken = cancellationToken;
        return Task.FromResult(new Nothing());
    }
}

/// <summary>Stands in for the relay: hands each message to the app's handlers the way RemoteWebView does, and returns the reply.</summary>
internal sealed class InProcessSender(AppMessageHandlers handlers, CancellationToken appToken = default) : IAppMessageSender
{
    public List<(string Name, string Payload)> Sent { get; } = [];

    public async Task<AppMessageResult> SendAsync(string name, string payload, CancellationToken cancellationToken)
    {
        Sent.Add((name, payload));
        var reply = await handlers.DispatchAsync(new AppMessageEnvelope { CorrelationId = "c1", Name = name, Caller = "tester", Payload = payload }, appToken);
        return new AppMessageResult(reply.Ok, reply.Payload, reply.Error, reply.Message);
    }
}

/// <summary>The generated client and Map extension, end to end through the app's real AppMessageHandlers.</summary>
public class ContractTests
{
    private static (OrderCommandsClient Client, InProcessSender Sender, OrderCommands App) Connect(CancellationToken appToken = default)
    {
        var handlers = new AppMessageHandlers();
        var app = new OrderCommands();
        handlers.MapOrderCommands(app);
        var sender = new InProcessSender(handlers, appToken);
        return (new OrderCommandsClient(sender), sender, app);
    }

    [Fact]
    public async Task A_call_goes_through_the_app_and_back_typed()
    {
        var (client, sender, _) = Connect();

        var reply = await client.RefreshAsync(new RefreshRequest("north"), CancellationToken.None);

        Assert.Equal(new RefreshReply(3, "north"), reply);
        Assert.Equal(("orders.refresh@1", """{"Store":"north"}"""), Assert.Single(sender.Sent));
    }

    [Fact]
    public async Task Versions_are_separate_messages()
    {
        var (client, sender, _) = Connect();

        Assert.Equal(new RefreshReply(30, "NORTH"), await client.RefreshV2Async(new RefreshRequest("north"), CancellationToken.None));
        Assert.Equal("orders.refresh@2", sender.Sent.Single().Name);
    }

    [Fact]
    public async Task An_app_error_code_comes_back_as_AppMessageFailedException()
    {
        var (client, _, _) = Connect();

        var failed = await Assert.ThrowsAsync<AppMessageFailedException>(() => client.BusyAsync(new Nothing(), CancellationToken.None));

        Assert.Equal("busy", failed.Code);
        Assert.Equal("orders.busy@1", failed.MessageName);
        Assert.Equal("Already refreshing.", failed.Message);
    }

    [Fact]
    public async Task A_message_the_app_does_not_map_is_unknown_command()
    {
        var sender = new InProcessSender(new AppMessageHandlers());
        var client = new OrderCommandsClient(sender);

        var failed = await Assert.ThrowsAsync<AppMessageFailedException>(() => client.RefreshAsync(new RefreshRequest("x"), CancellationToken.None));

        Assert.Equal("unknown_command", failed.Code);
    }

    [Fact]
    public async Task A_null_request_is_refused_as_invalid_argument()
    {
        var (_, sender, _) = Connect();

        var result = await sender.SendAsync(OrderCommandsMessages.RefreshAsync, "null", CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Equal("invalid_argument", result.Error);
    }

    [Fact]
    public async Task The_handler_gets_the_app_connection_token()
    {
        using var app = new CancellationTokenSource();
        var (client, _, commands) = Connect(app.Token);

        await client.WaitAsync(new Nothing(), CancellationToken.None);

        Assert.Equal(app.Token, commands.LastToken);
    }

    [Fact]
    public void The_names_are_generated()
    {
        Assert.Equal("orders.refresh@1", OrderCommandsMessages.RefreshAsync);
        Assert.Equal(["orders.refresh@1", "orders.refresh@2", "orders.busy@1", "orders.wait@1"], OrderCommandsMessages.AllNames);

        var handlers = new AppMessageHandlers();
        handlers.MapOrderCommands(new OrderCommands());
        Assert.Equal(OrderCommandsMessages.AllNames.Order(), handlers.Names.Order());
    }

    [Fact]
    public async Task GrpcAppMessageSender_sends_one_AppMessageIPC_call_per_message()
    {
        var invoker = new RecordingInvoker(new AppMessageReply { Ok = true, Payload = """{"Orders":7,"Store":"west"}""" });
        var headers = new Metadata { { "x-test", "1" } };
        var sender = new GrpcAppMessageSender(new AppMessageIPC.AppMessageIPCClient(invoker), "session-1", timeoutMs: 1500, headers: () => headers);
        var client = new OrderCommandsClient(sender);

        var reply = await client.RefreshAsync(new RefreshRequest("west"), CancellationToken.None);

        Assert.Equal(new RefreshReply(7, "west"), reply);
        var request = Assert.IsType<AppMessageRequest>(invoker.Request);
        Assert.Equal(("session-1", "orders.refresh@1", """{"Store":"west"}""", 1500u), (request.Id, request.Name, request.Payload, request.TimeoutMs));
        Assert.Equal("/webview.AppMessageIPC/Send", invoker.Method);
        Assert.Same(headers, invoker.Headers);
    }

    [Fact]
    public async Task GrpcAppMessageSender_passes_relay_errors_through()
    {
        var invoker = new RecordingInvoker(new AppMessageReply { Ok = false, Error = "timeout", Message = "The app did not answer within 30 s." });
        var client = new OrderCommandsClient(new GrpcAppMessageSender(new AppMessageIPC.AppMessageIPCClient(invoker), "s"));

        var failed = await Assert.ThrowsAsync<AppMessageFailedException>(() => client.RefreshAsync(new RefreshRequest("x"), CancellationToken.None));

        Assert.Equal("timeout", failed.Code);
    }

    private sealed class RecordingInvoker(AppMessageReply reply) : CallInvoker
    {
        public object? Request;
        public string? Method;
        public Metadata? Headers;

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            Request = request;
            Method = method.FullName;
            Headers = options.Headers;
            return new AsyncUnaryCall<TResponse>(Task.FromResult((TResponse)(object)reply), Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });
        }

        public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) => throw new NotSupportedException();
        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) => throw new NotSupportedException();
        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options) => throw new NotSupportedException();
        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options) => throw new NotSupportedException();
    }
}

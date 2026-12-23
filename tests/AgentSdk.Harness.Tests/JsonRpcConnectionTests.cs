using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Hosting.Processes.Rpc;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public sealed class JsonRpcConnectionTests
{
    [Test]
    public async Task Correlates_Concurrent_Outbound_Requests_And_Responses_Out_Of_Order()
    {
        RecordingLineWriter writer = new();
        using JsonRpcConnection rpc = new(writer);

        Task<JsonElement> first = rpc.SendRequestAsync("alpha", w =>
        {
            w.WriteStartObject();
            w.WriteNumber("seq", 1);
            w.WriteEndObject();
        });
        Task<JsonElement> second = rpc.SendRequestAsync("beta", w =>
        {
            w.WriteStartObject();
            w.WriteNumber("seq", 2);
            w.WriteEndObject();
        });

        await Assert.That(writer.Frames.Count).IsEqualTo(2);

        long id1 = ReadRequestId(writer.Frames[0]);
        long id2 = ReadRequestId(writer.Frames[1]);
        await Assert.That(id1).IsNotEqualTo(id2);

        // Complete second request first, using a stringified id; then complete first request.
        await rpc.ProcessInboundLineAsync(
            Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":"{{id2}}","result":{"name":"beta"} }""")).ConfigureAwait(false);
        await rpc.ProcessInboundLineAsync(
            Encoding.UTF8.GetBytes($$"""{"jsonrpc":"2.0","id":{{id1}},"result":{"name":"alpha"} }""")).ConfigureAwait(false);

        JsonElement result2 = await second.ConfigureAwait(false);
        JsonElement result1 = await first.ConfigureAwait(false);

        await Assert.That(result1.GetProperty("name").GetString()).IsEqualTo("alpha");
        await Assert.That(result2.GetProperty("name").GetString()).IsEqualTo("beta");
    }

    [Test]
    public async Task Remote_Error_Faults_Pending_Request_With_JsonRpcException()
    {
        RecordingLineWriter writer = new();
        using JsonRpcConnection rpc = new(writer);

        Task<JsonElement> pending = rpc.SendRequestAsync("session/new");
        long id = ReadRequestId(writer.Frames[0]);

        await rpc.ProcessInboundLineAsync(
            Encoding.UTF8.GetBytes(
                $$"""{"jsonrpc":"2.0","id":{{id}},"error":{"code":-32000,"message":"Authentication required","data":{"hint":"login"} } }"""))
            .ConfigureAwait(false);

        JsonRpcException? thrown = null;
        try
        {
            await pending.ConfigureAwait(false);
        }
        catch (JsonRpcException ex)
        {
            thrown = ex;
        }

        await Assert.That(thrown).IsNotNull();
        await Assert.That(thrown!.Error.Code).IsEqualTo(-32000);
        await Assert.That(thrown.Error.Message).IsEqualTo("Authentication required");
        await Assert.That(thrown.Error.DataJson).IsEqualTo("""{"hint":"login"}""");
        await Assert.That(thrown.Method).IsEqualTo("session/new");
    }

    [Test]
    public async Task Inbound_Request_Invokes_Handler_And_Writes_Result_Response()
    {
        RecordingLineWriter writer = new();
        string? observedMethod = null;
        int observedValue = 0;

        DelegateRequestHandler handler = new((method, parameters, _) =>
        {
            observedMethod = method;
            observedValue = parameters.GetProperty("x").GetInt32();
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(Encoding.UTF8.GetBytes("""{"ok":true}"""));
        });

        using JsonRpcConnection rpc = new(writer, handler);

        await rpc.ProcessInboundLineAsync(
            Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":42,"method":"tools/ping","params":{"x":7}}"""))
            .ConfigureAwait(false);

        await Assert.That(observedMethod).IsEqualTo("tools/ping");
        await Assert.That(observedValue).IsEqualTo(7);
        await Assert.That(writer.Frames.Count).IsEqualTo(1);

        using JsonDocument doc = JsonDocument.Parse(writer.Frames[0]);
        JsonElement root = doc.RootElement;
        await Assert.That(root.GetProperty("jsonrpc").GetString()).IsEqualTo("2.0");
        await Assert.That(root.GetProperty("id").GetInt32()).IsEqualTo(42);
        await Assert.That(root.GetProperty("result").GetProperty("ok").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task Inbound_Request_Without_Handler_Writes_MethodNotFound_Error()
    {
        RecordingLineWriter writer = new();
        using JsonRpcConnection rpc = new(writer);

        await rpc.ProcessInboundLineAsync(
            Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":"req-9","method":"unknown/op"}"""))
            .ConfigureAwait(false);

        await Assert.That(writer.Frames.Count).IsEqualTo(1);
        using JsonDocument doc = JsonDocument.Parse(writer.Frames[0]);
        JsonElement root = doc.RootElement;
        await Assert.That(root.GetProperty("id").GetString()).IsEqualTo("req-9");
        await Assert.That(root.GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32601);
    }

    [Test]
    public async Task Inbound_Request_Handler_Exceptions_Map_To_JsonRpc_Errors()
    {
        RecordingLineWriter writer = new();
        DelegateRequestHandler handler = new((method, _, _) =>
        {
            if (string.Equals(method, "custom", StringComparison.Ordinal))
            {
                throw new JsonRpcException(new JsonRpcError(-32042, "custom fail", """{"detail":1}"""), method);
            }

            throw new InvalidOperationException("boom");
        });

        using JsonRpcConnection rpc = new(writer, handler);

        await rpc.ProcessInboundLineAsync(
            Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":1,"method":"custom"}"""))
            .ConfigureAwait(false);
        await rpc.ProcessInboundLineAsync(
            Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":2,"method":"internal"}"""))
            .ConfigureAwait(false);

        await Assert.That(writer.Frames.Count).IsEqualTo(2);

        using JsonDocument doc1 = JsonDocument.Parse(writer.Frames[0]);
        await Assert.That(doc1.RootElement.GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32042);
        await Assert.That(doc1.RootElement.GetProperty("error").GetProperty("data").GetProperty("detail").GetInt32()).IsEqualTo(1);

        using JsonDocument doc2 = JsonDocument.Parse(writer.Frames[1]);
        await Assert.That(doc2.RootElement.GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32603);
        await Assert.That(doc2.RootElement.GetProperty("error").GetProperty("message").GetString()).IsEqualTo("boom");
    }

    [Test]
    public async Task Sends_And_Receives_Notifications_Without_Request_Id()
    {
        RecordingLineWriter writer = new();
        List<(string Method, string? Note)> received = [];

        using JsonRpcConnection rpc = new(
            writer,
            notificationHandler: (method, parameters, _) =>
            {
                received.Add((method, parameters.GetProperty("note").GetString()));
                return ValueTask.CompletedTask;
            });

        await rpc.SendNotificationAsync("session/cancel", w =>
        {
            w.WriteStartObject();
            w.WriteString("sessionId", "s-1");
            w.WriteEndObject();
        }).ConfigureAwait(false);

        await Assert.That(writer.Frames.Count).IsEqualTo(1);
        using (JsonDocument outbound = JsonDocument.Parse(writer.Frames[0]))
        {
            await Assert.That(outbound.RootElement.TryGetProperty("id", out _)).IsFalse();
            await Assert.That(outbound.RootElement.GetProperty("method").GetString()).IsEqualTo("session/cancel");
            await Assert.That(outbound.RootElement.GetProperty("params").GetProperty("sessionId").GetString()).IsEqualTo("s-1");
        }

        await rpc.ProcessInboundLineAsync(
            Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","method":"session/update","params":{"note":"hello"}}"""))
            .ConfigureAwait(false);

        await Assert.That(received.Count).IsEqualTo(1);
        await Assert.That(received[0].Method).IsEqualTo("session/update");
        await Assert.That(received[0].Note).IsEqualTo("hello");
    }

    [Test]
    public async Task Cancellation_Cancels_Pending_Outbound_Request()
    {
        RecordingLineWriter writer = new();
        using JsonRpcConnection rpc = new(writer);
        using CancellationTokenSource cts = new();

        Task<JsonElement> pending = rpc.SendRequestAsync("slow/call", ct: cts.Token);
        await cts.CancelAsync().ConfigureAwait(false);

        OperationCanceledException? thrown = null;
        try
        {
            await pending.ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            thrown = ex;
        }

        await Assert.That(thrown).IsNotNull();
    }

    [Test]
    public async Task FailAllPending_Faults_All_InFlight_Requests()
    {
        RecordingLineWriter writer = new();
        using JsonRpcConnection rpc = new(writer);

        Task<JsonElement> req1 = rpc.SendRequestAsync("one");
        Task<JsonElement> req2 = rpc.SendRequestAsync("two");

        rpc.FailAllPending(new IOException("pipe closed"));

        IOException? thrown1 = null;
        IOException? thrown2 = null;
        try
        {
            await req1.ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            thrown1 = ex;
        }

        try
        {
            await req2.ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            thrown2 = ex;
        }

        await Assert.That(thrown1).IsNotNull();
        await Assert.That(thrown2).IsNotNull();
    }

    [Test]
    public async Task Malformed_And_Missing_Envelope_Frames_Throw_AgentProtocolException()
    {
        RecordingLineWriter writer = new();
        using JsonRpcConnection rpc = new(writer);

        // Whitespace-only lines are ignored.
        await rpc.ProcessInboundLineAsync(Encoding.UTF8.GetBytes("   \t  ")).ConfigureAwait(false);

        await Assert.That(async () =>
            await rpc.ProcessInboundLineAsync(Encoding.UTF8.GetBytes("{not-json")).ConfigureAwait(false))
            .Throws<AgentProtocolException>();

        await Assert.That(async () =>
            await rpc.ProcessInboundLineAsync(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0"}""")).ConfigureAwait(false))
            .Throws<AgentProtocolException>();

        await Assert.That(async () =>
            await rpc.ProcessInboundLineAsync(Encoding.UTF8.GetBytes("[1,2,3]")).ConfigureAwait(false))
            .Throws<AgentProtocolException>();
    }

    private static long ReadRequestId(ReadOnlyMemory<byte> frame)
    {
        using JsonDocument doc = JsonDocument.Parse(frame);
        return doc.RootElement.GetProperty("id").GetInt64();
    }

    private sealed class RecordingLineWriter : ILineWriter
    {
        public List<ReadOnlyMemory<byte>> Frames { get; } = [];

        public ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct = default)
        {
            Frames.Add(line.ToArray());
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DelegateRequestHandler(
        Func<string, JsonElement, CancellationToken, ValueTask<ReadOnlyMemory<byte>>> handler) : IJsonRpcRequestHandler
    {
        public ValueTask<ReadOnlyMemory<byte>> HandleRequestAsync(
            string method,
            JsonElement parameters,
            CancellationToken ct = default) => handler(method, parameters, ct);
    }
}

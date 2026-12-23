using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Hosting.Processes.Rpc;
using BenchmarkDotNet.Attributes;

namespace AgentSdk.Benchmarks;

[MemoryDiagnoser]
public class JsonRpcConnectionBenchmarks
{
    private ReadOnlyMemory<byte>[] _notifications = [];
    private ReadOnlyMemory<byte>[] _responses = [];

    [Params(50, 500)]
    public int MessageCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        Random rng = new(42);
        _notifications = new ReadOnlyMemory<byte>[MessageCount];
        _responses = new ReadOnlyMemory<byte>[MessageCount];

        for (int i = 0; i < MessageCount; i++)
        {
            int value = rng.Next(1, 100_000);
            string notification = string.Create(
                CultureInfo.InvariantCulture,
                $"{{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{{\"index\":{i},\"value\":{value}}}}}");
            string response = string.Create(
                CultureInfo.InvariantCulture,
                $"{{\"jsonrpc\":\"2.0\",\"id\":{i + 1},\"result\":{{\"ok\":true,\"value\":{value}}}}}");

            _notifications[i] = Encoding.UTF8.GetBytes(notification);
            _responses[i] = Encoding.UTF8.GetBytes(response);
        }
    }

    [Benchmark(Baseline = true)]
    public async Task<int> ProcessInboundNotificationsAsync()
    {
        int handled = 0;
        using JsonRpcConnection connection = new(
            NoOpLineWriter.Instance,
            notificationHandler: (_, _, _) =>
            {
                handled++;
                return ValueTask.CompletedTask;
            });

        for (int i = 0; i < _notifications.Length; i++)
        {
            await connection.ProcessInboundLineAsync(_notifications[i]).ConfigureAwait(false);
        }

        return handled;
    }

    [Benchmark]
    public async Task<int> SendNotificationsAsync()
    {
        using JsonRpcConnection connection = new(NoOpLineWriter.Instance);

        for (int i = 0; i < MessageCount; i++)
        {
            await connection.SendNotificationAsync("session/update", WriteSampleParams).ConfigureAwait(false);
        }

        return MessageCount;
    }

    [Benchmark]
    public async Task<int> RoundTripRequestsAsync()
    {
        using JsonRpcConnection connection = new(NoOpLineWriter.Instance);
        int completed = 0;

        for (int i = 0; i < _responses.Length; i++)
        {
            Task<JsonElement> pending = connection.SendRequestAsync("tool/call", WriteSampleParams);
            await connection.ProcessInboundLineAsync(_responses[i]).ConfigureAwait(false);
            JsonElement result = await pending.ConfigureAwait(false);
            if (result.ValueKind == JsonValueKind.Object)
            {
                completed++;
            }
        }

        return completed;
    }

    private static void WriteSampleParams(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("kind"u8, "ping"u8);
        writer.WriteNumber("seq"u8, 1);
        writer.WriteEndObject();
    }

    private sealed class NoOpLineWriter : ILineWriter
    {
        public static readonly NoOpLineWriter Instance = new();

        public ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct = default)
            => ValueTask.CompletedTask;
    }
}

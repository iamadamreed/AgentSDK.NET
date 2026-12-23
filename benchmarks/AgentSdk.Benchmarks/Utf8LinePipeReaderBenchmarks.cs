using System.Globalization;
using System.Text;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Hosting.Processes.Framing;
using BenchmarkDotNet.Attributes;

namespace AgentSdk.Benchmarks;

[MemoryDiagnoser]
public class Utf8LinePipeReaderBenchmarks
{
    private byte[] _payload = [];
    private TimeProvider _timeProvider = TimeProvider.System;

    [Params(100, 1000)]
    public int LineCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _timeProvider = TimeProvider.System;
        Random rng = new(42);
        StringBuilder builder = new(LineCount * 128);

        for (int i = 0; i < LineCount; i++)
        {
            int textLength = rng.Next(24, 160);
            string body = new('a', textLength);
            builder.Append(CultureInfo.InvariantCulture, $"{{\"seq\":{i},\"type\":\"delta\",\"text\":\"{body}\"}}");
            builder.Append((i & 1) == 0 ? "\n" : "\r\n");
        }

        _payload = Encoding.UTF8.GetBytes(builder.ToString());
    }

    [Benchmark]
    public async Task<int> ReadAllLinesAsync()
    {
        using MemoryStream stream = new(_payload, writable: false);
        Utf8LinePipeReader reader = new(stream, _timeProvider);
        int count = 0;
        int totalBytes = 0;

        await foreach (TimestampedLine line in reader.ReadLinesAsync().ConfigureAwait(false))
        {
            count++;
            totalBytes += line.Payload.Length;
        }

        return count + totalBytes;
    }
}

using AgentSdk.Abstractions.Security;
using BenchmarkDotNet.Attributes;

namespace AgentSdk.Benchmarks;

[MemoryDiagnoser]
public class SecretRedactorBenchmarks
{
    private string _cleanLine = string.Empty;
    private string _dirtyLine = string.Empty;
    private string _multiSecretBlock = string.Empty;

    [GlobalSetup]
    public void Setup()
    {
        _cleanLine = "INFO session=sess-123 turn=turn-42 status=completed durationMs=842 tokens=12450";
        _dirtyLine = "Authorization: Bearer sk-ant-api03-abcdefghijklmnopqrstuvwxyz0123456789 https://alice:hunter2@db.example/app";
        _multiSecretBlock = string.Join(
            '\n',
            "env ANTHROPIC_API_KEY=sk-ant-api03-1234567890abcdefghijklmnopqrstuvwxyz",
            "header Authorization: Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.abc.def",
            "dsn postgres://svc_user:s3cr3tPassw0rd!@db.internal:5432/prod",
            "clean trailing line without any sensitive values at all");
    }

    [Benchmark(Baseline = true)]
    public string RedactCleanLine() => SecretRedactor.Redact(_cleanLine);

    [Benchmark]
    public string RedactDirtyLine() => SecretRedactor.Redact(_dirtyLine);

    [Benchmark]
    public string RedactMultiSecretBlock() => SecretRedactor.Redact(_multiSecretBlock);
}

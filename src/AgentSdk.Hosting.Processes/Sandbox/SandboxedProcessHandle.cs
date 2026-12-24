using AgentSdk.Abstractions.Hosting;

namespace AgentSdk.Hosting.Processes.Sandbox;

/// <summary>
/// Wraps an inner <see cref="IProcessHandle"/> to dispose any per-launch allowlist proxy
/// and remove any temporary seccomp BPF bytecode file when the process handle is disposed.
/// </summary>
internal sealed class SandboxedProcessHandle : IProcessHandle
{
    private readonly IProcessHandle _inner;
    private readonly HttpConnectAllowlistProxy? _proxy;
    private readonly string? _tempBpfPath;
    private int _disposed;

    internal SandboxedProcessHandle(
        IProcessHandle inner,
        HttpConnectAllowlistProxy? proxy,
        string? tempBpfPath)
    {
        _inner = inner;
        _proxy = proxy;
        _tempBpfPath = tempBpfPath;
    }

    public int ProcessId => _inner.ProcessId;

    public DateTimeOffset? LastIoActivityUtc => _inner.LastIoActivityUtc;

    public ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct = default) =>
        _inner.WriteLineAsync(line, ct);

    public IAsyncEnumerable<TimestampedLine> ReadLinesAsync(ulong afterLine = 0, CancellationToken ct = default) =>
        _inner.ReadLinesAsync(afterLine, ct);

    public IAsyncEnumerable<string> ReadStderrAsync(CancellationToken ct = default) =>
        _inner.ReadStderrAsync(ct);

    public Task SignalAsync(ProcessSignal signal, CancellationToken ct = default) =>
        _inner.SignalAsync(signal, ct);

    public Task<ProcessExitInfo> WaitForExitAsync(CancellationToken ct = default) =>
        _inner.WaitForExitAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (_proxy is not null)
            {
                await _proxy.DisposeAsync().ConfigureAwait(false);
            }

            if (_tempBpfPath is not null)
            {
                TryDeleteFile(_tempBpfPath);
            }
        }
    }

    internal static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

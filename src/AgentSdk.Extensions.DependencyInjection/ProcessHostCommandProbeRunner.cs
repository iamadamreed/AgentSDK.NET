using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Tools;

namespace AgentSdk.Extensions.DependencyInjection;

/// <summary>
/// Default <see cref="ICommandProbeRunner"/> backed by <see cref="IProcessHost"/>.
/// Runs probe commands with a minimal environment and drains stdout and stderr concurrently
/// to prevent pipe-buffer deadlocks.
/// </summary>
internal sealed class ProcessHostCommandProbeRunner : ICommandProbeRunner
{
    private readonly IProcessHost _processHost;

    public ProcessHostCommandProbeRunner(IProcessHost processHost)
    {
        ArgumentNullException.ThrowIfNull(processHost);
        _processHost = processHost;
    }

    public async Task<(int ExitCode, string Stdout)> RunAsync(
        string executable,
        IReadOnlyList<string> args,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executable);
        ArgumentNullException.ThrowIfNull(args);

        Dictionary<string, string> environment = BuildMinimalEnvironment();
        AgentLaunchPlan plan = new()
        {
            ExecutablePath = executable,
            Arguments = [.. args],
            WorkingDirectory = Environment.CurrentDirectory,
            Environment = environment,
        };

        SessionId sessionId = new($"probe-{Guid.NewGuid():N}");
        ProcessLaunchRequest request = new(sessionId, AgentEpoch: 1, plan);

        IProcessHandle handle = await _processHost.LaunchAsync(request, ct).ConfigureAwait(false);
        await using ConfiguredAsyncDisposable _ = handle.ConfigureAwait(false);

        StringBuilder stdoutBuilder = new();
        using CancellationTokenSource drainCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task stdoutTask = DrainStdoutAsync(handle, stdoutBuilder, drainCts.Token);
        Task stderrTask = DrainStderrAsync(handle, drainCts.Token);

        bool exited = false;
        ProcessExitInfo exitInfo;
        try
        {
            exitInfo = await handle.WaitForExitAsync(ct).ConfigureAwait(false);
            exited = true;
        }
        finally
        {
            if (!exited)
            {
                await drainCts.CancelAsync().ConfigureAwait(false);
            }

            try
            {
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!exited)
            {
            }
        }

        return (exitInfo.ExitCode ?? -1, stdoutBuilder.ToString());
    }

    private static Dictionary<string, string> BuildMinimalEnvironment()
    {
        Dictionary<string, string> env = new(StringComparer.Ordinal);
        CopyEnvVarIfSet(env, "PATH");
        CopyEnvVarIfSet(env, "DOTNET_ROOT");
        if (OperatingSystem.IsWindows())
        {
            CopyEnvVarIfSet(env, "SystemRoot");
            CopyEnvVarIfSet(env, "PATHEXT");
        }

        return env;
    }

    private static void CopyEnvVarIfSet(Dictionary<string, string> target, string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        if (!string.IsNullOrEmpty(value))
        {
            target[name] = value;
        }
    }

    private static async Task DrainStdoutAsync(
        IProcessHandle handle,
        StringBuilder builder,
        CancellationToken ct)
    {
        await foreach (TimestampedLine line in handle.ReadLinesAsync(0, ct).ConfigureAwait(false))
        {
            AppendUtf8Line(builder, line.Payload.Span);
        }
    }

    private static void AppendUtf8Line(StringBuilder builder, ReadOnlySpan<byte> utf8Bytes)
    {
        if (utf8Bytes.IsEmpty)
        {
            builder.AppendLine();
            return;
        }

        int maxChars = Encoding.UTF8.GetMaxCharCount(utf8Bytes.Length);
        if (maxChars <= 256)
        {
            Span<char> buffer = stackalloc char[256];
            int written = Encoding.UTF8.GetChars(utf8Bytes, buffer);
            builder.Append(buffer[..written]).AppendLine();
            return;
        }

        char[] rented = ArrayPool<char>.Shared.Rent(maxChars);
        try
        {
            int written = Encoding.UTF8.GetChars(utf8Bytes, rented);
            builder.Append(rented, 0, written).AppendLine();
        }
        finally
        {
            ArrayPool<char>.Shared.Return(rented);
        }
    }

    private static async Task DrainStderrAsync(IProcessHandle handle, CancellationToken ct)
    {
        await foreach (string _ in handle.ReadStderrAsync(ct).ConfigureAwait(false))
        {
            // Drain stderr so child processes cannot block on a full pipe buffer.
        }
    }
}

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
        Task stdoutTask = DrainStdoutAsync(handle, stdoutBuilder, ct);
        Task stderrTask = DrainStderrAsync(handle, ct);

        ProcessExitInfo exitInfo = await handle.WaitForExitAsync(ct).ConfigureAwait(false);
        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);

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
            builder.AppendLine(Encoding.UTF8.GetString(line.Payload.Span));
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

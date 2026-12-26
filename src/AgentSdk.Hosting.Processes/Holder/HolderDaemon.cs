using AgentSdk.Abstractions.Hosting;
using AgentSdk.Hosting.Processes.Execution;

namespace AgentSdk.Hosting.Processes.Holder;

/// <summary>
/// Entry-point helper enabling an executable host process to act as an out-of-process holder daemon
/// when invoked with <c>--agentsdk-holder &lt;stateDir&gt;</c>.
/// </summary>
public static class HolderDaemon
{
    /// <summary>Command-line switch identifying holder daemon mode.</summary>
    public const string HolderFlag = "--agentsdk-holder";

    /// <summary>
    /// Checks <paramref name="args"/> for <c>--agentsdk-holder &lt;stateDir&gt;</c>. If present, promotes the
    /// process into a child subreaper / process group leader, loads <c>holder-spec.json</c>, runs a
    /// <see cref="HolderServer"/> until child exit, and returns <see langword="true"/>.
    /// </summary>
    /// <param name="args">Command-line arguments passed to the process entry point.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> if holder mode was executed; otherwise <see langword="false"/>.</returns>
    public static async Task<bool> TryRunFromArgsAsync(string[] args, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(args);

        string? stateDir = FindStateDirectory(args);
        if (stateDir is null)
        {
            return false;
        }

        _ = ProcessIdentityInspector.TryEnableChildSubreaper();
        _ = ProcessIdentityInspector.TryBecomeProcessGroupLeader();

        string specPath = Path.Combine(stateDir, HolderServer.LaunchSpecFileName);
        HolderLaunchSpec spec = await SecureFileOperations
            .TryReadJsonAsync(specPath, HolderJsonContext.Default.HolderLaunchSpec, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Failed to load holder launch specification from '{specPath}'.");

        ProcessLaunchRequest request = ToLaunchRequest(spec);
        ProcessSupervisionOptions options = new()
        {
            ParentLeaseTtl = spec.ParentLeaseTtl,
            MaxJournalBytes = spec.MaxJournalBytes,
            RequirePeerCredentialCheck = spec.RequirePeerCredentialCheck,
        };

        HolderServer server = new(stateDir, request, options);
        await using (server.ConfigureAwait(false))
        {
            await server.StartAsync(ct).ConfigureAwait(false);
            await server.WaitForCompletionAsync(ct).ConfigureAwait(false);
        }

        return true;
    }

    internal static HolderLaunchSpec ToLaunchSpec(ProcessLaunchRequest request, ProcessSupervisionOptions options)
    {
        AgentLaunchPlan plan = request.Plan;
        Dictionary<string, string> preLaunchBase64 = new(plan.PreLaunchFiles.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, ReadOnlyMemory<byte>> entry in plan.PreLaunchFiles)
        {
            preLaunchBase64[entry.Key] = Convert.ToBase64String(entry.Value.Span);
        }

        List<HolderCredentialSpec> credentials = new(plan.Credentials.Count);
        for (int i = 0; i < plan.Credentials.Count; i++)
        {
            CredentialBinding binding = plan.Credentials[i];
            credentials.Add(new HolderCredentialSpec
            {
                Name = binding.Name,
                TargetEnvVar = binding.TargetEnvVar,
                Mode = binding.Mode,
                SecretBase64 = Convert.ToBase64String(binding.SecretBytes.Span),
                FallbackValueEnvVar = binding.FallbackValueEnvVar,
            });
        }

        return new HolderLaunchSpec
        {
            SessionId = request.SessionId,
            AgentEpoch = request.AgentEpoch,
            ExecutablePath = plan.ExecutablePath,
            Arguments = plan.Arguments,
            WorkingDirectory = plan.WorkingDirectory,
            Environment = plan.Environment,
            PreLaunchFilesBase64 = preLaunchBase64,
            Credentials = credentials,
            Containment = plan.Containment,
            ParentLeaseTtl = options.ParentLeaseTtl,
            GracefulShutdownTimeout = plan.Containment?.GracefulShutdownTimeout ?? TimeSpan.FromSeconds(5),
            MaxJournalBytes = options.MaxJournalBytes,
            RequirePeerCredentialCheck = options.RequirePeerCredentialCheck,
        };
    }

    private static ProcessLaunchRequest ToLaunchRequest(HolderLaunchSpec spec)
    {
        Dictionary<string, ReadOnlyMemory<byte>> preLaunchFiles = new(spec.PreLaunchFilesBase64.Count, StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> entry in spec.PreLaunchFilesBase64)
        {
            preLaunchFiles[entry.Key] = Convert.FromBase64String(entry.Value);
        }

        List<CredentialBinding> credentials = new(spec.Credentials.Count);
        for (int i = 0; i < spec.Credentials.Count; i++)
        {
            HolderCredentialSpec cred = spec.Credentials[i];
            credentials.Add(new CredentialBinding(
                cred.Name,
                cred.TargetEnvVar,
                cred.Mode,
                Convert.FromBase64String(cred.SecretBase64))
            {
                FallbackValueEnvVar = cred.FallbackValueEnvVar,
            });
        }

        AgentLaunchPlan plan = new()
        {
            ExecutablePath = spec.ExecutablePath,
            Arguments = spec.Arguments,
            WorkingDirectory = spec.WorkingDirectory,
            Environment = spec.Environment,
            PreLaunchFiles = preLaunchFiles,
            Credentials = credentials,
            Containment = spec.Containment,
        };

        return new ProcessLaunchRequest(spec.SessionId, spec.AgentEpoch, plan);
    }

    private static string? FindStateDirectory(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], HolderFlag, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                return args[i + 1];
            }
        }

        return null;
    }
}

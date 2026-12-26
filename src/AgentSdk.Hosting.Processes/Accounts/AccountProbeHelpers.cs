using System.Globalization;
using System.Text;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Hosting.Processes.Execution;

namespace AgentSdk.Hosting.Processes.Accounts;

internal static class AccountProbeHelpers
{
    internal const int MaxStdoutBytes = 64 * 1024;
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private static readonly SessionId s_probeSessionId = new("account-probe");

    internal static string CreateIsolatedTempDirectory(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    internal static void DeleteDirectoryQuietly(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath))
            {
                Directory.Delete(directoryPath, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of ephemeral probe directory.
        }
    }

    internal static Dictionary<string, string> BuildBaseEnvironment(string executablePath, string tempRoot)
    {
        string homeDir = Path.Combine(tempRoot, "home");
        string tmpDir = Path.Combine(tempRoot, "tmp");
        Directory.CreateDirectory(homeDir);
        Directory.CreateDirectory(tmpDir);

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HOME"] = homeDir,
            ["TMPDIR"] = tmpDir,
            ["XDG_CONFIG_HOME"] = Path.Combine(tempRoot, "xdg", "config"),
            ["XDG_DATA_HOME"] = Path.Combine(tempRoot, "xdg", "data"),
            ["XDG_STATE_HOME"] = Path.Combine(tempRoot, "xdg", "state"),
            ["XDG_CACHE_HOME"] = Path.Combine(tempRoot, "xdg", "cache"),
            ["LANG"] = "en_US.UTF-8",
            ["PATH"] = BuildSafePath(executablePath),
        };
    }

    internal static void ApplyExtraEnvironment(
        Dictionary<string, string> environment,
        AccountAuthMaterial material)
    {
        if (material.ExtraEnvironment is not { Count: > 0 } extra)
        {
            return;
        }

        foreach (KeyValuePair<string, string> kvp in extra)
        {
            environment[kvp.Key] = kvp.Value;
        }
    }

    internal static async Task<(ProcessExitInfo? ExitInfo, string Stdout, bool TimedOut, bool Truncated, string? Error)> RunProbeCommandAsync(
        IProcessHost processHost,
        ulong epoch,
        AgentLaunchPlan plan,
        TimeProvider timeProvider,
        TimeSpan timeout,
        CancellationToken ct)
    {
        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        ProcessLaunchRequest request = new(s_probeSessionId, epoch, plan);
        IProcessHandle handle;
        try
        {
            handle = await processHost.LaunchAsync(request, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, string.Empty, TimedOut: true, Truncated: false, "Probe timed out before process started.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, string.Empty, TimedOut: false, Truncated: false, ex.Message);
        }

        await using (handle.ConfigureAwait(false))
        {
            return await CollectProbeOutputAsync(handle, timeoutCts.Token, ct).ConfigureAwait(false);
        }
    }

    private static async Task<(ProcessExitInfo? ExitInfo, string Stdout, bool TimedOut, bool Truncated, string? Error)> CollectProbeOutputAsync(
        IProcessHandle handle,
        CancellationToken linkedCt,
        CancellationToken callerCt)
    {
        StringBuilder stdout = new();

        Task stderrTask = DrainStderrAsync(handle, linkedCt);
        Task<bool> stdoutTask = DrainStdoutAsync(handle, stdout, linkedCt);

        try
        {
            ProcessExitInfo exitInfo = await handle.WaitForExitAsync(linkedCt).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            bool truncated = stdoutTask.IsCompletedSuccessfully && stdoutTask.Result;
            return (exitInfo, stdout.ToString(), TimedOut: false, truncated, Error: null);
        }
        catch (OperationCanceledException) when (!callerCt.IsCancellationRequested)
        {
            await TryKillQuietlyAsync(handle).ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            bool truncated = stdoutTask.IsCompletedSuccessfully && stdoutTask.Result;
            return (null, stdout.ToString(), TimedOut: true, truncated, "Probe timed out.");
        }
        catch (OperationCanceledException)
        {
            await TryKillQuietlyAsync(handle).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<bool> DrainStdoutAsync(IProcessHandle handle, StringBuilder stdout, CancellationToken ct)
    {
        int totalBytes = 0;
        await foreach (TimestampedLine line in handle.ReadLinesAsync(afterLine: 0, ct).ConfigureAwait(false))
        {
            int addedBytes = line.Payload.Length + 1;
            if (totalBytes + addedBytes > MaxStdoutBytes)
            {
                return true;
            }

            totalBytes += addedBytes;
            stdout.AppendLine(Encoding.UTF8.GetString(line.Payload.Span));
        }

        return false;
    }

    private static async Task DrainStderrAsync(IProcessHandle handle, CancellationToken ct)
    {
        await foreach (string _ in handle.ReadStderrAsync(ct).ConfigureAwait(false))
        {
            // Drain stderr concurrently to avoid pipe deadlocks.
        }
    }

    private static async Task TryKillQuietlyAsync(IProcessHandle handle)
    {
        try
        {
            await handle.SignalAsync(ProcessSignal.Kill, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException)
        {
            // Best-effort termination on timeout or cancellation.
        }
    }

    internal static string? GetOptionalString(System.Text.Json.JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out System.Text.Json.JsonElement prop)
            && prop.ValueKind == System.Text.Json.JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    internal static bool? GetOptionalBoolean(System.Text.Json.JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out System.Text.Json.JsonElement prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            System.Text.Json.JsonValueKind.True => true,
            System.Text.Json.JsonValueKind.False => false,
            _ => null,
        };
    }

    internal static double? GetOptionalDouble(System.Text.Json.JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out System.Text.Json.JsonElement prop))
        {
            return null;
        }

        if (prop.ValueKind == System.Text.Json.JsonValueKind.Number && prop.TryGetDouble(out double number))
        {
            return number;
        }

        return null;
    }

    internal static DateTimeOffset? GetOptionalTimestampUtc(System.Text.Json.JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out System.Text.Json.JsonElement prop))
        {
            return null;
        }

        if (prop.ValueKind == System.Text.Json.JsonValueKind.String
            && prop.GetString() is { } text
            && DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset parsed))
        {
            return parsed;
        }

        if (prop.ValueKind == System.Text.Json.JsonValueKind.Number && prop.TryGetInt64(out long unixValue))
        {
            try
            {
                return unixValue > 9999999999L
                    ? DateTimeOffset.FromUnixTimeMilliseconds(unixValue)
                    : DateTimeOffset.FromUnixTimeSeconds(unixValue);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        return null;
    }

    internal static QuotaObservedEvent CreateQuotaEvent(
        AgentProviderId provider,
        AccountId accountId,
        ulong epoch,
        DateTimeOffset observedAtUtc,
        int index,
        string? limitingWindow,
        double remainingFraction,
        DateTimeOffset? resetsAtUtc)
    {
        double clampedRemaining = Math.Clamp(remainingFraction, 0.0, 1.0);
        double utilization = Math.Clamp(1.0 - clampedRemaining, 0.0, 1.0);
        string status = clampedRemaining <= 0.0
            ? "rejected"
            : clampedRemaining <= 0.2
                ? "warning"
                : "allowed";

        return new QuotaObservedEvent
        {
            SessionId = s_probeSessionId,
            Sequence = 0,
            JournalEpoch = "probe",
            AgentEpoch = epoch,
            SourceLine = 0,
            SourceTimestampUtc = observedAtUtc,
            PublishedAtUtc = observedAtUtc,
            EventId = $"probe-{provider.Value}-{accountId.Value}-{epoch.ToString(CultureInfo.InvariantCulture)}-{index.ToString(CultureInfo.InvariantCulture)}",
            Provider = provider,
            AccountId = accountId,
            Status = status,
            LimitingWindow = limitingWindow,
            Utilization = utilization,
            ResetsAtUtc = resetsAtUtc,
        };
    }

    private static string BuildSafePath(string executablePath) =>
        SafeEnvironmentBuilder.BuildSafePath(executablePath);
}

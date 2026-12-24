using System.Text;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Hosting.Processes.Execution;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using TUnit.Core.Enums;

namespace AgentSdk.Harness.Tests;

public sealed class LocalProcessHostTests
{
    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task Launches_With_Clean_Environment_PreLaunchFiles_And_0600_Secret_Cleanup()
    {
        string sentinelName = $"AGENTSDK_SENTINEL_{Guid.NewGuid():N}";
        string secretValue = $"top-secret-{Guid.NewGuid():N}";
        string tempRoot = CreateTempDirectory();

        try
        {
            Environment.SetEnvironmentVariable(sentinelName, "should-not-leak");

            string workDir = Path.Combine(tempRoot, "work");
            string tmpDir = Path.Combine(tempRoot, "tmp");
            string preLaunchPath = Path.Combine(tempRoot, "config", "nested", "settings.json");
            byte[] preLaunchBytes = Encoding.UTF8.GetBytes("""{"isolated":true}""");
            Directory.CreateDirectory(workDir);
            Directory.CreateDirectory(tmpDir);

            AgentLaunchPlan plan = BuildIsolationTestPlan(sentinelName, secretValue, workDir, tmpDir, preLaunchPath, preLaunchBytes);
            LocalProcessHost host = new(new FakeTimeProvider(new DateTimeOffset(2026, 12, 22, 15, 0, 0, TimeSpan.Zero)));
            Dictionary<string, string> output = await RunAndParseKeyValuesAsync(host, plan, preLaunchPath, preLaunchBytes).ConfigureAwait(false);

            await Assert.That(output.GetValueOrDefault("SENTINEL")).IsEqualTo(string.Empty);
            await Assert.That(output.GetValueOrDefault("CUSTOM")).IsEqualTo("enabled");
            await Assert.That(output.GetValueOrDefault("PRELAUNCH")).IsEqualTo("""{"isolated":true}""");
            await Assert.That(output.GetValueOrDefault("SECRET_VALUE")).IsEqualTo(secretValue);
            await Assert.That(output.GetValueOrDefault("SECRET_MODE")).IsEqualTo("600");
            await Assert.That(output.GetValueOrDefault("SECRET_DIR_MODE")).IsEqualTo("700");

            string? capturedSecretPath = output.GetValueOrDefault("SECRET_PATH");
            await Assert.That(string.IsNullOrWhiteSpace(capturedSecretPath)).IsFalse();
            await Assert.That(File.Exists(capturedSecretPath)).IsFalse();
            await Assert.That(Directory.Exists(Path.GetDirectoryName(capturedSecretPath))).IsFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable(sentinelName, null);
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    private static AgentLaunchPlan BuildIsolationTestPlan(
        string sentinelName,
        string secretValue,
        string workDir,
        string tmpDir,
        string preLaunchPath,
        byte[] preLaunchBytes)
    {
        const string script =
            """
            printf 'SENTINEL=%s\n' "${__SENTINEL__:-}"
            printf 'CUSTOM=%s\n' "${CUSTOM_FLAG:-}"
            printf 'PRELAUNCH=%s\n' "$(cat "$PRELAUNCH_PATH")"
            printf 'SECRET_PATH=%s\n' "$TEST_SECRET_FILE"
            printf 'SECRET_VALUE=%s\n' "$(cat "$TEST_SECRET_FILE")"
            if [ "$(uname -s)" = "Darwin" ]; then
              printf 'SECRET_MODE=%s\n' "$(stat -f '%Lp' "$TEST_SECRET_FILE")"
              printf 'SECRET_DIR_MODE=%s\n' "$(stat -f '%Lp' "$(dirname "$TEST_SECRET_FILE")")"
            else
              printf 'SECRET_MODE=%s\n' "$(stat -c '%a' "$TEST_SECRET_FILE")"
              printf 'SECRET_DIR_MODE=%s\n' "$(stat -c '%a' "$(dirname "$TEST_SECRET_FILE")")"
            fi
            """;

        return new AgentLaunchPlan
        {
            ExecutablePath = "/bin/sh",
            Arguments = ["-c", script.Replace("__SENTINEL__", sentinelName, StringComparison.Ordinal)],
            WorkingDirectory = workDir,
            Environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PATH"] = "/usr/local/bin:/usr/bin:/bin",
                ["TMPDIR"] = tmpDir,
                ["CUSTOM_FLAG"] = "enabled",
                ["PRELAUNCH_PATH"] = preLaunchPath,
            },
            PreLaunchFiles = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
            {
                [preLaunchPath] = preLaunchBytes,
            },
            Credentials =
            [
                new CredentialBinding(
                    Name: "api-key",
                    TargetEnvVar: "TEST_SECRET_FILE",
                    Mode: CredentialDeliveryMode.RestrictedFile,
                    SecretBytes: Encoding.UTF8.GetBytes(secretValue)),
            ],
        };
    }

    private static async Task<Dictionary<string, string>> RunAndParseKeyValuesAsync(
        LocalProcessHost host,
        AgentLaunchPlan plan,
        string preLaunchPath,
        byte[] preLaunchBytes)
    {
        Dictionary<string, string> output = new(StringComparer.Ordinal);
        IProcessHandle handle = await host
            .LaunchAsync(new ProcessLaunchRequest(new SessionId("local-proc-test"), AgentEpoch: 1, plan))
            .ConfigureAwait(false);

        await using (handle.ConfigureAwait(false))
        {
            await Assert.That(handle.ProcessId).IsGreaterThan(0);
            await Assert.That(File.Exists(preLaunchPath)).IsTrue();
            byte[] actualPreLaunch = await File.ReadAllBytesAsync(preLaunchPath).ConfigureAwait(false);
            await Assert.That(actualPreLaunch.SequenceEqual(preLaunchBytes)).IsTrue();

            await foreach (TimestampedLine line in handle.ReadLinesAsync().ConfigureAwait(false))
            {
                string text = Encoding.UTF8.GetString(line.Payload.Span);
                int eq = text.IndexOf('=', StringComparison.Ordinal);
                if (eq > 0)
                {
                    output[text[..eq]] = text[(eq + 1)..];
                }
            }

            ProcessExitInfo exitInfo = await handle.WaitForExitAsync().ConfigureAwait(false);
            await Assert.That(exitInfo.ExitCode).IsEqualTo(0);
            await Assert.That(exitInfo.Reason).IsEqualTo(ProcessExitReason.Normal);
        }

        return output;
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task Drains_Large_Concurrent_Stdout_And_Stderr_Without_Deadlock()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            // Emit 4000 lines (~280 KiB) on both stdout and stderr concurrently to exceed OS pipe buffers.
            const string script =
                """
                i=0
                while [ "$i" -lt 4000 ]; do
                  printf 'stdout-line-%04d-xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx\n' "$i"
                  printf 'stderr-line-%04d-yyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyyy\n' "$i" >&2
                  i=$((i + 1))
                done
                """;

            AgentLaunchPlan plan = new()
            {
                ExecutablePath = "/bin/sh",
                Arguments = ["-c", script],
                WorkingDirectory = tempRoot,
                Environment = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["PATH"] = "/usr/local/bin:/usr/bin:/bin",
                    ["TMPDIR"] = tempRoot,
                },
                Containment = new ProcessContainmentPolicy
                {
                    StdoutChannelCapacity = 256,
                    StderrChannelCapacity = 4096,
                },
            };

            LocalProcessHost host = new();
            IProcessHandle handle = await host
                .LaunchAsync(new ProcessLaunchRequest(new SessionId("pipe-drain-test"), AgentEpoch: 1, plan))
                .ConfigureAwait(false);

            await using (handle.ConfigureAwait(false))
            {
                (int stdoutCount, int stderrCount) = await DrainBothStreamsAsync(handle).ConfigureAwait(false);
                ProcessExitInfo exitInfo = await handle.WaitForExitAsync().ConfigureAwait(false);

                await Assert.That(exitInfo.ExitCode).IsEqualTo(0);
                await Assert.That(stdoutCount).IsEqualTo(4000);
                await Assert.That(stderrCount).IsEqualTo(4000);
                await Assert.That(exitInfo.StderrTail).Contains("stderr-line-3999", StringComparison.Ordinal);
            }
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    private static async Task<(int StdoutCount, int StderrCount)> DrainBothStreamsAsync(IProcessHandle handle)
    {
        int stdoutCount = 0;
        int stderrCount = 0;

        Task stdoutTask = Task.Run(async () =>
        {
            await foreach (TimestampedLine _ in handle.ReadLinesAsync().ConfigureAwait(false))
            {
                stdoutCount++;
            }
        });

        Task stderrTask = Task.Run(async () =>
        {
            await foreach (string _ in handle.ReadStderrAsync().ConfigureAwait(false))
            {
                stderrCount++;
            }
        });

        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        return (stdoutCount, stderrCount);
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task Captures_NonZero_Exit_Code_And_StderrTail()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            AgentLaunchPlan plan = new()
            {
                ExecutablePath = "/bin/sh",
                Arguments = ["-c", "echo 'failure-detail' >&2; exit 42"],
                WorkingDirectory = tempRoot,
                Environment = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["PATH"] = "/usr/local/bin:/usr/bin:/bin",
                    ["TMPDIR"] = tempRoot,
                },
                Containment = new ProcessContainmentPolicy
                {
                    StdoutChannelCapacity = 256,
                    StderrChannelCapacity = 4096,
                },
            };

            LocalProcessHost host = new();
            IProcessHandle handle = await host
                .LaunchAsync(new ProcessLaunchRequest(new SessionId("nonzero-exit-test"), AgentEpoch: 1, plan))
                .ConfigureAwait(false);

            await using (handle.ConfigureAwait(false))
            {
                ProcessExitInfo exitInfo = await handle.WaitForExitAsync().ConfigureAwait(false);
                await Assert.That(exitInfo.ExitCode).IsEqualTo(42);
                await Assert.That(exitInfo.Reason).IsEqualTo(ProcessExitReason.NonZeroExit);
                await Assert.That(exitInfo.StderrTail).Contains("failure-detail", StringComparison.Ordinal);
            }
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    public async Task TryReattachAsync_Returns_Null_For_LocalProcessHost()
    {
        LocalProcessHost host = new();
        IProcessHandle? handle = await host.TryReattachAsync(new SessionId("missing-session"), agentEpoch: 1).ConfigureAwait(false);
        await Assert.That(handle).IsNull();
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-proc-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

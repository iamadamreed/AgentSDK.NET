using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Hosting.Processes.Git;
using AgentSdk.Hosting.Processes.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public sealed class SafeGitWorkspaceClonerTests
{
    [Test]
    public async Task CloneIsolatedWorkspaceAsync_Passes_NoLocal_And_Disables_Hooks_And_FsMonitor()
    {
        FakeProcessHost fakeHost = new();
        fakeHost.EnqueueScript(new FakeProcessSessionScript
        {
            ExitCode = 0,
            ExitReason = ProcessExitReason.Normal,
        });

        string sourceRepo = Path.Combine(Path.GetTempPath(), "source-repo");
        string destDir = Path.Combine(Path.GetTempPath(), "dest-workspace");
        string mirrorDir = Path.Combine(Path.GetTempPath(), "mirror-repo");

        SafeGitWorkspaceCloner cloner = new(fakeHost, "git");
        ProcessExitInfo exit = await cloner
            .CloneIsolatedWorkspaceAsync(sourceRepo, destDir, mirrorDir, branch: "main")
            .ConfigureAwait(false);

        await Assert.That(exit.ExitCode).IsEqualTo(0);
        await Assert.That(fakeHost.LaunchRequests.Count).IsEqualTo(1);

        AgentLaunchPlan plan = fakeHost.LaunchRequests[0].Plan;
        await Assert.That(plan.ExecutablePath).IsEqualTo("git");

        string[] expected = ExpectedCloneArguments(mirrorDir, "main", sourceRepo, destDir);

        await Assert.That(plan.Arguments.SequenceEqual(expected, StringComparer.Ordinal)).IsTrue();
        await Assert.That(plan.Environment["GIT_TERMINAL_PROMPT"]).IsEqualTo("0");
        await Assert.That(plan.Environment["GIT_CONFIG_NOSYSTEM"]).IsEqualTo("1");
        await Assert.That(plan.Environment["GIT_CONFIG_GLOBAL"]).IsEqualTo("/dev/null");
        await Assert.That(plan.Environment["GIT_NO_REPLACE_OBJECTS"]).IsEqualTo("1");
        await Assert.That(plan.Environment["GIT_ALLOW_PROTOCOL"]).IsEqualTo("https:ssh");
    }

    private static string[] ExpectedCloneArguments(string mirrorDir, string branch, string sourceRepo, string destDir) =>
    [
        "-c", "core.hooksPath=/dev/null",
        "-c", "core.fsmonitor=false",
        "-c", "core.symlinks=false",
        "-c", "safe.bareRepository=explicit",
        "-c", "protocol.file.allow=never",
        "-c", "protocol.ext.allow=never",
        "-c", "diff.external=",
        "-c", "core.pager=cat",
        "-c", "credential.helper=",
        "-c", "gc.auto=0",
        "clone",
        "--no-local",
        "--reference-if-able", mirrorDir,
        "--branch", branch,
        "--", sourceRepo, destDir,
    ];

    [Test]
    public async Task CloneIsolatedWorkspaceAsync_Throws_AgentProcessException_On_NonZero_Exit()
    {
        FakeProcessHost fakeHost = new();
        fakeHost.EnqueueScript(new FakeProcessSessionScript
        {
            ExitCode = 128,
            ExitReason = ProcessExitReason.NonZeroExit,
            InitialStderrLines = ["fatal: repository not found"],
        });

        string sourceRepo = Path.Combine(Path.GetTempPath(), "missing-repo");
        string destDir = Path.Combine(Path.GetTempPath(), "dest-fail");

        SafeGitWorkspaceCloner cloner = new(fakeHost, "git");
        AgentProcessException? thrown = await Assert.That(async () =>
            await cloner.CloneIsolatedWorkspaceAsync(sourceRepo, destDir).ConfigureAwait(false))
            .Throws<AgentProcessException>();

        await Assert.That(thrown).IsNotNull();
        await Assert.That(thrown!.ExitCode).IsEqualTo(128);
        await Assert.That(thrown.Reason).IsEqualTo(ProcessExitReason.NonZeroExit);
        await Assert.That(thrown.Stderr).Contains("repository not found", StringComparison.Ordinal);
    }

    [Test]
    public async Task RunSafeGitCommandAsync_Prepends_Safety_Flags_And_Sets_NonInteractive_Env()
    {
        FakeProcessHost fakeHost = new();
        fakeHost.EnqueueScript(new FakeProcessSessionScript
        {
            ExitCode = 0,
            ExitReason = ProcessExitReason.Normal,
        });

        string workDir = Path.GetTempPath();
        SafeGitWorkspaceCloner cloner = new(fakeHost, "git");
        ProcessExitInfo exit = await cloner
            .RunSafeGitCommandAsync(workDir, ["status", "--short"])
            .ConfigureAwait(false);

        await Assert.That(exit.ExitCode).IsEqualTo(0);
        await Assert.That(fakeHost.LaunchRequests.Count).IsEqualTo(1);

        AgentLaunchPlan plan = fakeHost.LaunchRequests[0].Plan;
        string[] expected =
        [
            "-c",
            "core.hooksPath=/dev/null",
            "-c",
            "core.fsmonitor=false",
            "-c",
            "core.symlinks=false",
            "-c",
            "safe.bareRepository=explicit",
            "-c",
            "protocol.file.allow=never",
            "-c",
            "protocol.ext.allow=never",
            "-c",
            "diff.external=",
            "-c",
            "core.pager=cat",
            "-c",
            "credential.helper=",
            "-c",
            "gc.auto=0",
            "status",
            "--short",
        ];

        await Assert.That(plan.Arguments.SequenceEqual(expected, StringComparer.Ordinal)).IsTrue();
        await Assert.That(plan.Environment["GIT_TERMINAL_PROMPT"]).IsEqualTo("0");
        await Assert.That(plan.Environment["GIT_CONFIG_NOSYSTEM"]).IsEqualTo("1");
        await Assert.That(plan.Environment["GIT_CONFIG_GLOBAL"]).IsEqualTo("/dev/null");
        await Assert.That(plan.Environment.ContainsKey("HOME")).IsFalse();
    }
}

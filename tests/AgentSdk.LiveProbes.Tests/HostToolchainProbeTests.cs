using AgentSdk.Capabilities.Tools;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.LiveProbes.Tests;

[NotInParallel("LocalProcessHost")]
public sealed class HostToolchainProbeTests
{
    [Test]
    public async Task ProbeAsync_Discovers_Dotnet_And_Git_On_Local_Host()
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(15));
        LocalProcessCommandProbeRunner runner = new();
        WorkerToolchainProbe probe = new(runner);

        IReadOnlyList<InstalledToolchain> installed = await probe
            .ProbeAsync(["dotnet", "git"], cts.Token)
            .ConfigureAwait(false);

        ToolchainSpec[] required =
        [
            new("dotnet", ">=10.0.0"),
            new("git"),
        ];

        IReadOnlyList<ToolchainSpec> missing = WorkerToolchainProbe.FindMissing(installed, required);

        await Assert.That(missing.Count).IsEqualTo(0);
        await Assert.That(WorkerToolchainProbe.SatisfiesAll(installed, required)).IsTrue();

        InstalledToolchain? dotnet = installed.FirstOrDefault(static t => string.Equals(t.Name, "dotnet", StringComparison.Ordinal));
        InstalledToolchain? git = installed.FirstOrDefault(static t => string.Equals(t.Name, "git", StringComparison.Ordinal));

        await Assert.That(dotnet).IsNotNull();
        await Assert.That(dotnet!.ResolvedPath).IsNotNull().And.IsNotEmpty();
        await Assert.That(SemVerRangeMatcher.IsMatch(dotnet.Version, ">=10.0.0")).IsTrue();

        await Assert.That(git).IsNotNull();
        await Assert.That(git!.ResolvedPath).IsNotNull().And.IsNotEmpty();
        await Assert.That(git.Version).IsNotNull().And.IsNotEmpty();
    }
}

using System.Security.Cryptography;
using System.Text;
using AgentSdk.StageGates;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.BehaviorTree.Tests;

public sealed class M12LockfileAndRiskPolicyTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 25, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task RiskTriggerPolicy_DefaultGlobs_CoverSupplyChainAndSecurityPaths()
    {
        RiskTriggerPolicy policy = new();
        HumanApprovalStageGate gate = new("risk-check", HumanApprovalMode.AskOnRiskTrigger, policy);

        string[] riskyPaths =
        [
            ".github/workflows/ci.yml",
            "Dockerfile",
            "services/api/Dockerfile.prod",
            "src/App/App.csproj",
            "Directory.Build.props",
            "src/Directory.Build.props",
            "Directory.Packages.props",
            "src/packages.lock.json",
            "web/package-lock.json",
            "web/pnpm-lock.yaml",
            "rust/Cargo.lock",
            "go.sum",
            "py/poetry.lock",
            "py/uv.lock",
            ".gitattributes",
            "auth/handler.cs",
            "src/auth/token.cs",
            "security/policy.cs",
            "src/security/keys.cs",
            "migrations/001_init.sql",
            "db/migrations/002_idx.sql",
            "secrets/config.json",
            "certs/server.pem",
            "keys/signing.key",
            ".env.production",
        ];

        foreach (string path in riskyPaths)
        {
            GateVerdict verdict = await gate.EvaluateAsync(new StageGateContext
            {
                WorkingDirectory = "/workspace/repo",
                ChangedPaths = [path],
            }).ConfigureAwait(false);

            await Assert.That(verdict.Status).IsEqualTo(GateStatus.AwaitingHuman);
            await Assert.That(verdict.Findings.Any(static f =>
                string.Equals(f.Check, "risk.path", StringComparison.Ordinal))).IsTrue();
        }
    }

    [Test]
    public async Task LockfileAdmission_Classifies_Allow_And_AgeThresholds()
    {
        FakeTimeProvider clock = new(BaseTime);
        LockfileAdmissionStageGate gate = new("lockfile", clock);

        LockfileAdmissionVerdict allowed = gate.Classify(new LockfilePackageEntry
        {
            Name = "lodash",
            Version = "4.17.21",
            Ecosystem = "npm",
            Integrity = "sha512-validhash",
            PublishedAtUtc = BaseTime.AddDays(-120),
        });
        await Assert.That(allowed.Decision).IsEqualTo(LockfileAdmissionVerdict.Allow);
        await Assert.That(allowed.IsAllowed).IsTrue();

        LockfileAdmissionVerdict hold = gate.Classify(new LockfilePackageEntry
        {
            Name = "lodash",
            Version = "4.17.22",
            Ecosystem = "npm",
            Integrity = "sha512-validhash",
            PublishedAtUtc = BaseTime.AddDays(-3),
        });
        await Assert.That(hold.Decision).IsEqualTo(LockfileAdmissionVerdict.Hold);
        await Assert.That(hold.Reasons).Contains("package_age_hold");

        LockfileAdmissionVerdict reviewAge = gate.Classify(new LockfilePackageEntry
        {
            Name = "lodash",
            Version = "4.17.22",
            Ecosystem = "npm",
            Integrity = "sha512-validhash",
            PublishedAtUtc = BaseTime.AddDays(-30),
        });
        await Assert.That(reviewAge.Decision).IsEqualTo(LockfileAdmissionVerdict.Review);
        await Assert.That(reviewAge.Reasons).Contains("package_age_review");
    }

    [Test]
    public async Task LockfileAdmission_Classifies_Review_For_InstallScripts_And_Typosquat()
    {
        FakeTimeProvider clock = new(BaseTime);
        LockfileAdmissionStageGate gate = new("lockfile", clock);

        LockfileAdmissionVerdict reviewScript = gate.Classify(new LockfilePackageEntry
        {
            Name = "some-safe-lib",
            Version = "1.2.3",
            Ecosystem = "npm",
            Integrity = "sha512-validhash",
            PublishedAtUtc = BaseTime.AddDays(-200),
            HasInstallScripts = true,
        });
        await Assert.That(reviewScript.Decision).IsEqualTo(LockfileAdmissionVerdict.Review);
        await Assert.That(reviewScript.Reasons).Contains("has_install_scripts");

        LockfileAdmissionVerdict reviewTyposquat = gate.Classify(new LockfilePackageEntry
        {
            Name = "lodahs",
            Version = "1.0.0",
            Ecosystem = "npm",
            Integrity = "sha512-validhash",
            PublishedAtUtc = BaseTime.AddDays(-200),
        });
        await Assert.That(reviewTyposquat.Decision).IsEqualTo(LockfileAdmissionVerdict.Review);
        await Assert.That(reviewTyposquat.Reasons.Any(static r =>
            r.StartsWith("typosquat_near:lodash", StringComparison.OrdinalIgnoreCase))).IsTrue();
    }

    [Test]
    public async Task LockfileAdmission_Denies_All_Hard_Violations_And_Applies_Precedence()
    {
        FakeTimeProvider clock = new(BaseTime);
        LockfileAdmissionStageGate gate = new("lockfile", clock);

        (LockfilePackageEntry Entry, string ExpectedReason)[] cases =
        [
            (new LockfilePackageEntry { Name = "", Version = "1.0.0", Integrity = "sha512-a" }, "missing_name"),
            (new LockfilePackageEntry { Name = "pkg-a", Version = null, Integrity = "sha512-a" }, "missing_version"),
            (new LockfilePackageEntry { Name = "pkg-b", Version = "0.0.1-security", Integrity = "sha512-a" }, "security_holder"),
            (new LockfilePackageEntry { Name = "pkg-c", Version = "1.0.0", Integrity = "sha512-a", IsSecurityHolder = true }, "security_holder"),
            (new LockfilePackageEntry { Name = "pkg-d", Version = "*", Integrity = "sha512-a" }, "floating_version"),
            (new LockfilePackageEntry { Name = "pkg-e", Version = "1.2.*", Integrity = "sha512-a" }, "floating_version"),
            (new LockfilePackageEntry { Name = "pkg-f", Version = "1.x.0", Integrity = "sha512-a" }, "floating_version"),
            (new LockfilePackageEntry { Name = "pkg-g", Version = "latest", Integrity = "sha512-a" }, "floating_version"),
            (new LockfilePackageEntry { Name = "pkg-h", Version = "1.0.0", IntegrityRemoved = true }, "integrity_removed"),
            (new LockfilePackageEntry { Name = "pkg-i", Version = "1.0.0", Ecosystem = "npm", Integrity = null }, "missing_integrity"),
            (new LockfilePackageEntry { Name = "pkg-j", Version = "1.0.0", Integrity = "sha512-a", ResolvedUrl = "git+https://github.com/example/repo.git" }, "unapproved_source_url"),
            (new LockfilePackageEntry { Name = "pkg-k", Version = "1.0.0", Integrity = "sha512-a", ResolvedUrl = "http://registry.example.org/pkg-1.0.0.tgz" }, "unapproved_source_url"),
        ];

        foreach ((LockfilePackageEntry entry, string expectedReason) in cases)
        {
            LockfileAdmissionVerdict verdict = gate.Classify(entry);
            await Assert.That(verdict.IsDenied).IsTrue();
            await Assert.That(verdict.Reasons).Contains(expectedReason);
        }

        // Precedence: DENY beats HOLD and REVIEW.
        LockfileAdmissionVerdict combined = gate.Classify(new LockfilePackageEntry
        {
            Name = "lodahs",
            Version = "1.0.0",
            IntegrityRemoved = true,
            HasInstallScripts = true,
            PublishedAtUtc = BaseTime.AddDays(-1),
        });
        await Assert.That(combined.Decision).IsEqualTo(LockfileAdmissionVerdict.Deny);
        await Assert.That(combined.Reasons).Contains("integrity_removed");
        await Assert.That(combined.Reasons).Contains("package_age_hold");
        await Assert.That(combined.Reasons).Contains("has_install_scripts");
    }

    [Test]
    public async Task LockfileAdmission_Routes_PrivateScopes_And_Honors_AllowedSourcePrefixes()
    {
        Dictionary<string, string> mirrors = new(StringComparer.OrdinalIgnoreCase)
        {
            ["@internal/*"] = "https://mirror.example.org/npm/",
        };
        LockfileAdmissionStageGate gate = new(
            "lockfile",
            new FakeTimeProvider(BaseTime),
            privateScopeRegistries: mirrors,
            allowedSourcePrefixes: ["https://mirror.example.org/", "git+https://git.example.org/"]);

        LockfileAdmissionVerdict routed = gate.Classify(new LockfilePackageEntry
        {
            Name = "@internal/telemetry",
            Version = "2.1.0",
            Ecosystem = "npm",
            Integrity = "sha512-valid",
            ResolvedUrl = "git+https://git.example.org/internal/telemetry.git",
            PublishedAtUtc = BaseTime.AddDays(-150),
        });
        await Assert.That(routed.IsAllowed).IsTrue();
        await Assert.That(routed.RoutedRegistry).IsEqualTo("https://mirror.example.org/npm/");

        LockfileAdmissionVerdict cpm = gate.Classify(new LockfilePackageEntry
        {
            Name = "Serilog",
            Version = "4.0.0",
            Ecosystem = "nuget",
            LockfilePath = "Directory.Packages.props",
        });
        await Assert.That(cpm.IsAllowed).IsTrue();
    }

    private const string EightFormatDiff = """
        diff --git a/Directory.Packages.props b/Directory.Packages.props
        --- a/Directory.Packages.props
        +++ b/Directory.Packages.props
        @@ -1,3 +1,4 @@
        +    <PackageVersion Include="Serilog" Version="4.1.0" />
        diff --git a/src/packages.lock.json b/src/packages.lock.json
        --- a/src/packages.lock.json
        +++ b/src/packages.lock.json
        @@ -1,5 +1,6 @@
        +      "Dapper": {
        +        "resolved": "2.1.35",
        +        "contentHash": "abc123"
        diff --git a/web/package-lock.json b/web/package-lock.json
        --- a/web/package-lock.json
        +++ b/web/package-lock.json
        @@ -1,5 +1,6 @@
        +    "node_modules/bad-pkg": {
        +      "version": "1.0.0",
        -      "integrity": "sha512-old"
        +      "hasInstallScript": true
        diff --git a/web/pnpm-lock.yaml b/web/pnpm-lock.yaml
        --- a/web/pnpm-lock.yaml
        +++ b/web/pnpm-lock.yaml
        @@ -1,4 +1,5 @@
        +  'chalk@5.3.0':
        +    resolution: {integrity: sha512-pnpmhash, tarball: https://registry.example.org/chalk-5.3.0.tgz}
        diff --git a/rust/Cargo.lock b/rust/Cargo.lock
        --- a/rust/Cargo.lock
        +++ b/rust/Cargo.lock
        @@ -1,4 +1,5 @@
        +[[package]]
        +name = "serde"
        +version = "1.0.215"
        +checksum = "deadbeef"
        diff --git a/go.sum b/go.sum
        --- a/go.sum
        +++ b/go.sum
        @@ -1,2 +1,3 @@
        +example.org/mod v1.2.3 h1:abc=
        diff --git a/py/poetry.lock b/py/poetry.lock
        --- a/py/poetry.lock
        +++ b/py/poetry.lock
        @@ -1,4 +1,5 @@
        +[[package]]
        +name = "requests"
        +version = "2.32.3"
        +hash = "sha256:cafebabe"
        diff --git a/py/uv.lock b/py/uv.lock
        --- a/py/uv.lock
        +++ b/py/uv.lock
        @@ -1,4 +1,5 @@
        +[[package]]
        +name = "fastapi"
        +version = "0.115.0"
        +sdist = { url = "http://insecure.example.org/fastapi.tar.gz", hash = "sha256:1234" }
        """;

    [Test]
    public async Task LockfileAdmission_Scans_All_Eight_Lockfile_Diff_Formats()
    {
        LockfileAdmissionStageGate gate = new("lockfile", new FakeTimeProvider(BaseTime));
        IReadOnlyList<LockfilePackageEntry> entries = LockfileAdmissionStageGate.ScanDiff(EightFormatDiff);

        await Assert.That(entries.Count).IsEqualTo(8);
        await Assert.That(entries.Any(static e => string.Equals(e.Name, "Serilog", StringComparison.Ordinal))).IsTrue();
        await Assert.That(entries.Any(static e => string.Equals(e.Name, "Dapper", StringComparison.Ordinal) && string.Equals(e.Integrity, "abc123", StringComparison.Ordinal))).IsTrue();
        await Assert.That(entries.Any(static e => string.Equals(e.Name, "bad-pkg", StringComparison.Ordinal) && e.IntegrityRemoved && e.HasInstallScripts)).IsTrue();
        await Assert.That(entries.Any(static e => string.Equals(e.Name, "chalk", StringComparison.Ordinal) && string.Equals(e.Integrity, "sha512-pnpmhash", StringComparison.Ordinal))).IsTrue();
        await Assert.That(entries.Any(static e => string.Equals(e.Name, "serde", StringComparison.Ordinal) && string.Equals(e.Integrity, "deadbeef", StringComparison.Ordinal))).IsTrue();
        await Assert.That(entries.Any(static e => string.Equals(e.Name, "example.org/mod", StringComparison.Ordinal) && string.Equals(e.Integrity, "h1:abc=", StringComparison.Ordinal))).IsTrue();
        await Assert.That(entries.Any(static e => string.Equals(e.Name, "requests", StringComparison.Ordinal) && string.Equals(e.Integrity, "sha256:cafebabe", StringComparison.Ordinal))).IsTrue();
        await Assert.That(entries.Any(static e => string.Equals(e.Name, "fastapi", StringComparison.Ordinal) && string.Equals(e.ResolvedUrl, "http://insecure.example.org/fastapi.tar.gz", StringComparison.Ordinal))).IsTrue();

        GateVerdict verdict = await gate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace/repo",
            CandidateDiffText = EightFormatDiff,
        }).ConfigureAwait(false);
        await Assert.That(verdict.Status).IsEqualTo(GateStatus.FailedTerminal);
    }

    [Test]
    public async Task LockfileAdmission_FailsClosed_On_Unscanned_Lockfile_And_Passes_Clean_Diff()
    {
        LockfileAdmissionStageGate gate = new("lockfile", new FakeTimeProvider(BaseTime));

        GateVerdict unscanned = await gate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace/repo",
            ChangedPaths = ["package-lock.json"],
            CandidateDiffText = null,
        }).ConfigureAwait(false);
        await Assert.That(unscanned.Status).IsEqualTo(GateStatus.AwaitingHuman);
        await Assert.That(unscanned.Findings[0].Check).IsEqualTo("lockfile.unscanned_diff");

        GateVerdict clean = await gate.EvaluateAsync(new StageGateContext
        {
            WorkingDirectory = "/workspace/repo",
            ChangedPaths = ["README.md"],
            CandidateDiffText = "+hello world",
        }).ConfigureAwait(false);
        await Assert.That(clean.Status).IsEqualTo(GateStatus.Passed);
    }

    [Test]
    public async Task UndoWindowRecord_VerifyExactBytes_Rejects_Drift_FailClosed()
    {
        byte[] approved = Encoding.UTF8.GetBytes("{\"action\":\"merge\",\"sha\":\"abc123\"}");
        byte[] drifted = Encoding.UTF8.GetBytes("{\"action\":\"merge\",\"sha\":\"abc124\"}");
        byte[] truncated = approved[..^1];
        string expectedHex = Convert.ToHexStringLower(SHA256.HashData(approved));

        UndoWindowRecord record = new()
        {
            ScheduleId = "sched-1",
            TargetSubject = "ag.ev.release",
            PayloadSha256 = expectedHex,
            ReleaseAtUtc = BaseTime.AddMinutes(1),
            Cancelled = false,
        };

        await Assert.That(UndoWindowRecord.ComputeSha256Hex(approved)).IsEqualTo(expectedHex);
        await Assert.That(record.VerifyExactBytes(approved)).IsTrue();
        await Assert.That(record.VerifyExactBytes(drifted)).IsFalse();
        await Assert.That(record.VerifyExactBytes(truncated)).IsFalse();

        UndoWindowRecord malformed = record with { PayloadSha256 = "not-valid-hex" };
        await Assert.That(malformed.VerifyExactBytes(approved)).IsFalse();

        UndoWindowRecord shortDigest = record with { PayloadSha256 = "abcd" };
        await Assert.That(shortDigest.VerifyExactBytes(approved)).IsFalse();
    }
}

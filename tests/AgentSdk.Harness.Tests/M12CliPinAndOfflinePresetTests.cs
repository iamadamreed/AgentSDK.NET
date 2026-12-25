using System.Security.Cryptography;
using System.Text;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Hosting.Processes.Execution;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public sealed class M12CliPinAndOfflinePresetTests
{
    private const string DummyDigestA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string DummyDigestB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Test]
    public async Task PinStore_Verifies_Matching_Sha256_And_Version_For_All_Providers()
    {
        using TempPinDirectory temp = new();
        (string claudePath, string claudeHash) = temp.WriteExecutable("claude", "claude-bin-v2.1.357");
        (string grokPath, string grokHash) = temp.WriteExecutable("grok", "grok-bin-v1.0.116");
        (string agyPath, string agyHash) = temp.WriteExecutable("agy", "agy-bin-v1.6.3");

        Sha256CliPinStore store = new(
        [
            new CliPinEntry
            {
                Provider = AgentProviderId.Claude,
                ExecutableName = "claude",
                ExpectedSha256 = claudeHash.ToUpperInvariant(),
                ExpectedVersion = "2.1.357",
                ResolvedPath = claudePath,
            },
            new CliPinEntry
            {
                Provider = AgentProviderId.Grok,
                ExecutableName = "grok",
                ExpectedSha256 = grokHash,
                ExpectedVersion = "1.0.116",
                ResolvedPath = grokPath,
            },
            new CliPinEntry
            {
                Provider = AgentProviderId.Antigravity,
                ExecutableName = "agy",
                ExpectedSha256 = agyHash,
                ExpectedVersion = "1.6.3",
                ResolvedPath = agyPath,
            },
        ]);

        string resolvedClaude = await store
            .ResolveVerifiedBinaryAsync(AgentProviderId.Claude, actualVersion: "2.1.357")
            .ConfigureAwait(false);
        string resolvedGrok = await store
            .ResolveVerifiedBinaryAsync(AgentProviderId.Grok, actualVersion: "1.0.116")
            .ConfigureAwait(false);
        string resolvedAgy = await store
            .ResolveVerifiedBinaryAsync(AgentProviderId.Antigravity, actualVersion: null)
            .ConfigureAwait(false);

        await Assert.That(resolvedClaude).IsEqualTo(claudePath);
        await Assert.That(resolvedGrok).IsEqualTo(grokPath);
        await Assert.That(resolvedAgy).IsEqualTo(agyPath);
        await Assert.That(store.GetRequiredPin(AgentProviderId.Claude).ExpectedSha256).IsEqualTo(claudeHash);
        await Assert.That(Sha256CliPinStore.DefaultSupportedExecutableNames.Count).IsEqualTo(3);
    }

    [Test]
    public async Task ComputeSha256HexAsync_Returns_Lowercase_Hex_Digest()
    {
        using TempPinDirectory temp = new();
        (string path, string expectedHex) = temp.WriteExecutable("tool", "deterministic-payload");

        string computed = await Sha256CliPinStore.ComputeSha256HexAsync(path).ConfigureAwait(false);

        await Assert.That(computed).IsEqualTo(expectedHex);
        await Assert.That(computed).IsEqualTo(expectedHex.ToLowerInvariant());
    }

    [Test]
    public async Task PinStore_StrictMode_Fails_Closed_On_Sha256_Mismatch()
    {
        using TempPinDirectory temp = new();
        (string path, _) = temp.WriteExecutable("claude", "tampered-binary");

        Sha256CliPinStore store = new(
        [
            new CliPinEntry
            {
                Provider = AgentProviderId.Claude,
                ExecutableName = "claude",
                ExpectedSha256 = DummyDigestA,
                ResolvedPath = path,
            },
        ], strictPinning: true);

        await Assert.That(async () => await store.VerifyBinaryAsync(AgentProviderId.Claude, path).ConfigureAwait(false))
            .Throws<AgentStartupException>();
    }

    [Test]
    public async Task PinStore_StrictMode_Fails_Closed_On_Version_Mismatch_And_Missing_Pin()
    {
        using TempPinDirectory temp = new();
        (string path, string hash) = temp.WriteExecutable("grok", "grok-binary");

        Sha256CliPinStore store = new(
        [
            new CliPinEntry
            {
                Provider = AgentProviderId.Grok,
                ExecutableName = "grok",
                ExpectedSha256 = hash,
                ExpectedVersion = "1.0.116",
                ResolvedPath = path,
            },
        ], strictPinning: true);

        await Assert.That(async () =>
                await store.VerifyBinaryAsync(AgentProviderId.Grok, path, actualVersion: "1.0.115").ConfigureAwait(false))
            .Throws<AgentStartupException>();

        await Assert.That(async () =>
                await store.VerifyBinaryAsync(AgentProviderId.Grok, path, actualVersion: "   ").ConfigureAwait(false))
            .Throws<AgentStartupException>();

        await Assert.That(async () =>
                await store.VerifyBinaryAsync(AgentProviderId.Claude, path).ConfigureAwait(false))
            .Throws<AgentStartupException>();

        await Assert.That(() => store.GetRequiredPin(AgentProviderId.Claude))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task PinStore_NonStrictMode_Allows_Mismatch_And_Missing_Pin()
    {
        using TempPinDirectory temp = new();
        (string path, _) = temp.WriteExecutable("agy", "unpinned-binary");

        Sha256CliPinStore store = new(
        [
            new CliPinEntry
            {
                Provider = AgentProviderId.Antigravity,
                ExecutableName = "agy",
                ExpectedSha256 = DummyDigestB,
                ExpectedVersion = "1.6.3",
                ResolvedPath = path,
            },
        ], strictPinning: false);

        await store.VerifyBinaryAsync(AgentProviderId.Antigravity, path, actualVersion: "9.9.9").ConfigureAwait(false);
        await store.VerifyBinaryAsync(AgentProviderId.Claude, path).ConfigureAwait(false);

        await Assert.That(store.StrictPinning).IsFalse();
    }

    [Test]
    public async Task PinStore_Rejects_AutoUpdater_Directories_Without_False_Positives()
    {
        Sha256CliPinStore store = new(
        [
            new CliPinEntry
            {
                Provider = AgentProviderId.Claude,
                ExecutableName = "claude",
                ExpectedSha256 = DummyDigestA,
            },
        ], strictPinning: true, disallowedAutoUpdaterDirectories: ["/opt/vendor-self-update"]);

        await Assert.That(store.IsInAutoUpdaterDirectory("/home/runner/.local/share/claude/versions/2.1.357/claude")).IsTrue();
        await Assert.That(store.IsInAutoUpdaterDirectory("/home/runner/.grok/updates/grok")).IsTrue();
        await Assert.That(store.IsInAutoUpdaterDirectory("/home/runner/.agy/updates/agy")).IsTrue();
        await Assert.That(store.IsInAutoUpdaterDirectory("C:\\Tools\\AppData\\Local\\claude\\claude.exe")).IsTrue();
        await Assert.That(store.IsInAutoUpdaterDirectory("/opt/vendor-self-update/bin/claude")).IsTrue();

        await Assert.That(store.IsInAutoUpdaterDirectory("/opt/agentsdk/pins/claude-2.1.357/claude")).IsFalse();
        await Assert.That(store.IsInAutoUpdaterDirectory("/opt/agentsdk/updater-docs/claude")).IsFalse();
    }

    [Test]
    public async Task PinStore_StrictMode_Throws_For_Binary_Inside_Custom_AutoUpdater_Directory()
    {
        using TempPinDirectory temp = new();
        string updaterDir = Path.Combine(temp.RootPath, "auto-update");
        (string path, string hash) = TempPinDirectory.WriteExecutableInDirectory(updaterDir, "claude", "claude-auto");

        Sha256CliPinStore store = new(
        [
            new CliPinEntry
            {
                Provider = AgentProviderId.Claude,
                ExecutableName = "claude",
                ExpectedSha256 = hash,
                ResolvedPath = path,
            },
        ], strictPinning: true);

        await Assert.That(async () => await store.VerifyBinaryAsync(AgentProviderId.Claude, path).ConfigureAwait(false))
            .Throws<AgentStartupException>();
    }

    [Test]
    public async Task PinStore_Validates_Constructor_Arguments()
    {
        await Assert.That(() => new Sha256CliPinStore(
        [
            new CliPinEntry
            {
                Provider = AgentProviderId.Claude,
                ExecutableName = "claude",
                ExpectedSha256 = "not-a-valid-sha256",
            },
        ])).Throws<ArgumentException>();

        await Assert.That(() => new Sha256CliPinStore(
        [
            new CliPinEntry
            {
                Provider = AgentProviderId.Claude,
                ExecutableName = "claude",
                ExpectedSha256 = DummyDigestA,
            },
            new CliPinEntry
            {
                Provider = AgentProviderId.Claude,
                ExecutableName = "claude",
                ExpectedSha256 = DummyDigestB,
            },
        ])).Throws<ArgumentException>();

        await Assert.That(() => new Sha256CliPinStore(
        [
            new CliPinEntry
            {
                Provider = AgentProviderId.Grok,
                ExecutableName = "   ",
                ExpectedSha256 = DummyDigestA,
            },
        ])).Throws<ArgumentException>();
    }

    [Test]
    public async Task ModelCatalogValidator_Enforces_Active_Deprecated_And_Unknown_Models()
    {
        Sha256CliPinStore store = new(
        [
            new CliPinEntry
            {
                Provider = AgentProviderId.Claude,
                ExecutableName = "claude",
                ExpectedSha256 = DummyDigestA,
                ActiveModels = ["claude-sonnet-4-6", "claude-opus-4-6", "dual-listed-model"],
                DeprecatedModels = ["claude-legacy-1", "dual-listed-model"],
            },
            new CliPinEntry
            {
                Provider = AgentProviderId.Grok,
                ExecutableName = "grok",
                ExpectedSha256 = DummyDigestB,
                ActiveModels = [],
            },
        ], strictPinning: true);

        CliModelCatalogValidator validator = new(store);

        validator.ValidateModel(AgentProviderId.Claude, null);
        validator.ValidateModel(AgentProviderId.Claude, "claude-sonnet-4-6");
        validator.ValidateModel(AgentProviderId.Claude, "CLAUDE-OPUS-4-6");

        await Assert.That(validator.IsModelActive(AgentProviderId.Claude, "claude-sonnet-4-6")).IsTrue();
        await Assert.That(validator.IsModelActive(AgentProviderId.Claude, "dual-listed-model")).IsFalse();
        await Assert.That(validator.IsModelDeprecated(AgentProviderId.Claude, "claude-legacy-1")).IsTrue();
        await Assert.That(validator.IsModelDeprecated(AgentProviderId.Claude, "dual-listed-model")).IsTrue();
        await Assert.That(validator.GetActiveModels(AgentProviderId.Claude).Count).IsEqualTo(3);
        await Assert.That(validator.GetDeprecatedModels(AgentProviderId.Claude).Count).IsEqualTo(2);

        await Assert.That(() => validator.ValidateModel(AgentProviderId.Claude, "   "))
            .Throws<ArgumentException>();
        await Assert.That(() => validator.ValidateModel(AgentProviderId.Claude, "claude-legacy-1"))
            .Throws<AgentStartupException>();
        await Assert.That(() => validator.ValidateModel(AgentProviderId.Claude, "dual-listed-model"))
            .Throws<AgentStartupException>();
        await Assert.That(() => validator.ValidateModel(AgentProviderId.Claude, "claude-unknown-9"))
            .Throws<AgentStartupException>();
        await Assert.That(() => validator.ValidateModel(AgentProviderId.Grok, "grok-4.5"))
            .Throws<AgentStartupException>();
        await Assert.That(() => validator.ValidateModel(AgentProviderId.Antigravity, "gemini-helium"))
            .Throws<AgentStartupException>();
    }

    [Test]
    public async Task ModelCatalogValidator_NonStrictMode_Allows_Missing_Catalog_And_Empty_Active_List()
    {
        Sha256CliPinStore store = new(
        [
            new CliPinEntry
            {
                Provider = AgentProviderId.Grok,
                ExecutableName = "grok",
                ExpectedSha256 = DummyDigestB,
                ActiveModels = [],
                DeprecatedModels = ["grok-retired"],
            },
        ], strictPinning: false);

        CliModelCatalogValidator validator = new(store);

        validator.ValidateModel(AgentProviderId.Grok, "grok-4.5");
        validator.ValidateModel(AgentProviderId.Antigravity, "gemini-helium");

        await Assert.That(() => validator.ValidateModel(AgentProviderId.Grok, "grok-retired"))
            .Throws<AgentStartupException>();
    }

    [Test]
    public async Task OfflineToolchainEnvironment_Applies_All_Presets_Without_Overwriting_Secrets_Or_Overrides()
    {
        Dictionary<string, string> original = new(StringComparer.Ordinal)
        {
            ["ANTHROPIC_API_KEY"] = "secret-placeholder-value",
            ["GITHUB_TOKEN"] = "token-placeholder-value",
            ["GOPROXY"] = "https://custom.example.invalid",
        };

        IReadOnlyDictionary<string, string> applied = OfflineToolchainEnvironment.Apply(original, preserveExisting: true);

        await Assert.That(original.ContainsKey("CARGO_NET_OFFLINE")).IsFalse();
        await Assert.That(applied["ANTHROPIC_API_KEY"]).IsEqualTo("secret-placeholder-value");
        await Assert.That(applied["GITHUB_TOKEN"]).IsEqualTo("token-placeholder-value");
        await Assert.That(applied["GOPROXY"]).IsEqualTo("https://custom.example.invalid");

        await Assert.That(applied["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"]).IsEqualTo("true");
        await Assert.That(applied["DOTNET_SDK_VULNERABILITY_CHECK_DISABLE"]).IsEqualTo("true");
        await Assert.That(applied["DOTNET_CLI_TELEMETRY_OPTOUT"]).IsEqualTo("1");
        await Assert.That(applied["TESTINGPLATFORM_TELEMETRY_OPTOUT"]).IsEqualTo("1");
        await Assert.That(applied["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"]).IsEqualTo("1");
        await Assert.That(applied["DOTNET_GENERATE_ASPNET_CERTIFICATE"]).IsEqualTo("false");
        await Assert.That(applied["DO_NOT_TRACK"]).IsEqualTo("1");
        await Assert.That(applied["NPM_CONFIG_UPDATE_NOTIFIER"]).IsEqualTo("false");
        await Assert.That(applied["NPM_CONFIG_AUDIT"]).IsEqualTo("false");
        await Assert.That(applied["NPM_CONFIG_FUND"]).IsEqualTo("false");
        await Assert.That(applied["NODE_USE_ENV_PROXY"]).IsEqualTo("1");
        await Assert.That(applied["CARGO_NET_OFFLINE"]).IsEqualTo("true");
        await Assert.That(applied["PIP_DISABLE_PIP_VERSION_CHECK"]).IsEqualTo("1");
        await Assert.That(OfflineToolchainEnvironment.DefaultVariables.Count).IsEqualTo(14);

        IReadOnlyDictionary<string, string> overwritten = OfflineToolchainEnvironment.Apply(original, preserveExisting: false);
        await Assert.That(overwritten["GOPROXY"]).IsEqualTo("off");
        await Assert.That(overwritten["ANTHROPIC_API_KEY"]).IsEqualTo("secret-placeholder-value");
        await Assert.That(overwritten["GITHUB_TOKEN"]).IsEqualTo("token-placeholder-value");
    }

    [Test]
    public async Task OfflineToolchainEnvironment_ApplyTo_Updates_In_Place_Preserving_Secrets()
    {
        Dictionary<string, string> env = new(StringComparer.Ordinal)
        {
            ["XAI_API_KEY"] = "xai-placeholder",
        };

        OfflineToolchainEnvironment.ApplyTo(env);

        await Assert.That(env["XAI_API_KEY"]).IsEqualTo("xai-placeholder");
        await Assert.That(env["CARGO_NET_OFFLINE"]).IsEqualTo("true");
        await Assert.That(env["GOPROXY"]).IsEqualTo("off");
        await Assert.That(env["NODE_USE_ENV_PROXY"]).IsEqualTo("1");
    }

    private sealed class TempPinDirectory : IDisposable
    {
        public TempPinDirectory()
        {
            RootPath = Path.Combine(Path.GetTempPath(), string.Concat("agentsdk-m12-pin-", Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(RootPath);
        }

        public string RootPath { get; }

        public (string FilePath, string Sha256Hex) WriteExecutable(string name, string content) =>
            WriteExecutableInDirectory(Path.Combine(RootPath, "pins"), name, content);

        public static (string FilePath, string Sha256Hex) WriteExecutableInDirectory(string directory, string name, string content)
        {
            Directory.CreateDirectory(directory);
            string filePath = Path.Combine(directory, name);
            byte[] payload = Encoding.UTF8.GetBytes(content);
            File.WriteAllBytes(filePath, payload);

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    filePath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            string hex = Convert.ToHexStringLower(SHA256.HashData(payload));
            return (filePath, hex);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(RootPath))
                {
                    Directory.Delete(RootPath, recursive: true);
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
}

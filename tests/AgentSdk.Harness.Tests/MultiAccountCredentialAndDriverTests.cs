using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Accounts;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Harness.Grok;
using AgentSdk.Hosting.Processes.Accounts;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Hosting.Processes.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using TUnit.Core.Enums;

namespace AgentSdk.Harness.Tests;

public sealed class MultiAccountCredentialAndDriverTests
{
    private const int OversizedCredentialBytes = 66 * 1024;
    private static readonly DateTimeOffset s_fixedNow = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    // -------------------------------------------------------------------------
    // 1. LocalProcessHost credential delivery
    // -------------------------------------------------------------------------

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHost_EnvironmentValue_Delivers_Directly_Without_Secrets_Directory()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string value = BuildSyntheticValue("env");
            (string workDir, string tmpDir) = PrepareWorkAndTempDirs(tempRoot);
            CredentialBinding binding = new(
                "direct-env",
                "TEST_CRED_VALUE",
                CredentialDeliveryMode.EnvironmentValue,
                Encoding.UTF8.GetBytes(value));

            const string script =
                """
                printf 'VAL=%s\n' "${TEST_CRED_VALUE:-}"
                if [ -d "$TMPDIR/.secrets" ]; then echo 'HAS_SECRETS=true'; else echo 'HAS_SECRETS=false'; fi
                """;

            Dictionary<string, string> output = await RunShellPlanAsync(workDir, tmpDir, script, [binding]).ConfigureAwait(false);
            await Assert.That(output.GetValueOrDefault("VAL")).IsEqualTo(value);
            await Assert.That(output.GetValueOrDefault("HAS_SECRETS")).IsEqualTo("false");
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

#if NET11_0_OR_GREATER
    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHost_FileDescriptor_Net11_Uses_Anonymous_Pipe_Fd_Integer()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string value = BuildSyntheticValue("pipe");
            (string workDir, string tmpDir) = PrepareWorkAndTempDirs(tempRoot);
            CredentialBinding binding = new(
                "pipe-token",
                "TEST_TOKEN_FILE_DESCRIPTOR",
                CredentialDeliveryMode.FileDescriptor,
                Encoding.UTF8.GetBytes(value))
            {
                FallbackValueEnvVar = "TEST_TOKEN_FALLBACK",
            };

            const string script =
                """
                printf 'FD=%s\n' "${TEST_TOKEN_FILE_DESCRIPTOR:-}"
                printf 'FALLBACK=%s\n' "${TEST_TOKEN_FALLBACK:-}"
                printf 'PIPE_DATA=%s\n' "$(cat "/dev/fd/${TEST_TOKEN_FILE_DESCRIPTOR}")"
                if [ -d "$TMPDIR/.secrets" ]; then echo 'HAS_SECRETS=true'; else echo 'HAS_SECRETS=false'; fi
                """;

            Dictionary<string, string> output = await RunShellPlanAsync(workDir, tmpDir, script, [binding]).ConfigureAwait(false);
            string? fdText = output.GetValueOrDefault("FD");
            bool isInteger = int.TryParse(fdText, NumberStyles.None, CultureInfo.InvariantCulture, out int fdValue);

            await Assert.That(isInteger).IsTrue();
            await Assert.That(fdValue).IsGreaterThanOrEqualTo(0);
            await Assert.That(output.GetValueOrDefault("FALLBACK")).IsEqualTo(string.Empty);
            await Assert.That(output.GetValueOrDefault("PIPE_DATA")).IsEqualTo(value);
            await Assert.That(output.GetValueOrDefault("HAS_SECRETS")).IsEqualTo("false");
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }
#else
    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHost_FileDescriptor_Net10_Falls_Back_To_FallbackValueEnvVar()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string value = BuildSyntheticValue("fb");
            (string workDir, string tmpDir) = PrepareWorkAndTempDirs(tempRoot);
            CredentialBinding binding = new(
                "fd-token",
                "TEST_TOKEN_FILE_DESCRIPTOR",
                CredentialDeliveryMode.FileDescriptor,
                Encoding.UTF8.GetBytes(value))
            {
                FallbackValueEnvVar = "TEST_TOKEN_FALLBACK",
            };

            const string script =
                """
                printf 'FD=%s\n' "${TEST_TOKEN_FILE_DESCRIPTOR:-}"
                printf 'FALLBACK=%s\n' "${TEST_TOKEN_FALLBACK:-}"
                if [ -d "$TMPDIR/.secrets" ]; then echo 'HAS_SECRETS=true'; else echo 'HAS_SECRETS=false'; fi
                """;

            Dictionary<string, string> output = await RunShellPlanAsync(workDir, tmpDir, script, [binding]).ConfigureAwait(false);
            await Assert.That(output.GetValueOrDefault("FD")).IsEqualTo(string.Empty);
            await Assert.That(output.GetValueOrDefault("FALLBACK")).IsEqualTo(value);
            await Assert.That(output.GetValueOrDefault("HAS_SECRETS")).IsEqualTo("false");
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHost_FileDescriptor_Net10_Without_Fallback_Throws_AgentStartupException()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            (string workDir, string tmpDir) = PrepareWorkAndTempDirs(tempRoot);
            CredentialBinding binding = new(
                "fd-no-fallback",
                "TEST_TOKEN_FILE_DESCRIPTOR",
                CredentialDeliveryMode.FileDescriptor,
                Encoding.UTF8.GetBytes(BuildSyntheticValue("nofb")));

            LocalProcessHost host = new(new FakeTimeProvider(s_fixedNow));
            AgentLaunchPlan plan = BuildShellLaunchPlan(workDir, tmpDir, "echo ok", [binding]);
            ProcessLaunchRequest request = new(new SessionId("cred-fd-nofb"), AgentEpoch: 1, plan);

            await Assert.That(async () => await host.LaunchAsync(request).ConfigureAwait(false))
                .Throws<AgentStartupException>();
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }
#endif

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHost_Oversized_FileDescriptor_Without_Fallback_Throws_AgentStartupException()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            (string workDir, string tmpDir) = PrepareWorkAndTempDirs(tempRoot);
            string oversized = new('x', OversizedCredentialBytes);
            CredentialBinding binding = new(
                "oversized-fd",
                "TEST_BIG_FILE_DESCRIPTOR",
                CredentialDeliveryMode.FileDescriptor,
                Encoding.UTF8.GetBytes(oversized));

            LocalProcessHost host = new(new FakeTimeProvider(s_fixedNow));
            AgentLaunchPlan plan = BuildShellLaunchPlan(workDir, tmpDir, "echo ok", [binding]);
            ProcessLaunchRequest request = new(new SessionId("cred-big-nofb"), AgentEpoch: 1, plan);

            await Assert.That(async () => await host.LaunchAsync(request).ConfigureAwait(false))
                .Throws<AgentStartupException>();
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task LocalProcessHost_Oversized_FileDescriptor_With_Fallback_Delivers_Via_FallbackValueEnvVar()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            (string workDir, string tmpDir) = PrepareWorkAndTempDirs(tempRoot);
            byte[] payload = Encoding.UTF8.GetBytes(new string('y', OversizedCredentialBytes));
            CredentialBinding binding = new(
                "oversized-fd-fb",
                "TEST_BIG_FILE_DESCRIPTOR",
                CredentialDeliveryMode.FileDescriptor,
                payload)
            {
                FallbackValueEnvVar = "TEST_BIG_FALLBACK",
            };

            const string script =
                """
                printf 'FD=%s\n' "${TEST_BIG_FILE_DESCRIPTOR:-}"
                printf 'LEN=%s\n' "${#TEST_BIG_FALLBACK}"
                if [ -d "$TMPDIR/.secrets" ]; then echo 'HAS_SECRETS=true'; else echo 'HAS_SECRETS=false'; fi
                """;

            Dictionary<string, string> output = await RunShellPlanAsync(workDir, tmpDir, script, [binding]).ConfigureAwait(false);
            await Assert.That(output.GetValueOrDefault("FD")).IsEqualTo(string.Empty);
            await Assert.That(output.GetValueOrDefault("LEN")).IsEqualTo(OversizedCredentialBytes.ToString(CultureInfo.InvariantCulture));
            await Assert.That(output.GetValueOrDefault("HAS_SECRETS")).IsEqualTo("false");
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    // -------------------------------------------------------------------------
    // 2. Credential Stores
    // -------------------------------------------------------------------------

    [Test]
    public async Task InMemoryStore_Set_Resolve_ListSorted_Remove_And_Redacts_ToString()
    {
        InMemoryAccountCredentialStore store = new();
        string secret = BuildSyntheticValue("secret");
        byte[] secretBytes = Encoding.UTF8.GetBytes(secret);

        AccountAuthMaterial materialB = CreateMaterial(AgentProviderId.Claude, "beta", AccountAuthKind.StaticOAuthToken, secretBytes);
        AccountAuthMaterial materialA = CreateMaterial(AgentProviderId.Claude, "alpha", AccountAuthKind.ApiKey, secretBytes);

        store.Set(materialB);
        store.Set(materialA);

        IReadOnlyList<AccountId> accounts = await store.ListAccountsAsync(AgentProviderId.Claude).ConfigureAwait(false);
        await Assert.That(accounts.Select(static a => a.Value).ToArray()).IsEquivalentTo(["alpha", "beta"]);
        await Assert.That(accounts[0].Value).IsEqualTo("alpha");
        await Assert.That(accounts[1].Value).IsEqualTo("beta");

        AccountAuthMaterial? resolved = await store.ResolveAsync(AgentProviderId.Claude, new AccountId("alpha")).ConfigureAwait(false);
        await Assert.That(resolved).IsNotNull();
        await Assert.That(resolved!.SecretBytes.Span.SequenceEqual(secretBytes)).IsTrue();
        await Assert.That(resolved.ToString()).Contains("[REDACTED", StringComparison.Ordinal);
        await Assert.That(resolved.ToString()).DoesNotContain(secret, StringComparison.Ordinal);

        await Assert.That(store.Remove(AgentProviderId.Claude, new AccountId("beta"))).IsTrue();
        await Assert.That(store.Remove(AgentProviderId.Claude, new AccountId("beta"))).IsFalse();
        await Assert.That(await store.ResolveAsync(AgentProviderId.Claude, new AccountId("beta")).ConfigureAwait(false)).IsNull();
    }

    [Test]
    public async Task InMemoryStore_TryCommitRefreshedAsync_Enforces_VersionTag_Cas()
    {
        InMemoryAccountCredentialStore store = new();
        AccountId accountId = new("acct-one");
        store.Set(CreateMaterial(AgentProviderId.Claude, accountId.Value, AccountAuthKind.StaticOAuthToken, Encoding.UTF8.GetBytes(BuildSyntheticValue("v1")), versionTag: "v1"));

        AccountAuthMaterial? initial = await store.ResolveAsync(AgentProviderId.Claude, accountId).ConfigureAwait(false);
        await Assert.That(initial?.VersionTag).IsEqualTo("v1");

        byte[] updatedBytes = Encoding.UTF8.GetBytes(BuildSyntheticValue("v2"));
        AccountAuthMaterial updated = CreateMaterial(AgentProviderId.Claude, accountId.Value, AccountAuthKind.StaticOAuthToken, updatedBytes);

        bool committed = await store.TryCommitRefreshedAsync(updated, "v1").ConfigureAwait(false);
        bool staleCommit = await store.TryCommitRefreshedAsync(updated, "v1").ConfigureAwait(false);
        AccountAuthMaterial? current = await store.ResolveAsync(AgentProviderId.Claude, accountId).ConfigureAwait(false);

        await Assert.That(committed).IsTrue();
        await Assert.That(staleCommit).IsFalse();
        await Assert.That(current?.VersionTag).IsNotEqualTo("v1");
        await Assert.That(current!.SecretBytes.Span.SequenceEqual(updatedBytes)).IsTrue();
    }

    [Test]
    public async Task EnvironmentStore_Resolves_Token_And_ApiKey_With_KnownAccounts()
    {
        string tokenValue = BuildSyntheticValue("tok");
        string keyValue = BuildSyntheticValue("key");
        Dictionary<string, string> env = new(StringComparer.Ordinal)
        {
            ["CUSTOM_CLAUDE_ACCOUNT_ALPHA_TOKEN"] = tokenValue,
            ["CUSTOM_CLAUDE_ACCOUNT_BETA_API_KEY"] = keyValue,
        };
        Dictionary<AgentProviderId, IReadOnlyList<AccountId>> known = new()
        {
            [AgentProviderId.Claude] = [new AccountId("beta"), new AccountId("alpha"), new AccountId("missing")],
        };

        EnvironmentAccountCredentialStore store = new(
            getEnvironmentVariable: k => env.GetValueOrDefault(k),
            prefix: "CUSTOM",
            knownAccounts: known);

        IReadOnlyList<AccountId> accounts = await store.ListAccountsAsync(AgentProviderId.Claude).ConfigureAwait(false);
        await Assert.That(accounts.Select(static a => a.Value).ToArray()).IsEquivalentTo(["alpha", "beta"]);
        await Assert.That(accounts[0].Value).IsEqualTo("alpha");

        AccountAuthMaterial? alpha = await store.ResolveAsync(AgentProviderId.Claude, new AccountId("alpha")).ConfigureAwait(false);
        AccountAuthMaterial? beta = await store.ResolveAsync(AgentProviderId.Claude, new AccountId("beta")).ConfigureAwait(false);

        await Assert.That(alpha?.Kind).IsEqualTo(AccountAuthKind.StaticOAuthToken);
        await Assert.That(Encoding.UTF8.GetString(alpha!.SecretBytes.Span)).IsEqualTo(tokenValue);
        await Assert.That(beta?.Kind).IsEqualTo(AccountAuthKind.ApiKey);
        await Assert.That(Encoding.UTF8.GetString(beta!.SecretBytes.Span)).IsEqualTo(keyValue);
    }

    [Test]
    public async Task EnvironmentStore_Discovers_Accounts_From_EnvironmentSnapshot()
    {
        string tokenValue = BuildSyntheticValue("snap-tok");
        string keyValue = BuildSyntheticValue("snap-key");
        Dictionary<string, string> snapshot = new(StringComparer.Ordinal)
        {
            ["AGENTSDK_GROK_ACCOUNT_ZETA_API_KEY"] = keyValue,
            ["AGENTSDK_GROK_ACCOUNT_ALPHA_TOKEN"] = tokenValue,
            ["AGENTSDK_GROK_ACCOUNT_EMPTY_TOKEN"] = "   ",
            ["UNRELATED_VAR"] = "ignored",
        };

        EnvironmentAccountCredentialStore store = new(environmentSnapshot: snapshot);
        IReadOnlyList<AccountId> accounts = await store.ListAccountsAsync(AgentProviderId.Grok).ConfigureAwait(false);

        await Assert.That(accounts.Count).IsEqualTo(2);
        await Assert.That(accounts[0].Value).IsEqualTo("alpha");
        await Assert.That(accounts[1].Value).IsEqualTo("zeta");

        AccountAuthMaterial? alpha = await store.ResolveAsync(AgentProviderId.Grok, new AccountId("alpha")).ConfigureAwait(false);
        await Assert.That(alpha?.Kind).IsEqualTo(AccountAuthKind.StaticOAuthToken);
        await Assert.That(Encoding.UTF8.GetString(alpha!.SecretBytes.Span)).IsEqualTo(tokenValue);
    }

    [Test]
    public async Task DirectoryProfileStore_Resolves_Canonical_Path_Without_Trailing_Slash()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string rootWithSlash = tempRoot + Path.DirectorySeparatorChar;
            string accountDir = Path.Combine(tempRoot, "claude", "primary");
            Directory.CreateDirectory(accountDir);

            DirectoryProfileAccountStore store = new(rootWithSlash, new FakeTimeProvider(s_fixedNow));
            AccountAuthMaterial? material = await store.ResolveAsync(AgentProviderId.Claude, new AccountId("primary")).ConfigureAwait(false);

            await Assert.That(material).IsNotNull();
            await Assert.That(material!.Kind).IsEqualTo(AccountAuthKind.ManagedProfileDirectory);
            await Assert.That(material.ProfileDirectory).IsEqualTo(Path.GetFullPath(accountDir));
            await Assert.That(material.ProfileDirectory!.EndsWith(Path.DirectorySeparatorChar)).IsFalse();
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task DirectoryProfileStore_Rejects_Invalid_Slugs_And_Symlink_Escaping_Root()
    {
        string tempRoot = CreateTempDirectory();
        string outsideDir = CreateTempDirectory();
        try
        {
            string providerDir = Path.Combine(tempRoot, "claude");
            Directory.CreateDirectory(providerDir);
            string symlinkPath = Path.Combine(providerDir, "escape");
            Directory.CreateSymbolicLink(symlinkPath, outsideDir);

            DirectoryProfileAccountStore store = new(tempRoot, new FakeTimeProvider(s_fixedNow));

            await Assert.That(() => new AccountId(".")).Throws<ArgumentException>();
            await Assert.That(() => new AccountId("..")).Throws<ArgumentException>();
            await Assert.That(() => new AccountId("a/b")).Throws<ArgumentException>();
            await Assert.That(async () => await store.ResolveAsync(AgentProviderId.Claude, default).ConfigureAwait(false))
                .Throws<ArgumentException>();
            await Assert.That(async () => await store.ResolveAsync(AgentProviderId.Claude, new AccountId("escape")).ConfigureAwait(false))
                .Throws<UnauthorizedAccessException>();

            IReadOnlyList<AccountId> listed = await store.ListAccountsAsync(AgentProviderId.Claude).ConfigureAwait(false);
            await Assert.That(listed.Count).IsEqualTo(0);
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
            DeleteDirectoryQuietly(outsideDir);
        }
    }

    [Test]
    public async Task DirectoryProfileStore_TryCommitRefreshedAsync_Enforces_VersionFile_Cas()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string accountDir = Path.Combine(tempRoot, "claude", "acct1");
            Directory.CreateDirectory(accountDir);
            await File.WriteAllTextAsync(Path.Combine(accountDir, "version.txt"), "v-init", Encoding.UTF8).ConfigureAwait(false);

            DirectoryProfileAccountStore store = new(tempRoot, new FakeTimeProvider(s_fixedNow));
            AccountAuthMaterial? initial = await store.ResolveAsync(AgentProviderId.Claude, new AccountId("acct1")).ConfigureAwait(false);
            await Assert.That(initial?.VersionTag).IsEqualTo("v-init");

            byte[] updatedBytes = Encoding.UTF8.GetBytes(BuildSyntheticValue("profile-auth"));
            AccountAuthMaterial updated = CreateMaterial(AgentProviderId.Claude, "acct1", AccountAuthKind.ManagedProfileDirectory, updatedBytes);

            bool stale = await store.TryCommitRefreshedAsync(updated, "v-wrong").ConfigureAwait(false);
            bool committed = await store.TryCommitRefreshedAsync(updated, "v-init").ConfigureAwait(false);
            bool secondStale = await store.TryCommitRefreshedAsync(updated, "v-init").ConfigureAwait(false);
            AccountAuthMaterial? reloaded = await store.ResolveAsync(AgentProviderId.Claude, new AccountId("acct1")).ConfigureAwait(false);

            await Assert.That(stale).IsFalse();
            await Assert.That(committed).IsTrue();
            await Assert.That(secondStale).IsFalse();
            await Assert.That(reloaded?.VersionTag).IsNotNull();
            await Assert.That(reloaded!.VersionTag).IsNotEqualTo("v-init");

            byte[] savedAuth = await File.ReadAllBytesAsync(Path.Combine(accountDir, "auth.json")).ConfigureAwait(false);
            await Assert.That(savedAuth.AsSpan().SequenceEqual(updatedBytes)).IsTrue();
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    public async Task CompositeStore_Resolves_FirstMatch_Lists_DistinctSorted_And_Commits_Sequentially()
    {
        InMemoryAccountCredentialStore primary = new();
        InMemoryAccountCredentialStore secondary = new();

        byte[] firstBytes = Encoding.UTF8.GetBytes(BuildSyntheticValue("first"));
        byte[] shadowBytes = Encoding.UTF8.GetBytes(BuildSyntheticValue("shadow"));
        byte[] secondaryOnlyBytes = Encoding.UTF8.GetBytes(BuildSyntheticValue("second"));

        primary.Set(CreateMaterial(AgentProviderId.Claude, "shared", AccountAuthKind.StaticOAuthToken, firstBytes, versionTag: "v1"));
        primary.Set(CreateMaterial(AgentProviderId.Claude, "z-only", AccountAuthKind.ApiKey, firstBytes, versionTag: "v1"));
        secondary.Set(CreateMaterial(AgentProviderId.Claude, "shared", AccountAuthKind.StaticOAuthToken, shadowBytes, versionTag: "v9"));
        secondary.Set(CreateMaterial(AgentProviderId.Claude, "a-only", AccountAuthKind.ApiKey, secondaryOnlyBytes, versionTag: "s1"));

        CompositeAccountCredentialStore composite = new([primary, secondary]);

        AccountAuthMaterial? resolved = await composite.ResolveAsync(AgentProviderId.Claude, new AccountId("shared")).ConfigureAwait(false);
        await Assert.That(resolved!.SecretBytes.Span.SequenceEqual(firstBytes)).IsTrue();

        IReadOnlyList<AccountId> listed = await composite.ListAccountsAsync(AgentProviderId.Claude).ConfigureAwait(false);
        await Assert.That(listed.Select(static a => a.Value).ToArray()).IsEquivalentTo(["a-only", "shared", "z-only"]);
        await Assert.That(listed[0].Value).IsEqualTo("a-only");
        await Assert.That(listed[2].Value).IsEqualTo("z-only");

        byte[] refreshedBytes = Encoding.UTF8.GetBytes(BuildSyntheticValue("refreshed"));
        AccountAuthMaterial refreshed = CreateMaterial(AgentProviderId.Claude, "a-only", AccountAuthKind.ApiKey, refreshedBytes);
        bool committed = await composite.TryCommitRefreshedAsync(refreshed, "s1").ConfigureAwait(false);
        AccountAuthMaterial? secondaryAfter = await secondary.ResolveAsync(AgentProviderId.Claude, new AccountId("a-only")).ConfigureAwait(false);

        await Assert.That(committed).IsTrue();
        await Assert.That(secondaryAfter!.SecretBytes.Span.SequenceEqual(refreshedBytes)).IsTrue();
    }

    // -------------------------------------------------------------------------
    // 3. SingleFlightOAuthRefreshCoordinator
    // -------------------------------------------------------------------------

    [Test]
    public async Task SingleFlightCoordinator_Concurrent_Callers_Execute_Refresh_Once_And_Adopt_Existing()
    {
        InMemoryAccountCredentialStore store = new();
        AccountId accountId = new("oauth-slot");
        store.Set(CreateMaterial(AgentProviderId.Claude, accountId.Value, AccountAuthKind.StaticOAuthToken, Encoding.UTF8.GetBytes(BuildSyntheticValue("v1"))));

        SingleFlightOAuthRefreshCoordinator coordinator = new(store);
        int executions = 0;
        using SemaphoreSlim enteredRefresh = new(0, 1);
        using SemaphoreSlim releaseRefresh = new(0, 1);
        byte[] v2Bytes = Encoding.UTF8.GetBytes(BuildSyntheticValue("v2"));

        async Task<OAuthRefreshResult> RefreshAsync(AccountAuthMaterial? _, CancellationToken ct)
        {
            if (Interlocked.Increment(ref executions) == 1)
            {
                enteredRefresh.Release();
                await releaseRefresh.WaitAsync(ct).ConfigureAwait(false);
            }

            AccountAuthMaterial refreshed = CreateMaterial(AgentProviderId.Claude, accountId.Value, AccountAuthKind.StaticOAuthToken, v2Bytes);
            return new OAuthRefreshResult(OAuthRefreshStatus.Refreshed, refreshed);
        }

        Task<OAuthRefreshResult> firstTask = coordinator.RefreshSingleFlightAsync(AgentProviderId.Claude, accountId, RefreshAsync);
        await enteredRefresh.WaitAsync().ConfigureAwait(false);
        Task<OAuthRefreshResult> secondTask = coordinator.RefreshSingleFlightAsync(AgentProviderId.Claude, accountId, RefreshAsync);

        await Task.Delay(50).ConfigureAwait(false);
        releaseRefresh.Release();
        OAuthRefreshResult[] results = await Task.WhenAll(firstTask, secondTask).ConfigureAwait(false);

        await Assert.That(executions).IsEqualTo(1);
        await Assert.That(results.Count(static r => r.Status == OAuthRefreshStatus.Refreshed)).IsEqualTo(1);
        await Assert.That(results.Count(static r => r.Status == OAuthRefreshStatus.AdoptedExisting)).IsEqualTo(1);
        await Assert.That(results.All(r => r.Material is not null && r.Material.SecretBytes.Span.SequenceEqual(v2Bytes))).IsTrue();
        await Assert.That(results.All(static r => string.Equals(r.Material?.VersionTag, "v2", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task SingleFlightCoordinator_PreWireFailed_Is_Retryable()
    {
        InMemoryAccountCredentialStore store = new();
        AccountId accountId = new("retry-slot");
        store.Set(CreateMaterial(AgentProviderId.Claude, accountId.Value, AccountAuthKind.StaticOAuthToken, Encoding.UTF8.GetBytes(BuildSyntheticValue("v1")), versionTag: "v1"));

        SingleFlightOAuthRefreshCoordinator coordinator = new(store);
        int attempts = 0;

        OAuthRefreshResult first = await coordinator.RefreshSingleFlightAsync(
            AgentProviderId.Claude,
            accountId,
            (_, _) =>
            {
                attempts++;
                return Task.FromResult(new OAuthRefreshResult(OAuthRefreshStatus.PreWireFailed, Material: null, ErrorMessage: "transient"));
            }).ConfigureAwait(false);

        byte[] newBytes = Encoding.UTF8.GetBytes(BuildSyntheticValue("v2"));
        OAuthRefreshResult second = await coordinator.RefreshSingleFlightAsync(
            AgentProviderId.Claude,
            accountId,
            (_, _) =>
            {
                attempts++;
                AccountAuthMaterial updated = CreateMaterial(AgentProviderId.Claude, accountId.Value, AccountAuthKind.StaticOAuthToken, newBytes);
                return Task.FromResult(new OAuthRefreshResult(OAuthRefreshStatus.Refreshed, updated));
            }).ConfigureAwait(false);

        await Assert.That(attempts).IsEqualTo(2);
        await Assert.That(first.Status).IsEqualTo(OAuthRefreshStatus.PreWireFailed);
        await Assert.That(second.Status).IsEqualTo(OAuthRefreshStatus.Refreshed);
        await Assert.That(second.Material!.SecretBytes.Span.SequenceEqual(newBytes)).IsTrue();
    }

    [Test]
    public async Task SingleFlightCoordinator_OutcomeUnknown_Latches_FailClosed_Until_Reset()
    {
        InMemoryAccountCredentialStore store = new();
        AccountId accountId = new("unknown-slot");
        store.Set(CreateMaterial(AgentProviderId.Claude, accountId.Value, AccountAuthKind.StaticOAuthToken, Encoding.UTF8.GetBytes(BuildSyntheticValue("v1")), versionTag: "v1"));

        SingleFlightOAuthRefreshCoordinator coordinator = new(store);
        int calls = 0;

        OAuthRefreshResult first = await coordinator.RefreshSingleFlightAsync(
            AgentProviderId.Claude,
            accountId,
            (_, _) =>
            {
                calls++;
                return Task.FromResult(new OAuthRefreshResult(OAuthRefreshStatus.OutcomeUnknown, Material: null, ErrorMessage: "dropped"));
            }).ConfigureAwait(false);

        OAuthRefreshResult latched = await coordinator.RefreshSingleFlightAsync(
            AgentProviderId.Claude,
            accountId,
            (_, _) =>
            {
                calls++;
                return Task.FromResult(new OAuthRefreshResult(OAuthRefreshStatus.PreWireFailed, Material: null));
            }).ConfigureAwait(false);

        coordinator.ResetUnknownOutcome(AgentProviderId.Claude, accountId);

        OAuthRefreshResult afterReset = await coordinator.RefreshSingleFlightAsync(
            AgentProviderId.Claude,
            accountId,
            (_, _) =>
            {
                calls++;
                AccountAuthMaterial updated = CreateMaterial(AgentProviderId.Claude, accountId.Value, AccountAuthKind.StaticOAuthToken, Encoding.UTF8.GetBytes(BuildSyntheticValue("v2")));
                return Task.FromResult(new OAuthRefreshResult(OAuthRefreshStatus.Refreshed, updated));
            }).ConfigureAwait(false);

        await Assert.That(first.Status).IsEqualTo(OAuthRefreshStatus.OutcomeUnknown);
        await Assert.That(latched.Status).IsEqualTo(OAuthRefreshStatus.OutcomeUnknown);
        await Assert.That(afterReset.Status).IsEqualTo(OAuthRefreshStatus.Refreshed);
        await Assert.That(calls).IsEqualTo(2);
    }

    // -------------------------------------------------------------------------
    // 4. Harness Drivers
    // -------------------------------------------------------------------------

    [Test]
    public async Task ClaudeDriver_StaticOAuthToken_PreferFd_And_FileFallback_Modes()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string fakeExe = CreateFakeExecutable(tempRoot, "fake-claude");
            ClaudeHarnessDriver driver = new(fakeExe, new FakeTimeProvider(s_fixedNow));
            string token = BuildSyntheticValue("claude-tok");
            byte[] tokenBytes = Encoding.UTF8.GetBytes(token);

            AgentLaunchPlan fdPlan = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New,
                CreateMaterial(AgentProviderId.Claude, "a1", AccountAuthKind.StaticOAuthToken, tokenBytes, preferFd: true)));
            await Assert.That(fdPlan.Credentials.Count).IsEqualTo(1);
            await Assert.That(fdPlan.Credentials[0].TargetEnvVar).IsEqualTo("CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR");
            await Assert.That(fdPlan.Credentials[0].Mode).IsEqualTo(CredentialDeliveryMode.FileDescriptor);
            await Assert.That(fdPlan.Credentials[0].FallbackValueEnvVar).IsEqualTo("CLAUDE_CODE_OAUTH_TOKEN");

            AgentLaunchPlan filePlan = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New,
                CreateMaterial(AgentProviderId.Claude, "a1", AccountAuthKind.StaticOAuthToken, tokenBytes, preferFd: false)));
            string claudeConfigDir = Path.GetFullPath(Path.Combine(tempRoot, "cfg", "claude")).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string credsPath = Path.Combine(claudeConfigDir, ".credentials.json");
            string statePath = Path.Combine(claudeConfigDir, ".claude.json");

            await Assert.That(filePlan.Credentials.Count).IsEqualTo(0);
            await Assert.That(filePlan.PreLaunchFiles.ContainsKey(credsPath)).IsTrue();
            await Assert.That(filePlan.PreLaunchFiles.ContainsKey(statePath)).IsTrue();
            using JsonDocument doc = JsonDocument.Parse(filePlan.PreLaunchFiles[credsPath]);
            await Assert.That(doc.RootElement.GetProperty("claudeAiOauth").GetProperty("accessToken").GetString()).IsEqualTo(token);
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    public async Task ClaudeDriver_ApiKey_AuthFile_And_ManagedProfileDirectory_Behavior()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string fakeExe = CreateFakeExecutable(tempRoot, "fake-claude");
            ClaudeHarnessDriver driver = new(fakeExe, new FakeTimeProvider(s_fixedNow));
            byte[] keyBytes = Encoding.UTF8.GetBytes(BuildSyntheticValue("claude-key"));
            byte[] authFileBytes = Encoding.UTF8.GetBytes("""{"oauth":"synthetic"}""");
            string profileDir = Path.Combine(tempRoot, "managed-claude") + Path.DirectorySeparatorChar;
            string expectedProfileDir = Path.GetFullPath(profileDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string sessionClaudeDir = Path.GetFullPath(Path.Combine(tempRoot, "cfg", "claude")).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            AgentLaunchPlan apiKeyPlan = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New,
                CreateMaterial(AgentProviderId.Claude, "k1", AccountAuthKind.ApiKey, keyBytes)));
            await Assert.That(apiKeyPlan.Credentials.Count).IsEqualTo(1);
            await Assert.That(apiKeyPlan.Credentials[0].TargetEnvVar).IsEqualTo("CLAUDE_CODE_API_KEY_FILE_DESCRIPTOR");
            await Assert.That(apiKeyPlan.Credentials[0].Mode).IsEqualTo(CredentialDeliveryMode.FileDescriptor);
            await Assert.That(apiKeyPlan.Credentials[0].FallbackValueEnvVar).IsEqualTo("ANTHROPIC_API_KEY");

            AgentLaunchPlan authFilePlan = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New,
                CreateMaterial(AgentProviderId.Claude, "f1", AccountAuthKind.AuthFile, authFileBytes)));
            await Assert.That(authFilePlan.PreLaunchFiles[Path.Combine(sessionClaudeDir, ".credentials.json")].Span.SequenceEqual(authFileBytes)).IsTrue();
            await Assert.That(authFilePlan.PreLaunchFiles.ContainsKey(Path.Combine(sessionClaudeDir, ".claude.json"))).IsTrue();

            AgentLaunchPlan profilePlan = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New,
                CreateMaterial(AgentProviderId.Claude, "p1", AccountAuthKind.ManagedProfileDirectory, profileDirectory: profileDir)));
            await Assert.That(profilePlan.Environment["CLAUDE_CONFIG_DIR"]).IsEqualTo(expectedProfileDir);
            await Assert.That(profilePlan.PreLaunchFiles.ContainsKey(Path.Combine(sessionClaudeDir, "system-prompt.txt"))).IsTrue();
            await Assert.That(profilePlan.PreLaunchFiles.ContainsKey(Path.Combine(sessionClaudeDir, "mcp-config.json"))).IsTrue();
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    public async Task ClaudeDriver_Scrubs_AuthEnv_From_Bundle_And_Passes_AllowAccountSwitch_Only_On_Resume()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string fakeExe = CreateFakeExecutable(tempRoot, "fake-claude");
            ClaudeHarnessDriver driver = new(fakeExe, new FakeTimeProvider(s_fixedNow));
            MaterializedBundle bundle = new(
                RootDirectory: tempRoot,
                PluginDirectory: null,
                SkillBinDirectory: null,
                AgentsFilePath: null,
                McpConfigPath: null,
                ExtraEnvironment: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ANTHROPIC_API_KEY"] = BuildSyntheticValue("scrub1"),
                    ["ANTHROPIC_AUTH_TOKEN"] = BuildSyntheticValue("scrub2"),
                    ["SAFE_FLAG"] = "kept",
                });

            AgentLaunchPlan newPlan = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New, bundle: bundle, allowAccountSwitchOnResume: true));
            await Assert.That(newPlan.Environment.ContainsKey("ANTHROPIC_API_KEY")).IsFalse();
            await Assert.That(newPlan.Environment.ContainsKey("ANTHROPIC_AUTH_TOKEN")).IsFalse();
            await Assert.That(newPlan.Environment["SAFE_FLAG"]).IsEqualTo("kept");
            await Assert.That(newPlan.Arguments.Contains("--allow-account-switch", StringComparer.Ordinal)).IsFalse();

            AgentLaunchPlan resumeNoSwitch = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.Resume, allowAccountSwitchOnResume: false));
            await Assert.That(resumeNoSwitch.Arguments.Contains("--allow-account-switch", StringComparer.Ordinal)).IsFalse();

            AgentLaunchPlan resumeWithSwitch = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.Resume, allowAccountSwitchOnResume: true));
            await Assert.That(resumeWithSwitch.Arguments.Contains("--allow-account-switch", StringComparer.Ordinal)).IsTrue();
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    public async Task AntigravityDriver_Capabilities_And_Launch_Arguments()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string fakeExe = CreateFakeExecutable(tempRoot, "fake-agy");
            AntigravityHarnessDriver driver = new(fakeExe, new FakeTimeProvider(s_fixedNow));

            await Assert.That(driver.StaticCapabilities.SupportsConcurrentOAuthAccounts).IsTrue();

            AgentLaunchPlan plan = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New));
            string expectedHome = Path.GetFullPath(Path.Combine(tempRoot, "cfg", "home"));
            string expectedGeminiDir = Path.Combine(expectedHome, ".gemini");
            await Assert.That(plan.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"]).IsEqualTo("1");
            await Assert.That(plan.Environment["HOME"]).IsEqualTo(expectedHome);
            await Assert.That(plan.Arguments.ToArray()).IsEquivalentTo(
            [
                "acp",
                "--stdio",
                "--disable-telemetry",
                "--app-data-dir",
                "antigravity-cli",
                "--gemini-dir",
                expectedGeminiDir,
            ]);
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    public async Task AntigravityDriver_ApiKey_Adc_AuthFile_And_ManagedProfileDirectory_Behavior()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string fakeExe = CreateFakeExecutable(tempRoot, "fake-agy");
            AntigravityHarnessDriver driver = new(fakeExe, new FakeTimeProvider(s_fixedNow));
            byte[] keyBytes = Encoding.UTF8.GetBytes(BuildSyntheticValue("agy-key"));
            byte[] tokenBytes = Encoding.UTF8.GetBytes(BuildSyntheticValue("agy-tok"));
            string profileDir = Path.Combine(tempRoot, "managed-agy") + Path.DirectorySeparatorChar;
            string expectedProfileDir = Path.GetFullPath(profileDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Dictionary<string, string> adcExtra = new(StringComparer.Ordinal) { ["GOOGLE_CLOUD_PROJECT"] = "proj-synthetic" };

            AgentLaunchPlan apiKeyPlan = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New,
                CreateMaterial(AgentProviderId.Antigravity, "k1", AccountAuthKind.ApiKey, keyBytes)));
            await Assert.That(apiKeyPlan.Credentials.Count).IsEqualTo(1);
            await Assert.That(apiKeyPlan.Credentials[0].TargetEnvVar).IsEqualTo("GEMINI_API_KEY");

            AgentLaunchPlan adcPlan = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New,
                CreateMaterial(AgentProviderId.Antigravity, "adc", AccountAuthKind.ApplicationDefaultCredentials, extraEnv: adcExtra)));
            await Assert.That(adcPlan.Environment["AGY_ADC_AUTH"]).IsEqualTo("true");
            await Assert.That(adcPlan.Environment["GOOGLE_CLOUD_PROJECT"]).IsEqualTo("proj-synthetic");

            AgentLaunchPlan authFilePlan = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New,
                CreateMaterial(AgentProviderId.Antigravity, "f1", AccountAuthKind.AuthFile, tokenBytes)));
            string expectedTokenPath = Path.Combine(tempRoot, "cfg", "home", ".gemini", "antigravity-cli", "antigravity-oauth-token");
            await Assert.That(authFilePlan.PreLaunchFiles[expectedTokenPath].Span.SequenceEqual(tokenBytes)).IsTrue();

            AgentLaunchPlan profilePlan = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New,
                CreateMaterial(AgentProviderId.Antigravity, "p1", AccountAuthKind.ManagedProfileDirectory, profileDirectory: profileDir)));
            await Assert.That(profilePlan.Environment["HOME"]).IsEqualTo(expectedProfileDir);
            await Assert.That(profilePlan.PreLaunchFiles.ContainsKey(Path.Combine(expectedProfileDir, ".gemini", "config", "mcp_config.json"))).IsTrue();
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    public async Task GrokDriver_ApiKey_AuthFile_And_ManagedProfileDirectory_Behavior()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string fakeExe = CreateFakeExecutable(tempRoot, "fake-grok");
            GrokHarnessDriver driver = new(fakeExe, new FakeTimeProvider(s_fixedNow));
            byte[] keyBytes = Encoding.UTF8.GetBytes(BuildSyntheticValue("grok-key"));
            byte[] authBytes = Encoding.UTF8.GetBytes("""{"session":"synthetic"}""");
            string profileDir = Path.Combine(tempRoot, "managed-grok") + Path.DirectorySeparatorChar;
            string expectedProfileDir = Path.GetFullPath(profileDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string isolatedHome = Path.Combine(tempRoot, "cfg", "home");
            string grokHome = Path.Combine(tempRoot, "cfg", "grok-home");

            AgentLaunchPlan apiKeyPlan = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New,
                CreateMaterial(AgentProviderId.Grok, "k1", AccountAuthKind.ApiKey, keyBytes)));
            await Assert.That(apiKeyPlan.Credentials.Count).IsEqualTo(1);
            await Assert.That(apiKeyPlan.Credentials[0].TargetEnvVar).IsEqualTo("XAI_API_KEY");

            AgentLaunchPlan authFilePlan = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New,
                CreateMaterial(AgentProviderId.Grok, "f1", AccountAuthKind.AuthFile, authBytes)));
            await Assert.That(authFilePlan.PreLaunchFiles[Path.Combine(grokHome, "auth.json")].Span.SequenceEqual(authBytes)).IsTrue();

            AgentLaunchPlan profilePlan = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New,
                CreateMaterial(AgentProviderId.Grok, "p1", AccountAuthKind.ManagedProfileDirectory, profileDirectory: profileDir)));
            await Assert.That(profilePlan.Environment["GROK_HOME"]).IsEqualTo(expectedProfileDir);
            await Assert.That(profilePlan.Environment["HOME"]).IsEqualTo(isolatedHome);
            await Assert.That(profilePlan.Arguments.Contains("--no-leader", StringComparer.Ordinal)).IsTrue();
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    [Test]
    public async Task GrokDriver_ExternalTokenCommand_Escapes_Toml_Special_Characters()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string fakeExe = CreateFakeExecutable(tempRoot, "fake-grok");
            GrokHarnessDriver driver = new(fakeExe, new FakeTimeProvider(s_fixedNow));
            const string command = "C:\\tools\\tok.exe --arg=\"val\"\nnext";
            AccountAuthMaterial auth = new()
            {
                Provider = AgentProviderId.Grok,
                AccountId = new AccountId("cmd-slot"),
                Kind = AccountAuthKind.ExternalTokenCommand,
                AuthCommand = command,
            };

            AgentLaunchPlan plan = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New, auth));
            string configPath = Path.Combine(tempRoot, "cfg", "grok-home", "config.toml");
            string toml = Encoding.UTF8.GetString(plan.PreLaunchFiles[configPath].Span);

            await Assert.That(toml).IsEqualTo("[auth]\nauth_provider_command = \"C:\\\\tools\\\\tok.exe --arg=\\\"val\\\"\\nnext\"\n");
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    // -------------------------------------------------------------------------
    // 5. CLI Probes via FakeProcessHost
    // -------------------------------------------------------------------------

    [Test]
    public async Task ClaudeAuthStatusProbe_Parses_Valid_Json_And_Handles_Malformed_Or_NonZero()
    {
        FakeProcessHost host = new(new FakeTimeProvider(s_fixedNow));
        ClaudeAuthStatusProbe probe = new(host, executablePath: "claude", timeProvider: new FakeTimeProvider(s_fixedNow));

        host.EnqueueScript(new FakeProcessSessionScript
        {
            InitialStdoutLines = [FakeProcessSessionScript.Utf8("""{"loggedIn":true,"authMethod":"oauth","loginExpiresAt":"2027-01-15T08:30:00Z"}""")],
            ExitCode = 0,
        });
        host.EnqueueScript(new FakeProcessSessionScript
        {
            InitialStdoutLines = [FakeProcessSessionScript.Utf8("{not-json")],
            ExitCode = 0,
        });
        host.EnqueueScript(new FakeProcessSessionScript
        {
            InitialStdoutLines = [FakeProcessSessionScript.Utf8("""{"loggedIn":true}""")],
            ExitCode = 1,
        });

        AccountAuthStatus valid = await probe.ProbeAuthStatusAsync(AgentProviderId.Claude, new AccountId("a1")).ConfigureAwait(false);
        AccountAuthStatus malformed = await probe.ProbeAuthStatusAsync(AgentProviderId.Claude, new AccountId("a2")).ConfigureAwait(false);
        AccountAuthStatus nonZero = await probe.ProbeAuthStatusAsync(AgentProviderId.Claude, new AccountId("a3")).ConfigureAwait(false);

        await Assert.That(valid.LoggedIn).IsTrue();
        await Assert.That(valid.AuthMethod).IsEqualTo("oauth");
        await Assert.That(valid.ExpiresAtUtc).IsEqualTo(new DateTimeOffset(2027, 1, 15, 8, 30, 0, TimeSpan.Zero));
        await Assert.That(malformed.LoggedIn).IsFalse();
        await Assert.That(nonZero.LoggedIn).IsFalse();
    }

    [Test]
    public async Task AntigravityUsageQuotaProbe_Maps_Buckets_To_Quota_Status_Utilization_And_Reset()
    {
        FakeProcessHost host = new(new FakeTimeProvider(s_fixedNow));
        AntigravityUsageQuotaProbe probe = new(host, executablePath: "agy", timeProvider: new FakeTimeProvider(s_fixedNow));

        const string json =
            """
            {
              "models": [
                {
                  "name": "m1",
                  "buckets": [
                    { "window": "hourly", "remainingFraction": 0.75, "resetTime": "2026-12-24T13:00:00Z" },
                    { "bucketId": "daily", "remainingFraction": 0.15, "resetTime": "2026-12-25T00:00:00Z" },
                    { "window": "weekly", "remainingFraction": 0.0, "resetTime": "2026-12-31T00:00:00Z" }
                  ]
                }
              ]
            }
            """;

        host.EnqueueScript(new FakeProcessSessionScript
        {
            InitialStdoutLines = [FakeProcessSessionScript.Utf8(json)],
            ExitCode = 0,
        });

        IReadOnlyList<QuotaObservedEvent> events = await probe
            .ProbeQuotaAsync(AgentProviderId.Antigravity, new AccountId("agy1"))
            .ConfigureAwait(false);

        await Assert.That(events.Count).IsEqualTo(3);
        await Assert.That(events[0].Status).IsEqualTo("allowed");
        await Assert.That(events[0].LimitingWindow).IsEqualTo("hourly");
        await Assert.That(events[0].Utilization).IsEqualTo(0.25);
        await Assert.That(events[0].ResetsAtUtc).IsEqualTo(new DateTimeOffset(2026, 12, 24, 13, 0, 0, TimeSpan.Zero));

        await Assert.That(events[1].Status).IsEqualTo("warning");
        await Assert.That(events[1].LimitingWindow).IsEqualTo("daily");
        await Assert.That(events[1].Utilization).IsEqualTo(0.85);

        await Assert.That(events[2].Status).IsEqualTo("rejected");
        await Assert.That(events[2].LimitingWindow).IsEqualTo("weekly");
        await Assert.That(events[2].Utilization).IsEqualTo(1.0);
    }

    [Test]
    public async Task GrokUsageQuotaProbe_Parses_Windows_Json_And_Returns_Empty_On_Invalid_Or_Empty()
    {
        FakeProcessHost host = new(new FakeTimeProvider(s_fixedNow));
        GrokUsageQuotaProbe probe = new(host, executablePath: "grok", timeProvider: new FakeTimeProvider(s_fixedNow));

        host.EnqueueScript(new FakeProcessSessionScript
        {
            InitialStdoutLines = [FakeProcessSessionScript.Utf8("""{"windows":[{"window":"5h","remainingFraction":0.6,"resetsAt":"2026-12-24T17:00:00Z"},{"name":"7d","usedPercentage":90}]}""")],
            ExitCode = 0,
        });
        host.EnqueueScript(new FakeProcessSessionScript
        {
            InitialStdoutLines = [FakeProcessSessionScript.Utf8("not-json-at-all")],
            ExitCode = 0,
        });
        host.EnqueueScript(new FakeProcessSessionScript
        {
            InitialStdoutLines = [],
            ExitCode = 0,
        });

        IReadOnlyList<QuotaObservedEvent> parsed = await probe.ProbeQuotaAsync(AgentProviderId.Grok, new AccountId("g1")).ConfigureAwait(false);
        IReadOnlyList<QuotaObservedEvent> invalid = await probe.ProbeQuotaAsync(AgentProviderId.Grok, new AccountId("g2")).ConfigureAwait(false);
        IReadOnlyList<QuotaObservedEvent> empty = await probe.ProbeQuotaAsync(AgentProviderId.Grok, new AccountId("g3")).ConfigureAwait(false);

        await Assert.That(parsed.Count).IsEqualTo(2);
        await Assert.That(parsed[0].LimitingWindow).IsEqualTo("5h");
        await Assert.That(parsed[0].Status).IsEqualTo("allowed");
        await Assert.That(parsed[0].Utilization).IsEqualTo(0.4);
        await Assert.That(parsed[0].ResetsAtUtc).IsEqualTo(new DateTimeOffset(2026, 12, 24, 17, 0, 0, TimeSpan.Zero));
        await Assert.That(parsed[1].LimitingWindow).IsEqualTo("7d");
        await Assert.That(parsed[1].Status).IsEqualTo("warning");
        await Assert.That(Math.Abs((parsed[1].Utilization ?? 0.0) - 0.9)).IsLessThan(1e-9);
        await Assert.That(invalid.Count).IsEqualTo(0);
        await Assert.That(empty.Count).IsEqualTo(0);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static string BuildSyntheticValue(string label) =>
        $"synthetic-{label}-{Guid.NewGuid():N}";

    private static AccountAuthMaterial CreateMaterial(
        AgentProviderId provider,
        string accountId,
        AccountAuthKind kind,
        ReadOnlyMemory<byte> secretBytes = default,
        string? profileDirectory = null,
        IReadOnlyDictionary<string, string>? extraEnv = null,
        bool preferFd = true,
        string? versionTag = null) =>
        new()
        {
            Provider = provider,
            AccountId = new AccountId(accountId),
            Kind = kind,
            SecretBytes = secretBytes,
            ProfileDirectory = profileDirectory,
            ExtraEnvironment = extraEnv,
            PreferFileDescriptor = preferFd,
            VersionTag = versionTag,
        };

    private static HarnessStartSpec BuildStartSpec(
        string tempRoot,
        StartMode mode,
        AccountAuthMaterial? auth = null,
        MaterializedBundle? bundle = null,
        bool allowAccountSwitchOnResume = false)
    {
        string workDir = Path.Combine(tempRoot, "work");
        string cfgDir = Path.Combine(tempRoot, "cfg");
        string tmpDir = Path.Combine(tempRoot, "tmp");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(cfgDir);
        Directory.CreateDirectory(tmpDir);

        return new HarnessStartSpec
        {
            SessionId = new SessionId("driver-test-session"),
            VendorSessionId = "vendor-session-1",
            SourceVendorSessionId = mode == StartMode.Fork ? "vendor-source-1" : null,
            Mode = mode,
            AgentEpoch = 1,
            WorkingDirectory = workDir,
            ConfigDirectory = cfgDir,
            TempDirectory = tmpDir,
            SystemPromptSnapshot = "synthetic system prompt",
            AccountAuth = auth,
            Bundle = bundle,
            AllowAccountSwitchOnResume = allowAccountSwitchOnResume,
        };
    }

    private static string CreateFakeExecutable(string tempRoot, string name)
    {
        string path = Path.Combine(tempRoot, name);
        File.WriteAllText(path, "#!/bin/sh\nexit 0\n", Encoding.UTF8);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    private static (string WorkDir, string TmpDir) PrepareWorkAndTempDirs(string tempRoot)
    {
        string workDir = Path.Combine(tempRoot, "work");
        string tmpDir = Path.Combine(tempRoot, "tmp");
        Directory.CreateDirectory(workDir);
        Directory.CreateDirectory(tmpDir);
        return (workDir, tmpDir);
    }

    private static AgentLaunchPlan BuildShellLaunchPlan(
        string workDir,
        string tmpDir,
        string script,
        IReadOnlyList<CredentialBinding> credentials) =>
        new()
        {
            ExecutablePath = "/bin/sh",
            Arguments = ["-c", script],
            WorkingDirectory = workDir,
            Environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PATH"] = "/usr/local/bin:/usr/bin:/bin",
                ["TMPDIR"] = tmpDir,
            },
            Credentials = credentials,
        };

    private static async Task<Dictionary<string, string>> RunShellPlanAsync(
        string workDir,
        string tmpDir,
        string script,
        IReadOnlyList<CredentialBinding> credentials)
    {
        LocalProcessHost host = new(new FakeTimeProvider(s_fixedNow));
        AgentLaunchPlan plan = BuildShellLaunchPlan(workDir, tmpDir, script, credentials);
        ProcessLaunchRequest request = new(new SessionId("cred-delivery-test"), AgentEpoch: 1, plan);
        Dictionary<string, string> output = new(StringComparer.Ordinal);

        IProcessHandle handle = await host.LaunchAsync(request).ConfigureAwait(false);
        await using (handle.ConfigureAwait(false))
        {
            await foreach (TimestampedLine line in handle.ReadLinesAsync(afterLine: 0).ConfigureAwait(false))
            {
                string text = Encoding.UTF8.GetString(line.Payload.Span);
                int eq = text.IndexOf('=', StringComparison.Ordinal);
                if (eq > 0)
                {
                    output[text[..eq]] = text[(eq + 1)..];
                }
            }

            ProcessExitInfo exit = await handle.WaitForExitAsync().ConfigureAwait(false);
            await Assert.That(exit.ExitCode).IsEqualTo(0);
        }

        return output;
    }

    [Test]
    public async Task AntigravityDriver_FileIsolated_Legacy_And_Unified_OAuth_Never_Calls_Security()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string fakeBin = Path.Combine(tempRoot, "bin");
            Directory.CreateDirectory(fakeBin);
            string sentinel = Path.Combine(tempRoot, "security-called.marker");
            if (!OperatingSystem.IsWindows())
            {
                string fakeSecurity = Path.Combine(fakeBin, "security");
                await File.WriteAllTextAsync(fakeSecurity, $"#!/bin/sh\necho called > '{sentinel}'\nexit 99\n").ConfigureAwait(false);
                File.SetUnixFileMode(fakeSecurity, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            AntigravityHarnessDriver driver = new(CreateFakeExecutable(tempRoot, "fake-agy"), new FakeTimeProvider(s_fixedNow));
            byte[] legacyBytes = Encoding.UTF8.GetBytes("""{"auth_method":"oauth","token":{"refresh_token":"r1"}}""");
            byte[] unifiedBytes = Encoding.UTF8.GetBytes("""{"unified":true,"custom_extra":"keep","token":{"refresh_token":"r2"}}""");
            string cfgA = Path.Combine(tempRoot, "cfg-a");
            string cfgB = Path.Combine(tempRoot, "cfg-b");
            Dictionary<string, string> envWithShim = new(StringComparer.Ordinal) { ["PATH"] = fakeBin };

            AgentLaunchPlan planA = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New,
                CreateMaterial(AgentProviderId.Antigravity, "acct-a", AccountAuthKind.AuthFile, legacyBytes, extraEnv: envWithShim)) with
            { ConfigDirectory = cfgA });
            AgentLaunchPlan planB = driver.PlanLaunch(BuildStartSpec(tempRoot, StartMode.New,
                CreateMaterial(AgentProviderId.Antigravity, "acct-b", AccountAuthKind.AuthFile, unifiedBytes, extraEnv: envWithShim)) with
            { ConfigDirectory = cfgB });

            string homeA = Path.GetFullPath(Path.Combine(cfgA, "home"));
            string homeB = Path.GetFullPath(Path.Combine(cfgB, "home"));
            await Assert.That(planA.Environment["HOME"]).IsNotEqualTo(planB.Environment["HOME"]);
            await Assert.That(planA.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"]).IsEqualTo("1");
            await Assert.That(planB.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"]).IsEqualTo("1");
            await Assert.That(Path.IsPathRooted(planA.Arguments[^1])).IsTrue();
            await Assert.That(Path.IsPathRooted(planB.Arguments[^1])).IsTrue();

            string legacyPathA = Path.Combine(homeA, ".gemini", "antigravity-cli", "antigravity-oauth-token");
            string unifiedPathA = Path.Combine(homeA, ".gemini", "antigravity-cli", "antigravity-oauth-token-unified");
            await Assert.That(planA.PreLaunchFiles[legacyPathA].Span.SequenceEqual(legacyBytes)).IsTrue();
            await Assert.That(planA.PreLaunchFiles.ContainsKey(unifiedPathA)).IsFalse();

            string legacyPathB = Path.Combine(homeB, ".gemini", "antigravity-cli", "antigravity-oauth-token");
            string unifiedPathB = Path.Combine(homeB, ".gemini", "antigravity-cli", "antigravity-oauth-token-unified");
            string markerPathB = Path.Combine(homeB, ".gemini", "antigravity-unified-session");
            await Assert.That(planB.PreLaunchFiles[legacyPathB].Span.SequenceEqual(unifiedBytes)).IsTrue();
            await Assert.That(planB.PreLaunchFiles[unifiedPathB].Span.SequenceEqual(unifiedBytes)).IsTrue();
            await Assert.That(planB.PreLaunchFiles[markerPathB].Length).IsEqualTo(0);

            await AssertUnixFileModesAndRefreshReadBackAsync(planB, cfgB, unifiedBytes, unifiedPathB, markerPathB, sentinel)
                .ConfigureAwait(false);
        }
        finally
        {
            DeleteDirectoryQuietly(tempRoot);
        }
    }

    private static async Task AssertUnixFileModesAndRefreshReadBackAsync(
        AgentLaunchPlan planB,
        string cfgB,
        byte[] unifiedBytes,
        string unifiedPathB,
        string markerPathB,
        string sentinel)
    {
        if (!OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(planB.ExecutablePath, "#!/bin/sh\nexit 0\n").ConfigureAwait(false);
            File.SetUnixFileMode(planB.ExecutablePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            LocalProcessHost host = new(new FakeTimeProvider(s_fixedNow));
            IProcessHandle handle = await host
                .LaunchAsync(new ProcessLaunchRequest(new SessionId("agy-mode-check"), 1, planB))
                .ConfigureAwait(false);
            await using (handle.ConfigureAwait(false))
            {
                _ = await handle.WaitForExitAsync().ConfigureAwait(false);
            }

            UnixFileMode tokenMode = File.GetUnixFileMode(unifiedPathB);
            UnixFileMode markerMode = File.GetUnixFileMode(markerPathB);
            await Assert.That(tokenMode).IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            await Assert.That(markerMode).IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        await Assert.That(File.Exists(sentinel)).IsFalse();

        byte[] rotatedBytes = Encoding.UTF8.GetBytes("""{"unified":true,"custom_extra":"keep","token":{"refresh_token":"r3"}}""");
        Directory.CreateDirectory(Path.GetDirectoryName(unifiedPathB)!);
        await File.WriteAllBytesAsync(unifiedPathB, rotatedBytes).ConfigureAwait(false);
        await File.WriteAllBytesAsync(markerPathB, []).ConfigureAwait(false);
        AccountAuthMaterial launched = CreateMaterial(AgentProviderId.Antigravity, "acct-b", AccountAuthKind.AuthFile, unifiedBytes);
        byte[]? readBack = AntigravityHarnessDriver.TryReadRefreshedAuthFile(cfgB, launched);
        await Assert.That(readBack is not null && readBack.AsSpan().SequenceEqual(rotatedBytes)).IsTrue();
    }

    [Test]
    public async Task AntigravityUsageQuotaProbe_Stages_AuthFile_And_Parses_Agy163_Groups_Schema()
    {
        FakeProcessHost host = new(new FakeTimeProvider(s_fixedNow));
        InMemoryAccountCredentialStore store = new();
        byte[] unifiedToken = Encoding.UTF8.GetBytes("""{"unified":true,"token":{"refresh_token":"probe-r1"}}""");
        store.Set(CreateMaterial(AgentProviderId.Antigravity, "agy-groups", AccountAuthKind.AuthFile, unifiedToken));
        AntigravityUsageQuotaProbe probe = new(host, store, executablePath: "agy", timeProvider: new FakeTimeProvider(s_fixedNow));

        const string agy163Json =
            """
            {
              "status": "SUCCESS",
              "command": {
                "name": "usage",
                "data": {
                  "groups": [
                    {
                      "name": "Gemini Models",
                      "buckets": [
                        { "id": "weekly", "window": "weekly", "remaining_fraction": 0.70, "reset_time": "2026-12-29T21:46:18Z" },
                        { "id": "five_hour", "window": "five_hour", "remaining_fraction": 0.15, "reset_time": "2026-12-25T04:23:27Z" }
                      ]
                    },
                    {
                      "name": "Claude and GPT models",
                      "buckets": [
                        { "id": "weekly", "name": "Weekly Limit Remaining", "remaining_fraction": 0.0, "reset_time": "2026-12-25T17:06:23Z" }
                      ]
                    }
                  ]
                }
              }
            }
            """;

        host.EnqueueScript(new FakeProcessSessionScript
        {
            InitialStdoutLines = [FakeProcessSessionScript.Utf8(agy163Json)],
            ExitCode = 0,
        });

        IReadOnlyList<QuotaObservedEvent> events = await probe
            .ProbeQuotaAsync(AgentProviderId.Antigravity, new AccountId("agy-groups"))
            .ConfigureAwait(false);

        AgentLaunchPlan plan = host.LaunchRequests[0].Plan;
        string home = plan.Environment["HOME"];
        await Assert.That(plan.Environment["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"]).IsEqualTo("1");
        await Assert.That(plan.PreLaunchFiles.ContainsKey(Path.Combine(home, ".gemini", "antigravity-cli", "antigravity-oauth-token"))).IsTrue();
        await Assert.That(plan.PreLaunchFiles.ContainsKey(Path.Combine(home, ".gemini", "antigravity-cli", "antigravity-oauth-token-unified"))).IsTrue();
        await Assert.That(plan.PreLaunchFiles.ContainsKey(Path.Combine(home, ".gemini", "antigravity-unified-session"))).IsTrue();

        await Assert.That(events.Count).IsEqualTo(3);
        await Assert.That(events[0].LimitingWindow).IsEqualTo("Gemini Models:weekly");
        await Assert.That(events[0].Status).IsEqualTo("allowed");
        await Assert.That(events[1].LimitingWindow).IsEqualTo("Gemini Models:five_hour");
        await Assert.That(events[1].Status).IsEqualTo("warning");
        await Assert.That(events[2].LimitingWindow).IsEqualTo("Claude and GPT models:weekly");
        await Assert.That(events[2].Status).IsEqualTo("rejected");
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-m55-{Guid.NewGuid():N}");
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }
}

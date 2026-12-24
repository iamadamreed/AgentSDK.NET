using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Diagnostics;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Abstractions.Resilience;
using AgentSdk.Abstractions.Security;
using AgentSdk.Abstractions.Sessions;
using AgentSdk.Capabilities.Agents;
using AgentSdk.Capabilities.Materialization;
using AgentSdk.Capabilities.Mcp;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Harness.Claude;
using AgentSdk.Hosting.Processes.Resilience;
using AgentSdk.Hosting.Processes.Testing;
using AgentSdk.Mcp;
using AgentSdk.Session.Permissions;
using AgentSdk.Session.Runtime;
using AgentSdk.Session.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class SessionResilienceAndSecurityTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 24, 4, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task PermissionPolicy_Blocks_Default_Protected_Paths_And_Case_Variants()
    {
        string workspace = CreateTempDirectory("perm-prot");
        try
        {
            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec { Allowed = [ToolCapability.FileRead, ToolCapability.FileWrite] },
                workspace);

            string[] protectedFiles =
            [
                ".git/config",
                ".claude/settings.json",
                ".gemini/settings.json",
                ".vscode/tasks.json",
            ];

            foreach (string path in protectedFiles)
            {
                string json = JsonSerializer.Serialize(new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = path });
                ToolPermissionDecision decision = await policy
                    .EvaluateAsync(new ToolPermissionRequest("r1", "Read", CanonicalToolKind.FileRead, json))
                    .ConfigureAwait(false);
                await Assert.That(decision.Allowed).IsFalse();
            }

            if (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
            {
                ToolPermissionDecision caseVariant = await policy
                    .EvaluateAsync(new ToolPermissionRequest("r2", "Read", CanonicalToolKind.FileRead, """{"path":".GIT/config"}"""))
                    .ConfigureAwait(false);
                await Assert.That(caseVariant.Allowed).IsFalse();
            }
        }
        finally
        {
            DeleteDirectorySafe(workspace);
        }
    }

    [Test]
    public async Task PermissionPolicy_Blocks_Symlink_Escaping_Workspace()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        string root = CreateTempDirectory("perm-sym");
        try
        {
            string workspace = Path.Combine(root, "ws");
            string outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(workspace);
            Directory.CreateDirectory(outside);
            string secretFile = Path.Combine(outside, "target.txt");
            await File.WriteAllTextAsync(secretFile, "outside-data", Encoding.UTF8).ConfigureAwait(false);

            string linkPath = Path.Combine(workspace, "escape-link.txt");
            File.CreateSymbolicLink(linkPath, secretFile);

            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec { Allowed = [ToolCapability.FileRead, ToolCapability.FileWrite] },
                workspace);

            ToolPermissionDecision decision = await policy
                .EvaluateAsync(new ToolPermissionRequest("r1", "Read", CanonicalToolKind.FileRead, """{"file_path":"escape-link.txt"}"""))
                .ConfigureAwait(false);

            await Assert.That(decision.Allowed).IsFalse();
            await Assert.That(decision.Reason).Contains("escapes working directory", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            DeleteDirectorySafe(root);
        }
    }

    [Test]
    public async Task PermissionPolicy_Extracts_Notebook_OldNew_Paths_And_Fails_Closed_On_Empty_Write()
    {
        string workspace = CreateTempDirectory("perm-fields");
        try
        {
            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec { Allowed = [ToolCapability.FileWrite] },
                workspace);

            ToolPermissionDecision emptyWrite = await policy
                .EvaluateAsync(new ToolPermissionRequest("r1", "Write", CanonicalToolKind.FileWrite, "{}"))
                .ConfigureAwait(false);
            await Assert.That(emptyWrite.Allowed).IsFalse();

            ToolPermissionDecision notebookEscape = await policy
                .EvaluateAsync(new ToolPermissionRequest("r2", "NotebookEdit", CanonicalToolKind.FileWrite, """{"notebook_path":"../outside.ipynb"}"""))
                .ConfigureAwait(false);
            await Assert.That(notebookEscape.Allowed).IsFalse();

            ToolPermissionDecision oldPathProtected = await policy
                .EvaluateAsync(new ToolPermissionRequest("r3", "Move", CanonicalToolKind.FileWrite, """{"old_path":".git/HEAD","new_path":"safe.txt"}"""))
                .ConfigureAwait(false);
            await Assert.That(oldPathProtected.Allowed).IsFalse();

            ToolPermissionDecision newPathEscape = await policy
                .EvaluateAsync(new ToolPermissionRequest("r4", "Move", CanonicalToolKind.FileWrite, """{"old_path":"safe.txt","new_path":"../evil.txt"}"""))
                .ConfigureAwait(false);
            await Assert.That(newPathEscape.Allowed).IsFalse();
        }
        finally
        {
            DeleteDirectorySafe(workspace);
        }
    }

    [Test]
    public async Task PermissionPolicy_Blocks_WebFetch_Ssrf_Targets_And_Allows_Public_Https()
    {
        string workspace = CreateTempDirectory("perm-ssrf");
        try
        {
            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec { Allowed = [ToolCapability.WebFetch] },
                workspace);

            string[] blockedUrls =
            [
                "http://169.254.169.254/latest/meta-data",
                "http://[::ffff:169.254.169.254]/",
                "http://127.0.0.1:8080",
                $"http://{new System.Net.IPAddress([10, 0, 0, 5])}",
                "file:///etc/passwd",
            ];

            foreach (string url in blockedUrls)
            {
                string json = JsonSerializer.Serialize(new Dictionary<string, string>(StringComparer.Ordinal) { ["url"] = url });
                ToolPermissionDecision decision = await policy
                    .EvaluateAsync(new ToolPermissionRequest("r1", "WebFetch", CanonicalToolKind.WebFetch, json))
                    .ConfigureAwait(false);
                await Assert.That(decision.Allowed).IsFalse();
            }

            ToolPermissionDecision allowed = await policy
                .EvaluateAsync(new ToolPermissionRequest("r2", "WebFetch", CanonicalToolKind.WebFetch, """{"url":"https://example.com/docs"}"""))
                .ConfigureAwait(false);
            await Assert.That(allowed.Allowed).IsTrue();
        }
        finally
        {
            DeleteDirectorySafe(workspace);
        }
    }

    [Test]
    public async Task PermissionPolicy_Blocks_Shell_Bypasses_Under_ReadOnlyWorkspace()
    {
        string workspace = CreateTempDirectory("perm-shell");
        try
        {
            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec { Allowed = [ToolCapability.ShellExec], ReadOnlyWorkspace = true },
                workspace);

            string[] bypasses =
            [
                """{"command":"bash -c \"rm -rf /tmp/x\""}""",
                """{"command":"/bin/rm foo"}""",
                """{"command":"echo hi & id"}""",
                """{"command":"echo hi > out.txt"}""",
            ];

            foreach (string inputJson in bypasses)
            {
                ToolPermissionDecision decision = await policy
                    .EvaluateAsync(new ToolPermissionRequest("r1", "Bash", CanonicalToolKind.ShellExec, inputJson))
                    .ConfigureAwait(false);
                await Assert.That(decision.Allowed).IsFalse();
            }
        }
        finally
        {
            DeleteDirectorySafe(workspace);
        }
    }

    [Test]
    public async Task SkillMaterializer_Rejects_Mismatched_Sha256_Size_And_Reserved_Binaries()
    {
        string root = CreateTempDirectory("skill-sec");
        try
        {
            string skillsDir = Path.Combine(root, "skills");
            string configDir = Path.Combine(root, "config");
            byte[] content = Encoding.UTF8.GetBytes("echo ok\n");
            string validSha = Convert.ToHexStringLower(SHA256.HashData(content));

            SkillPackage badSha = CreateSkillWithFile("bad-sha", "references/a.md", content, new string('0', 64), content.Length);
            await Assert.That(() => SkillMaterializer.Materialize(badSha, skillsDir, configDir))
                .Throws<InvalidOperationException>();

            SkillPackage badSize = CreateSkillWithFile("bad-size", "references/a.md", content, validSha, content.Length + 1);
            await Assert.That(() => SkillMaterializer.Materialize(badSize, skillsDir, configDir))
                .Throws<InvalidOperationException>();

            foreach (string reserved in new[] { "git", "sh", "bash" })
            {
                SkillPackage reservedBin = CreateSkillWithFile($"res-{reserved}", $"bin/{reserved}", content, validSha, content.Length, isExec: true);
                await Assert.That(() => SkillMaterializer.Materialize(reservedBin, skillsDir, configDir))
                    .Throws<InvalidOperationException>();
            }
        }
        finally
        {
            DeleteDirectorySafe(root);
        }
    }

    [Test]
    public async Task BundleMaterializer_Requires_Gateway_For_Credentials_And_Rejects_Dot_Names()
    {
        string root = CreateTempDirectory("bundle-sec");
        try
        {
            BundleMaterializer materializer = new();
            AgentPackage rootAgent = CreateAgent("coordinator");
            StreamableHttpMcpServer credServer = new()
            {
                Name = "secure-mcp",
                Endpoint = new Uri("https://mcp.example.com/v1"),
                Credentials = [new CredentialRef("vault/token", "Authorization")],
            };

            await Assert.That(() => materializer.MaterializeAsync(new BundleMaterializationRequest
            {
                Provider = AgentProviderId.Claude,
                Agent = rootAgent,
                McpServers = [credServer],
                GatewayEndpoints = new Dictionary<string, Uri>(StringComparer.Ordinal),
                ConfigDirectory = Path.Combine(root, "cfg-cred"),
            })).Throws<InvalidOperationException>();

            await Assert.That(() => materializer.MaterializeAsync(new BundleMaterializationRequest
            {
                Provider = AgentProviderId.Grok,
                Agent = rootAgent,
                Subagents = [CreateAgent(".")],
                ConfigDirectory = Path.Combine(root, "cfg-dot"),
            })).Throws<ArgumentException>();

            await Assert.That(() => SkillMaterializer.Materialize(
                new SkillPackage { Name = ".", Version = "1.0.0", Description = "invalid", BodyMarkdown = "x" },
                Path.Combine(root, "skills"),
                Path.Combine(root, "cfg-skill-dot")))
                .Throws<ArgumentException>();
        }
        finally
        {
            DeleteDirectorySafe(root);
        }
    }

    [Test]
    public async Task McpGateway_Default_Blocks_Loopback_Upstream()
    {
        WebApplication upstream = CreateLoopbackApp(static app =>
        {
            app.MapPost("/mcp", static async (HttpContext ctx) =>
            {
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"jsonrpc":"2.0","id":1,"result":{}}""", ctx.RequestAborted).ConfigureAwait(false);
            });
        });
        WorkerMcpServer server = new();

        try
        {
            Uri upstreamBase = await StartAppAsync(upstream).ConfigureAwait(false);
            await server.StartAsync().ConfigureAwait(false);

            SessionMcpBinding binding = server.RegisterSession(new SessionCapabilityRegistration
            {
                SessionId = new SessionId("sess-loopback-block"),
                UpstreamServers =
                [
                    new McpGatewayUpstream
                    {
                        Name = "local",
                        Transport = McpTransportKind.StreamableHttp,
                        Endpoint = new Uri(upstreamBase, "mcp"),
                    },
                ],
            });

            using HttpClient client = new();
            using StringContent content = new("""{"jsonrpc":"2.0","id":1,"method":"ping"}""", Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await client.PostAsync(binding.GatewayUris["local"], content).ConfigureAwait(false);

            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
            await StopAndDisposeAppAsync(upstream).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task McpGateway_Fails_Closed_When_ToolFilter_Active_And_Name_Missing()
    {
        int upstreamHits = 0;
        WebApplication upstream = CreateLoopbackApp(app =>
        {
            app.MapPost("/mcp", async (HttpContext ctx) =>
            {
                Interlocked.Increment(ref upstreamHits);
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync("""{"jsonrpc":"2.0","id":1,"result":{}}""", ctx.RequestAborted).ConfigureAwait(false);
            });
        });
        WorkerMcpServer server = new(gatewayOptions: new McpGatewayOptions { AllowLoopbackUpstreams = true });

        try
        {
            Uri upstreamBase = await StartAppAsync(upstream).ConfigureAwait(false);
            await server.StartAsync().ConfigureAwait(false);

            SessionMcpBinding binding = server.RegisterSession(new SessionCapabilityRegistration
            {
                SessionId = new SessionId("sess-missing-tool"),
                UpstreamServers =
                [
                    new McpGatewayUpstream
                    {
                        Name = "filtered",
                        Transport = McpTransportKind.StreamableHttp,
                        Endpoint = new Uri(upstreamBase, "mcp"),
                        ToolFilter = new McpGatewayFilter
                        {
                            AllowTools = new HashSet<string>(StringComparer.Ordinal) { "read_item" },
                        },
                    },
                ],
            });

            using HttpClient client = new();
            using StringContent content = new("""{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"arguments":{}}}""", Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await client.PostAsync(binding.GatewayUris["filtered"], content).ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(Volatile.Read(ref upstreamHits)).IsEqualTo(0);
            using JsonDocument doc = JsonDocument.Parse(body);
            await Assert.That(doc.RootElement.GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32601);
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
            await StopAndDisposeAppAsync(upstream).ConfigureAwait(false);
        }
    }

    [Test]
    public async Task WorkerMcpServer_Rejects_Oversized_Body_And_Host_Header_Mismatch()
    {
        WorkerMcpServer server = new(gatewayOptions: new McpGatewayOptions { MaxRequestBodyBytes = 128 });
        try
        {
            await server.StartAsync().ConfigureAwait(false);
            SessionMcpBinding binding = server.RegisterSession(new SessionCapabilityRegistration
            {
                SessionId = new SessionId("sess-http-sec"),
                GrantedToolPacks = new HashSet<string>(StringComparer.Ordinal) { WorkerMcpServer.CollaborationPack },
            });

            using HttpClient client = new();
            string oversized = $$$"""{"jsonrpc":"2.0","id":1,"method":"ping","params":{"pad":"{{{new string('x', 512)}}}"}}""";
            using StringContent bigContent = new(oversized, Encoding.UTF8, "application/json");
            using HttpResponseMessage bigResponse = await client.PostAsync(binding.WorkerMcpUri, bigContent).ConfigureAwait(false);
            await Assert.That(bigResponse.StatusCode).IsEqualTo(HttpStatusCode.RequestEntityTooLarge);

            using HttpRequestMessage badHostRequest = new(HttpMethod.Post, binding.WorkerMcpUri)
            {
                Content = new StringContent("""{"jsonrpc":"2.0","id":2,"method":"ping"}""", Encoding.UTF8, "application/json"),
            };
            badHostRequest.Headers.Host = $"attacker.invalid:{binding.WorkerMcpUri.Port}";
            using HttpResponseMessage badHostResponse = await client.SendAsync(badHostRequest).ConfigureAwait(false);
            await Assert.That(badHostResponse.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        }
        finally
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }
    }

    [Test]
    public async Task SecretRedactor_Scrubs_All_Supported_Formats_And_Handles_Null_Or_Empty()
    {
        await Assert.That(SecretRedactor.Redact(null)).IsEqualTo(string.Empty);
        await Assert.That(SecretRedactor.Redact(string.Empty)).IsEqualTo(string.Empty);

        string pemKey = "-----BEGIN " + "PRIVATE KEY-----\nMIIE\n-----END " + "PRIVATE KEY-----";
        string bearer = "Bearer " + "eyJhbGciOiJIUzI1NiJ9.dummy";
        string skToken = "sk-" + new string('a', 24);
        string akia = "AKIA" + new string('A', 16);
        string ghp = "ghp_" + new string('b', 28);
        string ghPat = "github_pat_" + new string('c', 24);
        string aiza = "AIza" + new string('d', 24);
        string xoxb = "xoxb-" + new string('9', 20);
        string pgUrl = "postgres://" + "dbuser:dbpass" + "@db.example.com:5432/app";

        string input = string.Join('\n', pemKey, bearer, skToken, akia, ghp, ghPat, aiza, xoxb, pgUrl);
        string scrubbed = SecretRedactor.Redact(input);

        string[] forbidden = ["MIIE", "eyJhbGciOiJIUzI1NiJ9", skToken, akia, ghp, ghPat, aiza, xoxb, "dbuser:dbpass"];
        foreach (string secret in forbidden)
        {
            await Assert.That(scrubbed).DoesNotContain(secret, StringComparison.Ordinal);
        }

        await Assert.That(scrubbed).Contains("Bearer [REDACTED]", StringComparison.Ordinal);
        await Assert.That(scrubbed).Contains("postgres://[REDACTED]@db.example.com:5432/app", StringComparison.Ordinal);
    }

    [Test]
    public async Task SessionRuntime_Rejects_Launch_With_ProcessCircuitOpenException_When_Breaker_Open()
    {
        string tempRoot = CreateTempDirectory("rt-breaker");
        try
        {
            FakeTimeProvider time = new(BaseTime);
            SlidingWindowCrashLoopBreaker breaker = new(
                new CrashLoopBreakerOptions { FastCrashTripCount = 1, InitialCooldown = TimeSpan.FromMinutes(5) },
                time);

            bool acquired = breaker.TryAcquireAttempt("provider:claude", out CircuitLease? lease, out _);
            await Assert.That(acquired).IsTrue();
            breaker.RecordOutcome(lease!, succeeded: false, isFastCrash: true, countsAsFailure: true);
            await Assert.That(breaker.GetState("provider:claude")).IsEqualTo(CircuitState.Open);

            string claudeExe = CreateExecutable(Path.Combine(tempRoot, "bin", "claude"));
            ClaudeHarnessDriver driver = new(claudeExe, time);
            FakeProcessHost processHost = new(time);
            InMemorySessionStore store = new();

            SessionRuntime runtime = CreateClaudeRuntime(tempRoot, "sess-cb", driver, processHost, store, time, breaker);
            try
            {
                await Assert.That(() => runtime.SendAsync("hello"))
                    .Throws<ProcessCircuitOpenException>();
                await Assert.That(processHost.LaunchRequests.Count).IsEqualTo(0);
            }
            finally
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Test]
    public async Task SessionRuntime_Honors_SendOptions_Timeout_And_Emits_ProcessWatchdogKills()
    {
        string tempRoot = CreateTempDirectory("rt-watchdog");
        long turnTimeoutKills = 0;
        using MeterListener listener = CreateWatchdogKillListener(() => Interlocked.Increment(ref turnTimeoutKills));
        try
        {
            FakeTimeProvider time = new(BaseTime);
            string claudeExe = CreateExecutable(Path.Combine(tempRoot, "bin", "claude"));
            ClaudeHarnessDriver driver = new(claudeExe, time);
            FakeProcessHost processHost = new(time, _ => CreateHangingClaudeScript("vendor-hang-1"));
            InMemorySessionStore store = new();

            SessionRuntime runtime = CreateClaudeRuntime(tempRoot, "sess-timeout", driver, processHost, store, time);
            try
            {
                Task<TurnResult> turnTask = runtime.SendAsync("slow work", new SendOptions { Timeout = TimeSpan.FromSeconds(10) });

                await WaitUntilAsync(() => processHost.LaunchRequests.Count == 1, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await WaitUntilAsync(() => runtime.CurrentSnapshot.State == SessionState.RunningTurn, TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                time.Advance(TimeSpan.FromSeconds(10));
                await WaitUntilAsync(() => Volatile.Read(ref turnTimeoutKills) >= 1, TimeSpan.FromSeconds(5)).ConfigureAwait(false);

                using CancellationTokenSource completionDeadline = new(TimeSpan.FromSeconds(5));
                while (!turnTask.IsCompleted)
                {
                    completionDeadline.Token.ThrowIfCancellationRequested();
                    time.Advance(TimeSpan.FromSeconds(5));
                    await Task.Delay(10, completionDeadline.Token).ConfigureAwait(false);
                }

                TimeoutException? caught = null;
                try
                {
                    await turnTask.ConfigureAwait(false);
                }
                catch (TimeoutException ex)
                {
                    caught = ex;
                }

                await Assert.That(caught).IsNotNull();
                await Assert.That(Volatile.Read(ref turnTimeoutKills)).IsGreaterThanOrEqualTo(1);
            }
            finally
            {
                await runtime.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static MeterListener CreateWatchdogKillListener(Action onTurnTimeoutKill)
    {
        MeterListener listener = new();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (string.Equals(instrument.Name, AgentSdkDiagnostics.ProcessWatchdogKillsMetricName, StringComparison.Ordinal))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                if (string.Equals(tag.Key, AgentSdkDiagnostics.WatchdogReasonTag, StringComparison.Ordinal)
                    && string.Equals(tag.Value as string, "turn_timeout", StringComparison.Ordinal))
                {
                    onTurnTimeoutKill();
                    break;
                }
            }
        });
        listener.Start();
        return listener;
    }

    private static SessionRuntime CreateClaudeRuntime(
        string tempRoot,
        string sessionId,
        ClaudeHarnessDriver driver,
        FakeProcessHost processHost,
        InMemorySessionStore store,
        FakeTimeProvider time,
        ICrashLoopBreaker? breaker = null)
    {
        string workDir = Path.Combine(tempRoot, "workspace");
        Directory.CreateDirectory(workDir);
        string sessionRoot = Path.Combine(tempRoot, "sessions", sessionId);

        SessionSnapshot initial = new()
        {
            SessionId = new SessionId(sessionId),
            Provider = AgentProviderId.Claude,
            State = SessionState.AsleepIdle,
            UpdatedAtUtc = time.GetUtcNow(),
        };

        return new SessionRuntime(new SessionRuntimeOptions
        {
            InitialSnapshot = initial,
            Driver = driver,
            ProcessHost = processHost,
            Journal = store,
            Registry = store,
            PermissionPolicy = new CompiledToolPermissionPolicy(new ToolPolicySpec(), workDir),
            WorkingDirectory = workDir,
            ConfigDirectory = Path.Combine(sessionRoot, "config"),
            TempDirectory = Path.Combine(sessionRoot, "tmp"),
            SystemPromptSnapshot = "Test system prompt.",
            InitialStartMode = StartMode.New,
            TimeProvider = time,
            CrashLoopBreaker = breaker,
            SessionStateRootDirectory = Path.Combine(tempRoot, "sessions"),
        });
    }

    private static FakeProcessSessionScript CreateHangingClaudeScript(string vendorSessionId) => new()
    {
        ExitAfterInitialOutput = false,
        CompleteOnSignal = true,
        StdinResponder = (line, _) =>
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            string type = doc.RootElement.GetProperty("type").GetString()!;
            if (string.Equals(type, "control_request", StringComparison.Ordinal))
            {
                string init = $$"""{"type":"system","subtype":"init","session_id":"{{vendorSessionId}}","model":"claude-test","claude_code_version":"1.0"}""";
                return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([FakeProcessSessionScript.Utf8(init)]);
            }

            return ValueTask.FromResult<IReadOnlyList<ReadOnlyMemory<byte>>>([]);
        },
    };

    private static SkillPackage CreateSkillWithFile(
        string name,
        string relativePath,
        byte[] content,
        string sha256,
        long sizeBytes,
        bool isExec = false) => new()
        {
            Name = name,
            Version = "1.0.0",
            Description = "Security test skill.",
            BodyMarkdown = "Body.",
            Files = [new SkillFileEntry(relativePath, IsExecutable: isExec, Sha256: sha256, SizeBytes: sizeBytes)],
            FileContents = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal) { [relativePath] = content },
        };

    private static AgentPackage CreateAgent(string slug) => new()
    {
        Slug = slug,
        Version = "1.0.0",
        DisplayName = slug,
        Description = "Test agent.",
        SystemPrompt = "Be helpful.",
        Model = new ModelIntent(ModelTier.FastScout),
        Tools = new ToolPolicySpec(),
    };

    private static WebApplication CreateLoopbackApp(Action<WebApplication> configure)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions());
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(static o => o.Listen(IPAddress.Loopback, 0));
        WebApplication app = builder.Build();
        configure(app);
        return app;
    }

    private static async Task<Uri> StartAppAsync(WebApplication app)
    {
        await app.StartAsync().ConfigureAwait(false);
        IServer server = app.Services.GetRequiredService<IServer>();
        string address = server.Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new Uri(address.TrimEnd('/') + "/", UriKind.Absolute);
    }

    private static async Task StopAndDisposeAppAsync(WebApplication app)
    {
        await app.StopAsync(CancellationToken.None).ConfigureAwait(false);
        await app.DisposeAsync().ConfigureAwait(false);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        using CancellationTokenSource cts = new(timeout);
        while (!predicate())
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Delay(10, cts.Token).ConfigureAwait(false);
        }
    }

    private static string CreateExecutable(string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        File.WriteAllText(filePath, "#!/bin/sh\nexit 0\n", Encoding.UTF8);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                filePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }

        return filePath;
    }

    private static string CreateTempDirectory(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"agentsdk-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteDirectorySafe(string path)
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
    }
}

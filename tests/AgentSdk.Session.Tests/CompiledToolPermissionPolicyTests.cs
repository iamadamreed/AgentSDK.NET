using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Tools;
using AgentSdk.Session.Permissions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed class CompiledToolPermissionPolicyTests
{
    [Test]
    public async Task EvaluateAsync_Fails_Closed_On_Unknown_Tool()
    {
        string workspace = CreateWorkspace();
        try
        {
            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec
                {
                    Allowed =
                    [
                        ToolCapability.FileRead,
                        ToolCapability.FileSearch,
                        ToolCapability.FileWrite,
                        ToolCapability.ShellExec,
                        ToolCapability.WebFetch,
                        ToolCapability.WebSearch,
                        ToolCapability.McpAccess,
                    ],
                },
                workspace,
                provider: AgentProviderId.Claude);

            ToolPermissionDecision decision = await policy
                .EvaluateAsync(new ToolPermissionRequest("r1", "UnrecognizedTool", CanonicalToolKind.Unknown, "{}"))
                .ConfigureAwait(false);

            await Assert.That(decision.Allowed).IsFalse();
            await Assert.That(decision.Reason).Contains("unknown tool capability");
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    [Test]
    public async Task EvaluateAsync_Blocks_Writes_When_ReadOnlyWorkspace()
    {
        string workspace = CreateWorkspace();
        try
        {
            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec
                {
                    Allowed = [ToolCapability.FileRead, ToolCapability.FileWrite, ToolCapability.ShellExec],
                    ReadOnlyWorkspace = true,
                },
                workspace);

            ToolPermissionDecision writeDecision = await policy
                .EvaluateAsync(new ToolPermissionRequest("r1", "Write", CanonicalToolKind.FileWrite, """{"file_path":"README.md"}"""))
                .ConfigureAwait(false);
            await Assert.That(writeDecision.Allowed).IsFalse();

            ToolPermissionDecision shellMutate = await policy
                .EvaluateAsync(new ToolPermissionRequest("r2", "Bash", CanonicalToolKind.ShellExec, """{"command":"rm -rf tmp"}"""))
                .ConfigureAwait(false);
            await Assert.That(shellMutate.Allowed).IsFalse();

            ToolPermissionDecision shellRedirect = await policy
                .EvaluateAsync(new ToolPermissionRequest("r3", "Bash", CanonicalToolKind.ShellExec, """{"command":"echo hi > out.txt"}"""))
                .ConfigureAwait(false);
            await Assert.That(shellRedirect.Allowed).IsFalse();

            ToolPermissionDecision readDecision = await policy
                .EvaluateAsync(new ToolPermissionRequest("r4", "Read", CanonicalToolKind.FileRead, """{"file_path":"README.md"}"""))
                .ConfigureAwait(false);
            await Assert.That(readDecision.Allowed).IsTrue();
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    [Test]
    public async Task EvaluateAsync_Blocks_Traversal_Outside_Workspace_And_Into_ProtectedPaths()
    {
        string workspace = CreateWorkspace();
        try
        {
            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec
                {
                    Allowed = [ToolCapability.FileRead, ToolCapability.FileWrite],
                    ProtectedPaths = ["secrets/**", "*.env", ".git/**"],
                },
                workspace);

            // Escapes workspace
            ToolPermissionDecision escape = await policy
                .EvaluateAsync(new ToolPermissionRequest("r1", "Read", CanonicalToolKind.FileRead, """{"path":"../../etc/passwd"}"""))
                .ConfigureAwait(false);
            await Assert.That(escape.Allowed).IsFalse();

            // Traversal into ProtectedPaths inside workspace
            ToolPermissionDecision secretTraversal = await policy
                .EvaluateAsync(new ToolPermissionRequest("r2", "Read", CanonicalToolKind.FileRead, """{"path":"src/../secrets/api.key"}"""))
                .ConfigureAwait(false);
            await Assert.That(secretTraversal.Allowed).IsFalse();

            ToolPermissionDecision envFile = await policy
                .EvaluateAsync(new ToolPermissionRequest("r3", "Write", CanonicalToolKind.FileWrite, """{"file_path":"prod.env"}"""))
                .ConfigureAwait(false);
            await Assert.That(envFile.Allowed).IsFalse();

            // Permitted path inside workspace
            ToolPermissionDecision allowed = await policy
                .EvaluateAsync(new ToolPermissionRequest("r4", "Write", CanonicalToolKind.FileWrite, """{"file_path":"src/app.cs"}"""))
                .ConfigureAwait(false);
            await Assert.That(allowed.Allowed).IsTrue();
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    [Test]
    [Arguments("dotnet test; rm -rf /")]
    [Arguments("dotnet test && whoami")]
    [Arguments("dotnet test || echo fail")]
    [Arguments("dotnet test | cat")]
    [Arguments("dotnet test `id`")]
    [Arguments("dotnet test $(id)")]
    [Arguments("dotnet test\nwhoami")]
    [Arguments("dotnettest --help")]
    [Arguments("curl https://example.com")]
    public async Task EvaluateAsync_Blocks_Shell_Chaining_Substitution_And_Unpermitted_Prefixes(string command)
    {
        string workspace = CreateWorkspace();
        try
        {
            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec
                {
                    Allowed = [ToolCapability.ShellExec],
                    AllowedShellPrefixes = ["dotnet test", "git status"],
                },
                workspace);

            // Build properly escaped JSON via Utf8JsonWriter without reflection.
            using MemoryStream ms = new();
            using (System.Text.Json.Utf8JsonWriter writer = new(ms))
            {
                writer.WriteStartObject();
                writer.WriteString("command", command);
                writer.WriteEndObject();
            }

            string validJson = System.Text.Encoding.UTF8.GetString(ms.ToArray());
            ToolPermissionDecision decision = await policy
                .EvaluateAsync(new ToolPermissionRequest("r1", "Bash", CanonicalToolKind.ShellExec, validJson))
                .ConfigureAwait(false);

            await Assert.That(decision.Allowed).IsFalse();
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    [Test]
    public async Task EvaluateAsync_Allows_Permitted_Shell_Prefixes()
    {
        string workspace = CreateWorkspace();
        try
        {
            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec
                {
                    Allowed = [ToolCapability.ShellExec],
                    AllowedShellPrefixes = ["dotnet test", "git status"],
                },
                workspace);

            ToolPermissionDecision d1 = await policy
                .EvaluateAsync(new ToolPermissionRequest("r1", "Bash", CanonicalToolKind.ShellExec, """{"command":"dotnet test --no-build"}"""))
                .ConfigureAwait(false);
            ToolPermissionDecision d2 = await policy
                .EvaluateAsync(new ToolPermissionRequest("r2", "Bash", CanonicalToolKind.ShellExec, """{"command":"git status"}"""))
                .ConfigureAwait(false);

            await Assert.That(d1.Allowed).IsTrue();
            await Assert.That(d2.Allowed).IsTrue();
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    [Test]
    public async Task EvaluateAsync_Enforces_NonBacktracking_And_Fallback_Shell_Patterns()
    {
        string workspace = CreateWorkspace();
        try
        {
            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec
                {
                    Allowed = [ToolCapability.ShellExec],
                    DeniedShellPatterns =
                    [
                        @"\brm\s+-rf\b",
                        @"\b(?<word>foo|bar)\s+\k<word>\b",
                        @"\bgit\s+(?!status\b)\w+",
                    ],
                },
                workspace);

            ToolPermissionDecision nonBacktrackingDenied = await policy
                .EvaluateAsync(new ToolPermissionRequest("r1", "Bash", CanonicalToolKind.ShellExec, """{"command":"rm -rf build"}"""))
                .ConfigureAwait(false);
            ToolPermissionDecision backrefDenied = await policy
                .EvaluateAsync(new ToolPermissionRequest("r2", "Bash", CanonicalToolKind.ShellExec, """{"command":"echo foo foo"}"""))
                .ConfigureAwait(false);
            ToolPermissionDecision lookaheadDenied = await policy
                .EvaluateAsync(new ToolPermissionRequest("r3", "Bash", CanonicalToolKind.ShellExec, """{"command":"git push origin main"}"""))
                .ConfigureAwait(false);
            ToolPermissionDecision allowedStatus = await policy
                .EvaluateAsync(new ToolPermissionRequest("r4", "Bash", CanonicalToolKind.ShellExec, """{"command":"git status"}"""))
                .ConfigureAwait(false);
            ToolPermissionDecision allowedNonDup = await policy
                .EvaluateAsync(new ToolPermissionRequest("r5", "Bash", CanonicalToolKind.ShellExec, """{"command":"echo foo bar"}"""))
                .ConfigureAwait(false);

            await Assert.That(nonBacktrackingDenied.Allowed).IsFalse();
            await Assert.That(backrefDenied.Allowed).IsFalse();
            await Assert.That(lookaheadDenied.Allowed).IsFalse();
            await Assert.That(allowedStatus.Allowed).IsTrue();
            await Assert.That(allowedNonDup.Allowed).IsTrue();
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    [Test]
    public async Task EvaluateAsync_Streams_Large_Json_Payload_And_Respects_Recursion_Depth()
    {
        string workspace = CreateWorkspace();
        try
        {
            CompiledToolPermissionPolicy policy = new(
                new ToolPolicySpec
                {
                    Allowed = [ToolCapability.FileRead, ToolCapability.FileWrite, ToolCapability.ShellExec],
                    ProtectedPaths = ["secrets/**"],
                },
                workspace);

            // Large payload (> 512 bytes) exercising ArrayPool<byte>.Shared fallback with nested matching field.
            string padding = new('x', 900);
            string largeAllowed = $"{{\"ignored\":\"{padding}\",\"items\":[{{\"file_path\":\"src/ok.cs\"}}]}}";
            ToolPermissionDecision allowed = await policy
                .EvaluateAsync(new ToolPermissionRequest("r1", "Read", CanonicalToolKind.FileRead, largeAllowed))
                .ConfigureAwait(false);
            await Assert.That(allowed.Allowed).IsTrue();

            string largeDenied = $"{{\"ignored\":\"{padding}\",\"items\":[{{\"file_path\":[\"src/ok.cs\",\"secrets/key.pem\"]}}]}}";
            ToolPermissionDecision denied = await policy
                .EvaluateAsync(new ToolPermissionRequest("r2", "Read", CanonicalToolKind.FileRead, largeDenied))
                .ConfigureAwait(false);
            await Assert.That(denied.Allowed).IsFalse();

            // Escaped property name (\u0070ath -> path) must still be matched via ValueTextEquals.
            ToolPermissionDecision escapedKeyDenied = await policy
                .EvaluateAsync(new ToolPermissionRequest("r3", "Read", CanonicalToolKind.FileRead, """{"\u0070ath":"secrets/token.txt"}"""))
                .ConfigureAwait(false);
            await Assert.That(escapedKeyDenied.Allowed).IsFalse();

            // Beyond MaxJsonRecursionDepth (32): valid JSON completes cleanly without stack overflow.
            string deepOpen = new string('[', 36);
            string deepClose = new string(']', 36);
            string deepJson = $"{deepOpen}{{\"path\":\"secrets/deep.txt\"}}{deepClose}";
            ToolPermissionDecision deepDecision = await policy
                .EvaluateAsync(new ToolPermissionRequest("r4", "Read", CanonicalToolKind.FileRead, deepJson))
                .ConfigureAwait(false);
            await Assert.That(deepDecision.Allowed).IsTrue();

            // Malformed JSON fails closed.
            ToolPermissionDecision invalidJson = await policy
                .EvaluateAsync(new ToolPermissionRequest("r5", "Read", CanonicalToolKind.FileRead, "{\"path\":\"ok.cs\""))
                .ConfigureAwait(false);
            await Assert.That(invalidJson.Allowed).IsFalse();
        }
        finally
        {
            DeleteSafe(workspace);
        }
    }

    private static string CreateWorkspace()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"agentsdk-perm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void DeleteSafe(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}

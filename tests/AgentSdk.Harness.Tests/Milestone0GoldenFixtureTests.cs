using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public sealed partial class Milestone0GoldenFixtureTests
{
    private const string UsersSegment = "/" + "Users" + "/";
    private const string VarFoldersSegment = "/" + "var" + "/" + "folders" + "/";

    [Test]
    public async Task Claude_Handshake_Fixture_Has_Init_Frame_And_Is_Scrubbed()
    {
        string raw = await ReadFixtureAsync("claude-stream-json-handshake.golden.json").ConfigureAwait(false);
        AssertScrubbed(raw);

        JsonObject doc = JsonNode.Parse(raw)!.AsObject();
        JsonObject initFrame = doc["initFrame"]!.AsObject();

        await Assert.That(initFrame["type"]?.GetValue<string>()).IsEqualTo("system");
        await Assert.That(initFrame["subtype"]?.GetValue<string>()).IsEqualTo("init");
        await Assert.That(doc["isolated"]?.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task Antigravity_Acp_Handshake_Fixture_Has_ProtocolV1_And_Is_Scrubbed()
    {
        string raw = await ReadFixtureAsync("antigravity-acp-handshake.golden.json").ConfigureAwait(false);
        AssertScrubbed(raw);

        JsonObject doc = JsonNode.Parse(raw)!.AsObject();
        JsonObject initResult = doc["initializeResult"]!.AsObject();

        await Assert.That(initResult["protocolVersion"]?.GetValue<int>()).IsEqualTo(1);
        await Assert.That(doc["isolated"]?.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task Grok_Acp_Handshake_Fixture_Has_ProtocolV1_And_Is_Scrubbed()
    {
        string raw = await ReadFixtureAsync("grok-acp-handshake.golden.json").ConfigureAwait(false);
        AssertScrubbed(raw);

        JsonObject doc = JsonNode.Parse(raw)!.AsObject();
        JsonObject initResult = doc["initializeResult"]!.AsObject();

        await Assert.That(initResult["protocolVersion"]?.GetValue<int>()).IsEqualTo(1);
        await Assert.That(doc["isolated"]?.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task Antigravity_Authenticated_Fixture_Captures_Turn_Tool_Fork_And_Cancel()
    {
        string raw = await ReadFixtureAsync("antigravity-acp-authenticated.golden.json").ConfigureAwait(false);
        AssertScrubbed(raw);

        JsonObject doc = JsonNode.Parse(raw)!.AsObject();
        await Assert.That(doc["systemPromptAppendObserved"]?.GetValue<bool>()).IsTrue();
        await Assert.That(doc["turn1"]!["replyContainsM0PROBE"]?.GetValue<bool>()).IsTrue();
        await Assert.That(doc["turn2ToolRead"]!["replyContainsFileContent"]?.GetValue<bool>()).IsTrue();
        await Assert.That(doc["sessionFork"]!["succeeded"]?.GetValue<bool>()).IsTrue();
        await Assert.That(doc["sessionFork"]!["distinctSessionId"]?.GetValue<bool>()).IsTrue();
        await Assert.That(doc["sessionCancel"]!["response"]!["result"]!["stopReason"]?.GetValue<string>()).IsEqualTo("cancelled");
        await Assert.That(doc["p02HeadlessAuth"]!["authenticate:gemini-api-key"]!["result"]).IsNotNull();
    }

    [Test]
    public async Task Grok_Authenticated_Fixture_Captures_Isolation_Turn_And_Xai_Fork()
    {
        string raw = await ReadFixtureAsync("grok-acp-authenticated.golden.json").ConfigureAwait(false);
        AssertScrubbed(raw);

        JsonObject doc = JsonNode.Parse(raw)!.AsObject();
        await Assert.That(doc["isolationChecks"]!["hostHomeLeakedInInspect"]?.GetValue<bool>()).IsFalse();
        await Assert.That(doc["isolationChecks"]!["decoyClaudeReferenced"]?.GetValue<bool>()).IsFalse();
        await Assert.That(doc["turn1"]!["replyContainsPONG"]?.GetValue<bool>()).IsTrue();
        await Assert.That(doc["xaiSessionFork"]!["succeeded"]?.GetValue<bool>()).IsTrue();
        await Assert.That(doc["xaiSessionFork"]!["response"]!["result"]!["newSessionId"]?.GetValue<string>()).IsNotNull();
        await Assert.That(doc["standardSessionFork"]!["error"]!["code"]?.GetValue<int>()).IsEqualTo(-32601);
        await Assert.That(doc["headlessAuth"]!["authProviderCommandInvoked"]?.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task Antigravity_Checkpoint_Restore_Fixture_Confirms_Single_Db_Restore()
    {
        string raw = await ReadFixtureAsync("antigravity-checkpoint-restore.golden.json").ConfigureAwait(false);
        AssertScrubbed(raw);

        JsonObject doc = JsonNode.Parse(raw)!.AsObject();
        JsonObject attempt = doc["attempts"]![0]!.AsObject();
        JsonArray files = attempt["files"]!.AsArray();

        await Assert.That(files.Count).IsEqualTo(1);
        await Assert.That(files[0]!.GetValue<string>()).EndsWith(".db", StringComparison.Ordinal);
        await Assert.That(attempt["sessionLoad"]!["recalledCodeWord"]?.GetValue<bool>()).IsTrue();
        await Assert.That(attempt["sessionResume"]!["recalledCodeWord"]?.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task Universal_Bundle_Parity_Fixture_Is_Scrubbed_And_Covers_All_Three_Harnesses()
    {
        string raw = await ReadFixtureAsync("universal-bundle-parity.golden.json").ConfigureAwait(false);
        AssertScrubbed(raw);

        JsonObject harnesses = JsonNode.Parse(raw)!["harnesses"]!.AsObject();
        JsonObject agy = harnesses["antigravity"]!.AsObject();
        JsonObject grok = harnesses["grok"]!.AsObject();
        JsonObject claude = harnesses["claude"]!.AsObject();

        await Assert.That(agy["skillBinOutputObserved"]?.GetValue<bool>()).IsTrue();
        await Assert.That(agy["mcpToolInvokedOnServer"]?.GetValue<bool>()).IsTrue();
        await Assert.That(agy["mcpOutputObserved"]?.GetValue<bool>()).IsTrue();
        await Assert.That(agy["gitStatusClean"]?.GetValue<bool>()).IsTrue();

        await Assert.That(grok["mcpToolInvokedOnServer"]?.GetValue<bool>()).IsTrue();
        await Assert.That(grok["deniedTools"]!.AsArray().Count).IsGreaterThan(0);
        await Assert.That(grok["gitStatusClean"]?.GetValue<bool>()).IsTrue();

        await Assert.That(claude["skillListedInInit"]?.GetValue<bool>()).IsTrue();
        await Assert.That(claude["initMcpServers"]![0]!["status"]?.GetValue<string>()).IsEqualTo("connected");
        await Assert.That(claude["gitStatusClean"]?.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task Claude_Resumed_Budget_And_Cost_State_Fixture_Is_Scrubbed()
    {
        string raw = await ReadFixtureAsync("claude-resumed-budget-and-cost-state.golden.json").ConfigureAwait(false);
        AssertScrubbed(raw);
        await Assert.That(raw.Contains("/private/tmp/claude-501", StringComparison.Ordinal)).IsFalse();
        await Assert.That(raw.Contains("credential_expires_at", StringComparison.Ordinal)).IsFalse();

        JsonObject doc = JsonNode.Parse(raw)!.AsObject();
        await Assert.That(doc["processes"]!.AsArray().Count).IsEqualTo(3);
    }

    [Test]
    public async Task Claude_Background_Tasks_And_Autonomous_Turns_Fixture_Is_Scrubbed()
    {
        string raw = await ReadFixtureAsync("claude-background-tasks-and-autonomous-turns.golden.json").ConfigureAwait(false);
        AssertScrubbed(raw);
        await Assert.That(raw.Contains("/private/tmp/claude-501", StringComparison.Ordinal)).IsFalse();
        await Assert.That(raw.Contains("credential_expires_at", StringComparison.Ordinal)).IsFalse();

        JsonObject doc = JsonNode.Parse(raw)!.AsObject();
        await Assert.That(doc["frames"]!.AsArray().Count).IsGreaterThan(0);
    }

    private static async Task<string> ReadFixtureAsync(string fileName)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", fileName);
        return await File.ReadAllTextAsync(path).ConfigureAwait(false);
    }

    private static void AssertScrubbed(string content)
    {
        if (content.Contains(UsersSegment, StringComparison.OrdinalIgnoreCase)
            || content.Contains(VarFoldersSegment, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Golden fixture contains an un-scrubbed local filesystem path.");
        }

        if (SecretPrefixRegex().IsMatch(content))
        {
            throw new InvalidOperationException("Golden fixture contains an un-scrubbed secret prefix.");
        }

        foreach (Match match in EmailRegex().Matches(content))
        {
            if (!match.Value.EndsWith("@example.com", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Golden fixture contains an un-scrubbed email address.");
            }
        }
    }

    [GeneratedRegex(@"\b(?:sk-ant-|xai-|AIza|ya29\.|ghp_|gho_)[A-Za-z0-9._\-]{8,}\b", RegexOptions.NonBacktracking)]
    private static partial Regex SecretPrefixRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b", RegexOptions.NonBacktracking)]
    private static partial Regex EmailRegex();
}

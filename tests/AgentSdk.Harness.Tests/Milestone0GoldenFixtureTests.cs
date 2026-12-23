using System.Text.Json.Nodes;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public sealed class Milestone0GoldenFixtureTests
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
    }
}

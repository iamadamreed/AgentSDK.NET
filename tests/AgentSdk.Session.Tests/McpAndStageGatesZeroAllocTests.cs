using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Capabilities.Importers;
using AgentSdk.Capabilities.Prompts;
using AgentSdk.Capabilities.Skills;
using AgentSdk.Mcp;
using Microsoft.AspNetCore.Http;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed partial class McpAndStageGatesZeroAllocTests
{
    [Test]
    public async Task DeterministicSchemaWriter_Unicode_And_Escape_Ordinal_Parity()
    {
        // "\u0041" decodes to "A" (0x41), which must sort before "a" (0x61), "é" (0xE9), "中" (0x4E2D), and "😀" (U+1F600 / 0xD83D 0xDE00).
        // Notably, "中" (U+4E2D) sorts BEFORE "😀" (UTF-16 0xD83D) under StringComparer.Ordinal.
        const string input = """{"😀":1,"中":2,"a":3,"\u0041":4,"é":5,"z":{"\u0062":1,"a":2},"nested":{"tools":[{"name":"zeta","b":1,"a":2},{"name":"alpha","d":1,"c":2}]}}""";

        string canonical = DeterministicSchemaWriter.CanonicalizeJson(input);
        using JsonDocument doc = JsonDocument.Parse(canonical);

        string[] expectedRootKeys = [.. doc.RootElement.EnumerateObject().Select(static p => p.Name).OrderBy(static k => k, StringComparer.Ordinal)];
        string[] actualRootKeys = [.. doc.RootElement.EnumerateObject().Select(static p => p.Name)];
        await Assert.That(actualRootKeys).IsEquivalentTo(expectedRootKeys);
        await Assert.That(actualRootKeys[0]).IsEqualTo("A");
        await Assert.That(actualRootKeys[^1]).IsEqualTo("😀");

        JsonElement nestedTools = doc.RootElement.GetProperty("nested").GetProperty("tools");
        await Assert.That(nestedTools[0].GetProperty("name").GetString()).IsEqualTo("alpha");
        await Assert.That(nestedTools[1].GetProperty("name").GetString()).IsEqualTo("zeta");

        string[] nestedObjKeys = [.. nestedTools[0].EnumerateObject().Select(static p => p.Name)];
        await Assert.That(nestedObjKeys).IsEquivalentTo(["c", "d", "name"]);

        // Verify CanonicalizeUtf8 matches CanonicalizeJson byte-for-byte.
        byte[] utf8Result = DeterministicSchemaWriter.CanonicalizeUtf8(Encoding.UTF8.GetBytes(input));
        await Assert.That(Encoding.UTF8.GetString(utf8Result)).IsEqualTo(canonical);
    }

    [Test]
    public async Task DeterministicSchemaWriter_Filters_And_Sorts_ResultTools_In_One_Pass()
    {
        const string input = """{"jsonrpc":"2.0","id":1,"result":{"tools":[{"name":"deny_me","z":1,"a":2},{"name":"zeta","b":1,"a":2},{"name":"alpha","d":1,"c":2}]}}""";
        McpGatewayFilter filter = new() { DenyTools = new HashSet<string>(StringComparer.Ordinal) { "deny_me" } };

        ArrayBufferWriter<byte> dest = new();
        bool ok = McpGateway.TryTransformJsonPayload(Encoding.UTF8.GetBytes(input), isToolsList: true, filter, dest);
        await Assert.That(ok).IsTrue();
        await Assert.That(Encoding.UTF8.GetString(dest.WrittenSpan)).IsEqualTo(
            """{"id":1,"jsonrpc":"2.0","result":{"tools":[{"c":2,"d":1,"name":"alpha"},{"a":2,"b":1,"name":"zeta"}]}}""");
    }

    [Test]
    public async Task HeaderScanner_ReadOnlySequence_MultiSegment_And_Method_Interning()
    {
        byte[] payload =
        [
            0xEF, 0xBB, 0xBF,
            .. Encoding.UTF8.GetBytes("""{"params":{"arguments":{"blob":"1234567890"},"name":"my_tool"},"id":"req-42","method":"tools/call"}"""),
        ];

        // Split into 2-byte segments to force multi-segment BOM, property names, id, and method paths.
        ReadOnlySequence<byte> segmented = BuildSegmentedSequence(payload, segmentSize: 2);
        ParsedMcpRpcRequest first = McpJsonRpcHeaderScanner.ParseRequest(segmented);
        ParsedMcpRpcRequest second = McpJsonRpcHeaderScanner.ParseRequest(Encoding.UTF8.GetBytes("""{"id":1,"method":"tools/call"}"""));

        await Assert.That(first.IsValid).IsTrue();
        await Assert.That(first.Method).IsEqualTo("tools/call");
        await Assert.That(ReferenceEquals(first.Method, second.Method)).IsTrue();
        await Assert.That(first.IdRawJson).IsEqualTo("\"req-42\"");
        await Assert.That(first.ToolName).IsEqualTo("my_tool");

        ReadOnlySequence<byte> toolsListSeq = BuildSegmentedSequence(
            Encoding.UTF8.GetBytes("""{"id":99,"method":"tools/list"}"""),
            segmentSize: 3);
        ParsedMcpRpcRequest toolsList = McpJsonRpcHeaderScanner.ParseRequest(toolsListSeq);
        await Assert.That(toolsList.IsValid).IsTrue();
        await Assert.That(toolsList.IsToolsList).IsTrue();
        await Assert.That(toolsList.IdRawJson).IsEqualTo("99");
    }

    [Test]
    public async Task McpGateway_RewriteSseStreamAsync_Canonicalizes_Filters_And_Preserves_Utf8()
    {
        const string sse =
            "event: message\n" +
            "id: evt-1\n" +
            "data: {\"result\":{\"tools\":[{\"name\":\"blocked\",\"x\":1},{\"name\":\"ok_tool\",\"desc\":\"café 🚀\",\"b\":2,\"a\":1}]},\"jsonrpc\":\"2.0\",\"id\":7}\n\n" +
            "data: plain-line-1\n" +
            "data: plain-line-2\n\n";

        using MemoryStream input = new(Encoding.UTF8.GetBytes(sse));
        using MemoryStream output = new();
        DefaultHttpContext httpContext = new();
        httpContext.Response.Body = output;

        McpGatewayFilter filter = new() { AllowTools = new HashSet<string>(StringComparer.Ordinal) { "ok_tool" } };
        await McpGateway.RewriteSseStreamAsync(input, httpContext.Response, isToolsList: true, filter, CancellationToken.None)
            .ConfigureAwait(false);

        string rewritten = Encoding.UTF8.GetString(output.ToArray());
        await Assert.That(rewritten).Contains("id: evt-1\n");
        await Assert.That(rewritten).Contains("""data: {"id":7,"jsonrpc":"2.0","result":{"tools":[{"a":1,"b":2,"desc":"caf\u00E9 \uD83D\uDE80","name":"ok_tool"}]}}""");
        await Assert.That(rewritten).DoesNotContain("blocked");
        await Assert.That(rewritten).Contains("data: plain-line-1\ndata: plain-line-2\n\n");
    }

    [Test]
    public async Task McpGatewayLegacySseBridge_JsonMatchesId_Contiguous_And_MultiSegment()
    {
        string longId = "\"" + new string('x', 300) + "\"";
        byte[] json = Encoding.UTF8.GetBytes($$$"""{"jsonrpc":"2.0","result":{"nested":{"id":999}},"id":{{{longId}}}}""");
        byte[] expected = Encoding.UTF8.GetBytes(longId);
        byte[] wrong = Encoding.UTF8.GetBytes("\"other\"");

        await Assert.That(McpGatewayLegacySseBridge.JsonMatchesId(json.AsSpan(), expected)).IsTrue();
        await Assert.That(McpGatewayLegacySseBridge.JsonMatchesId(json.AsSpan(), wrong)).IsFalse();

        ReadOnlySequence<byte> segmented = BuildSegmentedSequence(json, segmentSize: 7);
        await Assert.That(McpGatewayLegacySseBridge.JsonMatchesId(segmented, expected)).IsTrue();
        await Assert.That(McpGatewayLegacySseBridge.JsonMatchesId(segmented, wrong)).IsFalse();
        await Assert.That(McpGatewayLegacySseBridge.JsonMatchesId("not-json"u8, expected)).IsFalse();
    }

    [Test]
    public async Task CustomMcpTool_DictFastPath_And_DefaultInterfaceFallback()
    {
        IReadOnlyList<ICustomMcpTool> generated = FastPathToolPack.CreateCustomTools();
        ICustomMcpTool fastTool = generated[0];

        using JsonDocument doc = JsonDocument.Parse("""{"count":3,"items":[{"name":"a"},{"name":"b"}],"label":"hi"}""");
        Dictionary<string, JsonElement> args = doc.RootElement.EnumerateObject()
            .ToDictionary(static p => p.Name, static p => p.Value.Clone(), StringComparer.Ordinal);

        McpToolCallResult fastResult = await fastTool
            .ExecuteAsync(new SessionId("s-dict"), args, CancellationToken.None)
            .ConfigureAwait(false);
        await Assert.That(fastResult.IsError).IsFalse();
        await Assert.That(fastResult.Content).IsEqualTo("s-dict:hi:3:2");

        // Legacy implementation overriding only ExecuteAsync(SessionId, string, CancellationToken)
        // must still work via the default interface method.
        StringOnlyCustomTool legacyTool = new();
        McpToolCallResult legacyResult = await ((ICustomMcpTool)legacyTool)
            .ExecuteAsync(new SessionId("s-legacy"), args, CancellationToken.None)
            .ConfigureAwait(false);
        await Assert.That(legacyResult.IsError).IsFalse();
        await Assert.That(legacyResult.Content).Contains("\"label\":\"hi\"");
    }

    [Test]
    public async Task TailContextInjector_Streaming_SingleLine_Truncation_And_Redaction()
    {
        const string snapshot = "FROZEN SYSTEM PROMPT";
        string syntheticPat = string.Concat("ghp_", new string('1', 36));
        SkillStatusProbeRunner.ProbeResult probe = new(
            Name: "git",
            Succeeded: true,
            ExitCode: 0,
            Output: "line1\r\nline2\nline3\rline4");

        TailContextInjector.LessonSnippet lesson = new(
            Id: "l1",
            Content: $"Avoid hardcoding {syntheticPat} tokens\r\nplease.",
            Triggers: ["token"]);

        TailContextInjector.TailContextResult full = TailContextInjector.Build(
            snapshot,
            "check token handling",
            [probe],
            [lesson]);

        await Assert.That(full.SystemPromptSnapshot).IsEqualTo(snapshot);
        await Assert.That(full.WasTruncated).IsFalse();
        await Assert.That(full.AppendedTurnTail).Contains("- [ok] git: line1 line2 line3 line4");
        await Assert.That(full.AppendedTurnTail).DoesNotContain(syntheticPat);
        await Assert.That(full.AppendedTurnTail).Contains("please.");

        TailContextInjector.TailContextResult truncated = TailContextInjector.Build(
            snapshot,
            "check token handling",
            [new SkillStatusProbeRunner.ProbeResult(Name: "big", Succeeded: true, ExitCode: 0, Output: new string('a', 500))],
            maxTokens: 25); // 100 chars budget

        await Assert.That(truncated.WasTruncated).IsTrue();
        await Assert.That(truncated.AppendedTurnTail).Contains("...");
        await Assert.That(truncated.AppendedTurnTail.Length).IsLessThanOrEqualTo(100);
    }

    [Test]
    public async Task Capabilities_SkillSha_RenderMarkdown_And_Importer_RoundTrip()
    {
        SkillFileEntry a = new("a.txt", false, Convert.ToHexStringLower(SHA256.HashData("a"u8)), 1);
        SkillFileEntry b = new("b.txt", false, Convert.ToHexStringLower(SHA256.HashData("b"u8)), 1);

        string shaSorted = AgentSkillsDirectoryLoader.ComputeBundleSha256("md"u8, [a, b]);
        string shaUnsorted = AgentSkillsDirectoryLoader.ComputeBundleSha256("md"u8, [b, a]);
        await Assert.That(shaUnsorted).IsEqualTo(shaSorted);

        SkillPackage skill = new()
        {
            Name = "demo-skill",
            Version = "1.0.0",
            Description = "line1\r\nwith \"quotes\" and \\slash\\",
            BodyMarkdown = "Body\r\nline 2",
        };
        string rendered = SkillMaterializer.RenderSkillMarkdown(skill);
        await Assert.That(rendered).DoesNotContain("\r");
        await Assert.That(rendered).Contains("description: \"line1 with \\\"quotes\\\" and \\\\slash\\\\\"");

        string rewritten = ClaudeMarkdownImporter.RewriteClaudeSkillPaths(
            "Run .claude/skills/my-skill/bin/tool and read .claude/skills/my-skill/ref.md");
        await Assert.That(rewritten).IsEqualTo("Run tool and read $AGENTSDK_SKILLS_DIR/my-skill/ref.md");
    }

    private static ReadOnlySequence<byte> BuildSegmentedSequence(byte[] data, int segmentSize)
    {
        if (data.Length == 0)
        {
            return ReadOnlySequence<byte>.Empty;
        }

        BufferSegment? first = null;
        BufferSegment? last = null;
        for (int offset = 0; offset < data.Length; offset += segmentSize)
        {
            int count = Math.Min(segmentSize, data.Length - offset);
            ReadOnlyMemory<byte> chunk = data.AsMemory(offset, count);
            if (first is null)
            {
                first = new BufferSegment(chunk);
                last = first;
            }
            else
            {
                last = last!.Append(chunk);
            }
        }

        return new ReadOnlySequence<byte>(first!, 0, last!, last!.Memory.Length);
    }

    private sealed class BufferSegment : ReadOnlySequenceSegment<byte>
    {
        public BufferSegment(ReadOnlyMemory<byte> memory)
        {
            Memory = memory;
        }

        public BufferSegment Append(ReadOnlyMemory<byte> memory)
        {
            BufferSegment next = new(memory)
            {
                RunningIndex = RunningIndex + Memory.Length,
            };
            Next = next;
            return next;
        }
    }

    private sealed class StringOnlyCustomTool : ICustomMcpTool
    {
        public string Name => "string_only";
        public string Description => "Fallback test tool.";
        public string InputSchemaJson => "{}";

        public Task<McpToolCallResult> ExecuteAsync(SessionId sessionId, string argumentsJson, CancellationToken ct = default) =>
            Task.FromResult(McpToolCallResult.Text($"{sessionId.Value}:{argumentsJson}"));
    }

    public sealed record ItemEntry(string Name);

    [GeneratedMcpToolPack]
    public static partial class FastPathToolPack
    {
        [McpTool("fast_echo", "Tests direct dictionary binding.")]
        public static McpToolCallResult FastEcho(
            SessionId sessionId,
            string label,
            int count,
            ItemEntry[] items) =>
            McpToolCallResult.Text($"{sessionId.Value}:{label}:{count}:{items.Length}");
    }
}

extern alias mcpgen;

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Mcp;
using mcpgen::AgentSdk.Mcp.SourceGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Session.Tests;

public sealed partial class McpSourceGeneratorAndZeroDomTests
{
    [Test]
    public async Task All_McpJsonContext_Dtos_Serialize_Identically_To_CanonicalizeJson()
    {
        DateTimeOffset ts = new(2026, 7, 28, 12, 34, 56, TimeSpan.Zero);

        InboxMessageItem inboxItem = new("m-1", "sender", ts, 2, "hello");
        ParallelTaskSpec taskSpec = new("scout", "find bugs", ["a.txt"], Fork: true);
        HumanQuestionOption option = new("opt-1", "Approve", "Ship it");
        ArtifactListItem artifactItem = new(42, "text/plain", "agent-a", "notes.txt", "abc123");

        (string Name, string DirectJson)[] cases =
        [
            ("BroadcastStatusResult", JsonSerializer.Serialize(new BroadcastStatusResult("running", ts), McpJsonContext.Default.BroadcastStatusResult)),
            ("CollaborationMessageResult", JsonSerializer.Serialize(new CollaborationMessageResult("delivered", "msg-1", 3), McpJsonContext.Default.CollaborationMessageResult)),
            ("InboxMessageItem", JsonSerializer.Serialize(inboxItem, McpJsonContext.Default.InboxMessageItem)),
            ("InboxMessagesEnvelope", JsonSerializer.Serialize(new InboxMessagesEnvelope([inboxItem]), McpJsonContext.Default.InboxMessagesEnvelope)),
            ("SpawnSubagentRequest", JsonSerializer.Serialize(new SpawnSubagentRequest("scout", "brief", ["r1"], "feat/x"), McpJsonContext.Default.SpawnSubagentRequest)),
            ("SpawnSubagentResult", JsonSerializer.Serialize(new SpawnSubagentResult("run-1", "sess-1"), McpJsonContext.Default.SpawnSubagentResult)),
            ("ForkSubagentResult", JsonSerializer.Serialize(new ForkSubagentResult("sess-fork"), McpJsonContext.Default.ForkSubagentResult)),
            ("ParallelTaskSpec", JsonSerializer.Serialize(taskSpec, McpJsonContext.Default.ParallelTaskSpec)),
            ("ParallelSpawnResult", JsonSerializer.Serialize(new ParallelSpawnResult("grp-1", ["c1", "c2"]), McpJsonContext.Default.ParallelSpawnResult)),
            ("HumanQuestionOption", JsonSerializer.Serialize(option, McpJsonContext.Default.HumanQuestionOption)),
            ("HumanGateYieldResult", JsonSerializer.Serialize(new HumanGateYieldResult("int-1", "waiting"), McpJsonContext.Default.HumanGateYieldResult)),
            ("BehaviorDecisionResult", JsonSerializer.Serialize(new BehaviorDecisionResult(true, "next", "err", ["GO"], "bp"), McpJsonContext.Default.BehaviorDecisionResult)),
            ("McpStatusSnapshot", JsonSerializer.Serialize(new McpStatusSnapshot(true, WorkerMcpServer.ProtocolVersion, 2, ["gh"]), McpJsonContext.Default.McpStatusSnapshot)),
            ("McpToolDefinition", JsonSerializer.Serialize(new McpToolDefinition("t", "desc", "{}"), McpJsonContext.Default.McpToolDefinition)),
            ("McpToolCallResult", JsonSerializer.Serialize(new McpToolCallResult("ok", IsError: false), McpJsonContext.Default.McpToolCallResult)),
            ("McpContentBlock.Text", JsonSerializer.Serialize(McpContentBlock.FromText("hi"), McpJsonContext.Default.McpContentBlock)),
            ("McpContentBlock.Image", JsonSerializer.Serialize(McpContentBlock.FromImage([1, 2, 3], "image/png"), McpJsonContext.Default.McpContentBlock)),
            ("McpToolCallResult.WithBlocks", JsonSerializer.Serialize(McpToolCallResult.Image([1, 2, 3], "image/png", captionText: "preview"), McpJsonContext.Default.McpToolCallResult)),
            ("WriteArtifactResult", JsonSerializer.Serialize(new WriteArtifactResult("art-1", 99, "deadbeef"), McpJsonContext.Default.WriteArtifactResult)),
            ("ReadArtifactResult", JsonSerializer.Serialize(new ReadArtifactResult("body", "text/plain", "deadbeef"), McpJsonContext.Default.ReadArtifactResult)),
            ("ArtifactListItem", JsonSerializer.Serialize(artifactItem, McpJsonContext.Default.ArtifactListItem)),
            ("ListArtifactsResult", JsonSerializer.Serialize(new ListArtifactsResult([artifactItem]), McpJsonContext.Default.ListArtifactsResult)),
        ];

        foreach ((string name, string directJson) in cases)
        {
            string canonical = DeterministicSchemaWriter.CanonicalizeJson(directJson);
            // DateTimeOffset converter writes '+' unescaped; Utf8JsonWriter (used by CanonicalizeJson) escapes '+' to '\u002B'.
            string expectedDirect = canonical.Replace("\\u002B", "+", StringComparison.Ordinal);
            await Assert.That(directJson).IsEqualTo(expectedDirect).Because($"DTO '{name}' must emit canonical ordinal key order in 1 pass.");
        }
    }

    [Test]
    public async Task Generated_BuiltIn_Schemas_Match_Canonical_Json_Byte_For_Byte()
    {
        (string Name, string Generated, string Expected)[] schemas =
        [
            ("broadcast_status", BuiltInMcpToolSchemas.BroadcastStatusInputSchemaJson,
                """{"additionalProperties":false,"properties":{"progressPct":{"maximum":100,"minimum":0,"type":"integer"},"status":{"type":"string"},"summary":{"type":"string"}},"required":["status","summary"],"type":"object"}"""),
            ("send_message", BuiltInMcpToolSchemas.SendMessageInputSchemaJson,
                """{"additionalProperties":false,"properties":{"content":{"type":"string"},"to":{"type":"string"},"urgent":{"default":false,"type":"boolean"}},"required":["content","to"],"type":"object"}"""),
            ("spawn_subagent", BuiltInMcpToolSchemas.SpawnSubagentInputSchemaJson,
                """{"additionalProperties":false,"properties":{"agent":{"type":"string"},"artifactRefs":{"items":{"type":"string"},"type":"array"},"branch":{"type":"string"},"brief":{"type":"string"}},"required":["agent","brief"],"type":"object"}"""),
            ("fork_subagent", BuiltInMcpToolSchemas.ForkSubagentInputSchemaJson,
                """{"additionalProperties":false,"properties":{"branchName":{"type":"string"},"taskPrompt":{"type":"string"}},"required":["branchName","taskPrompt"],"type":"object"}"""),
            ("spawn_parallel", BuiltInMcpToolSchemas.SpawnParallelInputSchemaJson,
                """{"additionalProperties":false,"properties":{"joinPolicy":{"enum":["all","quorum"],"type":"string"},"quorum":{"type":"integer"},"tasks":{"items":{"additionalProperties":false,"properties":{"agent":{"type":"string"},"artifactRefs":{"items":{"type":"string"},"type":"array"},"brief":{"type":"string"},"fork":{"default":false,"type":"boolean"}},"required":["agent","brief"],"type":"object"},"type":"array"}},"required":["joinPolicy","tasks"],"type":"object"}"""),
            ("await_subagents", BuiltInMcpToolSchemas.AwaitSubagentsInputSchemaJson,
                """{"additionalProperties":false,"properties":{"childIds":{"items":{"type":"string"},"type":"array"}},"required":["childIds"],"type":"object"}"""),
            ("ask_human", BuiltInMcpToolSchemas.AskHumanInputSchemaJson,
                """{"additionalProperties":false,"properties":{"allowFreeText":{"default":true,"type":"boolean"},"options":{"items":{"additionalProperties":false,"properties":{"description":{"type":"string"},"id":{"type":"string"},"label":{"type":"string"}},"required":["id","label"],"type":"object"},"type":"array"},"question":{"type":"string"}},"required":["question"],"type":"object"}"""),
            ("submit_plan", BuiltInMcpToolSchemas.SubmitPlanInputSchemaJson,
                """{"additionalProperties":false,"properties":{"planMarkdown":{"type":"string"},"taskDagJson":{"type":"string"},"title":{"type":"string"}},"required":["planMarkdown","title"],"type":"object"}"""),
            ("request_approval", BuiltInMcpToolSchemas.RequestApprovalInputSchemaJson,
                """{"additionalProperties":false,"properties":{"action":{"type":"string"},"detailsJson":{"type":"string"}},"required":["action","detailsJson"],"type":"object"}"""),
            ("choose_branch", BuiltInMcpToolSchemas.ChooseBranchInputSchemaJson,
                """{"additionalProperties":false,"properties":{"cue":{"type":"string"},"payloadJson":{"type":"string"}},"required":["cue"],"type":"object"}"""),
            ("write_artifact", BuiltInMcpToolSchemas.WriteArtifactInputSchemaJson,
                """{"additionalProperties":false,"properties":{"content":{"type":"string"},"contentType":{"type":"string"},"name":{"type":"string"}},"required":["content","contentType","name"],"type":"object"}"""),
            ("read_artifact", BuiltInMcpToolSchemas.ReadArtifactInputSchemaJson,
                """{"additionalProperties":false,"properties":{"name":{"type":"string"}},"required":["name"],"type":"object"}"""),
        ];

        foreach ((string name, string generated, string expected) in schemas)
        {
            await Assert.That(generated).IsEqualTo(expected).Because($"Schema '{name}' must match expected canonical JSON byte-for-byte.");
            await Assert.That(DeterministicSchemaWriter.CanonicalizeJson(generated)).IsEqualTo(generated);
        }
    }

    [Test]
    public async Task HeaderScanner_Handles_Id_Types_Params_Before_Method_And_Large_Arguments()
    {
        ParsedMcpRpcRequest strId = Scan("""{"jsonrpc":"2.0","id":"req-\"1\"","method":"tools/call","params":{"name":"my_tool","arguments":{"x":1}}}""");
        await Assert.That(strId.IsValid).IsTrue();
        await Assert.That(strId.Method).IsEqualTo("tools/call");
        await Assert.That(strId.IdRawJson).IsEqualTo("\"req-\\\"1\\\"\"");
        await Assert.That(strId.ToolName).IsEqualTo("my_tool");
        await Assert.That(strId.IsToolsList).IsFalse();

        ParsedMcpRpcRequest intId = Scan("""{"jsonrpc":"2.0","id":42,"method":"tools/list"}""");
        await Assert.That(intId.IsValid).IsTrue();
        await Assert.That(intId.IdRawJson).IsEqualTo("42");
        await Assert.That(intId.IsToolsList).IsTrue();
        await Assert.That(intId.ToolName).IsNull();

        ParsedMcpRpcRequest nullId = Scan("""{"jsonrpc":"2.0","id":null,"method":"initialize","params":{"name":"ignored"}}""");
        await Assert.That(nullId.IsValid).IsTrue();
        await Assert.That(nullId.IdRawJson).IsEqualTo("null");
        await Assert.That(nullId.ToolName).IsNull();

        ParsedMcpRpcRequest objId = Scan("""{"jsonrpc":"2.0","id":{"k":1},"method":"ping"}""");
        await Assert.That(objId.IsValid).IsTrue();
        await Assert.That(objId.IdRawJson).IsEqualTo("""{"k":1}""");

        string hugeArg = new('a', 1_048_576);
        ParsedMcpRpcRequest paramsFirst = Scan(
            "{\"params\":{\"arguments\":{\"blob\":\"" + hugeArg + "\"},\"name\":\"late_tool\"},\"id\":99,\"method\":\"tools/call\"}");
        await Assert.That(paramsFirst.IsValid).IsTrue();
        await Assert.That(paramsFirst.Method).IsEqualTo("tools/call");
        await Assert.That(paramsFirst.IdRawJson).IsEqualTo("99");
        await Assert.That(paramsFirst.ToolName).IsEqualTo("late_tool");

        byte[] withBom = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":7,"method":"tools/list"}""")];
        ParsedMcpRpcRequest bomParsed = McpJsonRpcHeaderScanner.ParseRequest(withBom);
        await Assert.That(bomParsed.IsValid).IsTrue();
        await Assert.That(bomParsed.IdRawJson).IsEqualTo("7");
        await Assert.That(bomParsed.IsToolsList).IsTrue();
    }

    [Test]
    public async Task HeaderScanner_Rejects_NonObject_And_Malformed_Json()
    {
        string[] invalid =
        [
            "",
            "[]",
            "\"str\"",
            "123",
            "null",
            "true",
            "{",
            """{"method":"tools/call","params":{"name":"x","arguments":{"a":""",
            """{"method":"tools/list"} trailing""",
        ];

        foreach (string payload in invalid)
        {
            ParsedMcpRpcRequest result = Scan(payload);
            await Assert.That(result.IsValid).IsFalse().Because($"Payload '{payload}' must be rejected.");
        }
    }

    [Test]
    public async Task Generated_Custom_Tool_Pack_Executes_With_Zero_Reflection()
    {
        IReadOnlyList<ICustomMcpTool> tools = SampleCustomToolPack.CreateCustomTools();
        await Assert.That(tools.Count).IsEqualTo(1);

        ICustomMcpTool tool = tools[0];
        await Assert.That(tool.Name).IsEqualTo("calc_score");
        await Assert.That(tool.InputSchemaJson).IsEqualTo(
            """{"additionalProperties":false,"properties":{"items":{"items":{"additionalProperties":false,"properties":{"label":{"type":"string"},"weight":{"type":"integer"}},"required":["label","weight"],"type":"object"},"type":"array"},"mode":{"enum":["sum","max"],"type":"string"},"scale":{"maximum":10,"minimum":1,"type":"integer"},"verbose":{"default":false,"type":"boolean"}},"required":["items","mode"],"type":"object"}""");

        McpToolCallResult ok = await tool.ExecuteAsync(
            new SessionId("sess-gen-1"),
            """{"mode":"sum","scale":2,"items":[{"label":"a","weight":3},{"label":"b","weight":4}]}""").ConfigureAwait(false);
        await Assert.That(ok.IsError).IsFalse();
        await Assert.That(ok.Content).IsEqualTo("sess-gen-1:sum:14:False");

        McpToolCallResult badRange = await tool.ExecuteAsync(
            new SessionId("sess-gen-1"),
            """{"mode":"sum","scale":99,"items":[{"label":"a","weight":3}]}""").ConfigureAwait(false);
        await Assert.That(badRange.IsError).IsTrue();
        await Assert.That(badRange.Content).Contains("between 1 and 10");

        McpToolCallResult badEnum = await tool.ExecuteAsync(
            new SessionId("sess-gen-1"),
            """{"mode":"avg","items":[{"label":"a","weight":3}]}""").ConfigureAwait(false);
        await Assert.That(badEnum.IsError).IsTrue();
        await Assert.That(badEnum.Content).Contains("sum, max");
    }

    [Test]
    public async Task Generated_Custom_Tool_Annotations_Emit_Static_Metadata_Only_When_Specified()
    {
        IReadOnlyList<ICustomMcpTool> tools = AnnotatedToolPack.CreateCustomTools();
        await Assert.That(tools.Count).IsEqualTo(3);

        ICustomMcpTool full = tools.Single(static t => string.Equals(t.Name, "inspect_state", StringComparison.Ordinal));
        await Assert.That(full.Annotations).IsNotNull();
        await Assert.That(ReferenceEquals(full.Annotations, full.Annotations)).IsTrue();
        await Assert.That(full.Annotations!.Title).IsEqualTo("Inspect State");
        await Assert.That(full.Annotations.ReadOnlyHint).IsTrue();
        await Assert.That(full.Annotations.DestructiveHint).IsFalse();
        await Assert.That(full.Annotations.IdempotentHint).IsTrue();
        await Assert.That(full.Annotations.OpenWorldHint).IsFalse();

        ICustomMcpTool partial = tools.Single(static t => string.Equals(t.Name, "write_state", StringComparison.Ordinal));
        await Assert.That(partial.Annotations).IsNotNull();
        await Assert.That(partial.Annotations!.Title).IsNull();
        await Assert.That(partial.Annotations.ReadOnlyHint).IsFalse();
        await Assert.That(partial.Annotations.DestructiveHint).IsNull();
        await Assert.That(partial.Annotations.IdempotentHint).IsNull();
        await Assert.That(partial.Annotations.OpenWorldHint).IsNull();

        ICustomMcpTool none = tools.Single(static t => string.Equals(t.Name, "plain_op", StringComparison.Ordinal));
        await Assert.That(none.Annotations).IsNull();
    }

    [Test]
    public async Task SourceGenerator_Emits_AGMCP001_AGMCP002_AGMCP003()
    {
        ImmutableArray<Diagnostic> d1 = RunGenerator(
            """
            using AgentSdk.Mcp;
            namespace Demo;
            [GeneratedMcpToolPack]
            public class NotPartial { }
            """);
        await Assert.That(d1.Any(static d => string.Equals(d.Id, "AGMCP001", StringComparison.Ordinal) && d.Severity == DiagnosticSeverity.Error)).IsTrue();

        ImmutableArray<Diagnostic> d2 = RunGenerator(
            """
            using AgentSdk.Mcp;
            namespace Demo;
            [GeneratedMcpToolPack]
            public static partial class DupPack
            {
                [McpTool("dup", "first")]
                public static void One() { }

                [McpTool("dup", "second")]
                public static void Two() { }
            }
            """);
        await Assert.That(d2.Any(static d => string.Equals(d.Id, "AGMCP002", StringComparison.Ordinal) && d.Severity == DiagnosticSeverity.Error)).IsTrue();

        ImmutableArray<Diagnostic> d3 = RunGenerator(
            """
            using System;
            using AgentSdk.Mcp;
            namespace Demo;
            [GeneratedMcpToolPack]
            public static partial class BadParamPack
            {
                [McpTool("bad", "bad param")]
                public static void Run(IntPtr handle) { }
            }
            """);
        await Assert.That(d3.Any(static d => string.Equals(d.Id, "AGMCP003", StringComparison.Ordinal) && d.Severity == DiagnosticSeverity.Error)).IsTrue();
    }

    private static ParsedMcpRpcRequest Scan(string json) =>
        McpJsonRpcHeaderScanner.ParseRequest(Encoding.UTF8.GetBytes(json));

    private static ImmutableArray<Diagnostic> RunGenerator(string source)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] references =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(GeneratedMcpToolPackAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(SessionId).Assembly.Location),
            MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location),
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            "GeneratorTestAssembly",
            [tree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(new McpToolPackSourceGenerator());
        driver = driver.RunGenerators(compilation);
        return driver.GetRunResult().Diagnostics;
    }

    public sealed record ScoreItem(string Label, int Weight);

    [GeneratedMcpToolPack]
    public static partial class SampleCustomToolPack
    {
        [McpTool("calc_score", "Computes a weighted score.")]
        public static Task<McpToolCallResult> CalcScoreAsync(
            SessionId sessionId,
            IReadOnlyList<ScoreItem> items,
            [McpToolParam(AllowedValues = ["sum", "max"])] string mode,
            [McpToolParam(Minimum = 1, Maximum = 10)] int? scale = null,
            bool verbose = false,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            int raw = string.Equals(mode, "max", StringComparison.Ordinal)
                ? items.Max(static i => i.Weight)
                : items.Sum(static i => i.Weight);
            int total = raw * (scale ?? 1);
            return Task.FromResult(McpToolCallResult.Text($"{sessionId.Value}:{mode}:{total}:{verbose}"));
        }
    }

    [GeneratedMcpToolPack]
    public static partial class AnnotatedToolPack
    {
        [McpTool(
            "inspect_state",
            "Reads current state.",
            Title = "Inspect State",
            ReadOnlyHint = true,
            DestructiveHint = false,
            IdempotentHint = true,
            OpenWorldHint = false)]
        public static McpToolCallResult InspectState() => McpToolCallResult.Text("ok");

        [McpTool("write_state", "Mutates state.", ReadOnlyHint = false)]
        public static McpToolCallResult WriteState() => McpToolCallResult.Text("written");

        [McpTool("plain_op", "No annotations.")]
        public static McpToolCallResult PlainOp() => McpToolCallResult.Text("plain");
    }
}

using System.Text;
using System.Text.Json;
using AgentSdk.Abstractions.Errors;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Harness;
using AgentSdk.Abstractions.Hosting;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Prompts;
using AgentSdk.Harness.Acp;
using AgentSdk.Harness.Antigravity;
using AgentSdk.Harness.Claude;
using AgentSdk.Hosting.Processes.Execution;
using AgentSdk.Hosting.Processes.Framing;
using AgentSdk.Hosting.Processes.Rpc;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Harness.Tests;

public sealed class MutationAndCoverageGapTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 23, 18, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Utf8LinePipeReader_Constructor_Validates_Stream_And_MaxLineBytes()
    {
        using MemoryStream stream = new();

        await Assert.That(() => new Utf8LinePipeReader(null!)).Throws<ArgumentNullException>();
        await Assert.That(() => new Utf8LinePipeReader(stream, maxLineBytes: 0)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => new Utf8LinePipeReader(stream, maxLineBytes: -1)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Utf8LinePipeReader_Handles_Empty_Stream_And_Whitespace_Lines()
    {
        using MemoryStream empty = new();
        List<TimestampedLine> none = await ReadAllLinesAsync(new Utf8LinePipeReader(empty)).ConfigureAwait(false);
        await Assert.That(none.Count).IsEqualTo(0);

        using MemoryStream mixed = new(Encoding.UTF8.GetBytes("\n \t \n\r\n\n"));
        List<TimestampedLine> lines = await ReadAllLinesAsync(new Utf8LinePipeReader(mixed)).ConfigureAwait(false);
        await Assert.That(lines.Count).IsEqualTo(4);
        await Assert.That(lines[0].Payload.Length).IsEqualTo(0);
        await Assert.That(Encoding.UTF8.GetString(lines[1].Payload.Span)).IsEqualTo(" \t ");
        await Assert.That(lines[2].Payload.Length).IsEqualTo(0);
        await Assert.That(lines[3].Payload.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Utf8LinePipeReader_Accepts_Exact_MaxLineBytes_Including_Cr_Before_Newline()
    {
        byte[][] chunks =
        [
            Encoding.UTF8.GetBytes("abcd\nefgh\r\nijkl\r"),
            Encoding.UTF8.GetBytes("\na\rb\n"),
        ];
        using ChunkedMemoryStream stream = new(chunks);
        List<TimestampedLine> lines = await ReadAllLinesAsync(new Utf8LinePipeReader(stream, maxLineBytes: 4)).ConfigureAwait(false);

        await Assert.That(lines.Count).IsEqualTo(4);
        await Assert.That(Encoding.UTF8.GetString(lines[0].Payload.Span)).IsEqualTo("abcd");
        await Assert.That(Encoding.UTF8.GetString(lines[1].Payload.Span)).IsEqualTo("efgh");
        await Assert.That(Encoding.UTF8.GetString(lines[2].Payload.Span)).IsEqualTo("ijkl");
        await Assert.That(Encoding.UTF8.GetString(lines[3].Payload.Span)).IsEqualTo("a\rb");
    }

    [Test]
    public async Task Utf8LinePipeReader_Rejects_Oversized_Line_With_Limit_Message()
    {
        using MemoryStream overWithNewline = new(Encoding.UTF8.GetBytes("12345\n"));
        AgentProtocolException? ex1 = await CaptureAsync<AgentProtocolException>(
            () => ReadAllLinesAsync(new Utf8LinePipeReader(overWithNewline, maxLineBytes: 4))).ConfigureAwait(false);
        await Assert.That(ex1).IsNotNull();
        await Assert.That(ex1!.Message).Contains("4", StringComparison.Ordinal);
        await Assert.That(ex1.Message).Contains("5", StringComparison.Ordinal);

        using ChunkedMemoryStream overSplit = new([Encoding.UTF8.GetBytes("12345"), Encoding.UTF8.GetBytes("\n")]);
        AgentProtocolException? ex2 = await CaptureAsync<AgentProtocolException>(
            () => ReadAllLinesAsync(new Utf8LinePipeReader(overSplit, maxLineBytes: 4))).ConfigureAwait(false);
        await Assert.That(ex2).IsNotNull();
        await Assert.That(ex2!.Message).Contains("5", StringComparison.Ordinal);

        using ChunkedMemoryStream overNoNewline = new([Encoding.UTF8.GetBytes("12345"), Encoding.UTF8.GetBytes("6")]);
        AgentProtocolException? ex3 = await CaptureAsync<AgentProtocolException>(
            () => ReadAllLinesAsync(new Utf8LinePipeReader(overNoNewline, maxLineBytes: 4))).ConfigureAwait(false);
        await Assert.That(ex3).IsNotNull();
        await Assert.That(ex3!.Message).Contains("4", StringComparison.Ordinal);
        await Assert.That(ex3.Message).Contains("without a newline terminator", StringComparison.Ordinal);
    }

    [Test]
    public async Task Utf8LinePipeReader_Unterminated_Eof_Tail_Enforces_Exact_Limit()
    {
        using MemoryStream exact = new(Encoding.UTF8.GetBytes("1234"));
        List<TimestampedLine> exactLines = await ReadAllLinesAsync(new Utf8LinePipeReader(exact, maxLineBytes: 4)).ConfigureAwait(false);
        await Assert.That(exactLines.Count).IsEqualTo(1);
        await Assert.That(Encoding.UTF8.GetString(exactLines[0].Payload.Span)).IsEqualTo("1234");

        using MemoryStream exactWithCr = new(Encoding.UTF8.GetBytes("1234\r"));
        List<TimestampedLine> crLines = await ReadAllLinesAsync(new Utf8LinePipeReader(exactWithCr, maxLineBytes: 4)).ConfigureAwait(false);
        await Assert.That(crLines.Count).IsEqualTo(1);
        await Assert.That(Encoding.UTF8.GetString(crLines[0].Payload.Span)).IsEqualTo("1234");

        using MemoryStream tooLong = new(Encoding.UTF8.GetBytes("12345"));
        AgentProtocolException? ex = await CaptureAsync<AgentProtocolException>(
            () => ReadAllLinesAsync(new Utf8LinePipeReader(tooLong, maxLineBytes: 4))).ConfigureAwait(false);
        await Assert.That(ex).IsNotNull();
        await Assert.That(ex!.Message).Contains("4", StringComparison.Ordinal);
        await Assert.That(ex.Message).Contains("5", StringComparison.Ordinal);
    }

    [Test]
    public async Task Utf8LinePipeReader_Early_Break_And_Cancellation_Complete_Cleanly()
    {
        using MemoryStream stream = new(Encoding.UTF8.GetBytes("first\nsecond\nthird\n"));
        Utf8LinePipeReader reader = new(stream);
        List<string> collected = [];
        await foreach (TimestampedLine line in reader.ReadLinesAsync().ConfigureAwait(false))
        {
            collected.Add(Encoding.UTF8.GetString(line.Payload.Span));
            break;
        }

        await Assert.That(collected.Count).IsEqualTo(1);
        await Assert.That(collected[0]).IsEqualTo("first");

        using CancellationTokenSource cts = new();
        await cts.CancelAsync().ConfigureAwait(false);
        using MemoryStream stream2 = new(Encoding.UTF8.GetBytes("a\n"));
        await Assert.That(async () => await ReadAllLinesAsync(new Utf8LinePipeReader(stream2), cts.Token).ConfigureAwait(false))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task JsonRpc_Constructor_Validation_Dispose_Idempotency_And_Method_Guards()
    {
        await Assert.That(() => new JsonRpcConnection(null!)).Throws<ArgumentNullException>();

        RecordingLineWriter writer = new();
        JsonRpcConnection rpc = new(writer);
        await Assert.That(async () => await rpc.SendRequestAsync(string.Empty).ConfigureAwait(false)).Throws<ArgumentException>();
        await Assert.That(async () => await rpc.SendRequestAsync("   ").ConfigureAwait(false)).Throws<ArgumentException>();
        await Assert.That(async () => await rpc.SendNotificationAsync(string.Empty).ConfigureAwait(false)).Throws<ArgumentException>();
        await Assert.That(async () => await rpc.SendNotificationAsync("   ").ConfigureAwait(false)).Throws<ArgumentException>();
        await Assert.That(() => rpc.FailAllPending(null!)).Throws<ArgumentNullException>();

        Task<JsonElement> pending = rpc.SendRequestAsync("in/flight");
        await Assert.That(rpc.PendingRequestCount).IsEqualTo(1);
        rpc.Dispose();
        rpc.Dispose();

        await Assert.That(rpc.PendingRequestCount).IsEqualTo(0);
        _ = await CaptureFaultAsync<ObjectDisposedException>(pending).ConfigureAwait(false);
        await Assert.That(async () => await rpc.SendRequestAsync("after").ConfigureAwait(false)).Throws<ObjectDisposedException>();
        await Assert.That(async () => await rpc.SendNotificationAsync("after").ConfigureAwait(false)).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task JsonRpc_Send_Params_WriteFailure_Cancel_And_Response_Variants()
    {
        ThrowingLineWriter throwingWriter = new(new IOException("broken pipe"));
        using JsonRpcConnection failRpc = new(throwingWriter);
        await Assert.That(async () => await failRpc.SendRequestAsync("ping").ConfigureAwait(false)).Throws<IOException>();
        await Assert.That(failRpc.PendingRequestCount).IsEqualTo(0);

        RecordingLineWriter writer = new();
        using JsonRpcConnection rpc = new(writer);
        await rpc.SendNotificationAsync("notify/bare").ConfigureAwait(false);
        using (JsonDocument bareDoc = JsonDocument.Parse(writer.Frames[0]))
        {
            await Assert.That(bareDoc.RootElement.TryGetProperty("params", out _)).IsFalse();
        }

        Task<JsonElement> nullResultTask = rpc.SendRequestAsync("call/null");
        long id1 = ReadRequestId(writer.Frames[1]);
        using (JsonDocument reqDoc = JsonDocument.Parse(writer.Frames[1]))
        {
            await Assert.That(reqDoc.RootElement.TryGetProperty("params", out _)).IsFalse();
        }

        await rpc.ProcessInboundLineAsync(Utf8($$"""{"jsonrpc":"2.0","id":{{id1}},"result":null}""")).ConfigureAwait(false);
        JsonElement nullResult = await nullResultTask.ConfigureAwait(false);
        await Assert.That(nullResult.ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(rpc.PendingRequestCount).IsEqualTo(0);

        using CancellationTokenSource cts = new();
        Task<JsonElement> cancelTask = rpc.SendRequestAsync("call/cancel", ct: cts.Token);
        await cts.CancelAsync().ConfigureAwait(false);
        _ = await CaptureFaultAsync<OperationCanceledException>(cancelTask).ConfigureAwait(false);
        await Assert.That(rpc.PendingRequestCount).IsEqualTo(0);
    }

    [Test]
    public async Task JsonRpc_Rejects_Invalid_Roots_NonString_Method_And_Ignores_Unknown_Ids()
    {
        RecordingLineWriter writer = new();
        using JsonRpcConnection rpc = new(writer);

        string[] invalidFrames = ["{bad", "42", "\"text\"", "true", "null", "[1,2]", """{"jsonrpc":"2.0","method":123}""", """{"jsonrpc":"2.0"}"""];
        foreach (string frame in invalidFrames)
        {
            await Assert.That(async () => await rpc.ProcessInboundLineAsync(Utf8(frame)).ConfigureAwait(false))
                .Throws<AgentProtocolException>();
        }

        Task<JsonElement> realPending = rpc.SendRequestAsync("keep/me");
        await rpc.ProcessInboundLineAsync(Utf8("""{"jsonrpc":"2.0","id":999,"result":{}}""")).ConfigureAwait(false);
        await rpc.ProcessInboundLineAsync(Utf8("""{"jsonrpc":"2.0","id":"999","result":{}}""")).ConfigureAwait(false);
        await rpc.ProcessInboundLineAsync(Utf8("""{"jsonrpc":"2.0","id":"not-a-number","result":{}}""")).ConfigureAwait(false);
        await rpc.ProcessInboundLineAsync(Utf8("""{"jsonrpc":"2.0","id":true,"result":{}}""")).ConfigureAwait(false);
        await rpc.ProcessInboundLineAsync(Utf8("""{"jsonrpc":"2.0","id":null,"result":{}}""")).ConfigureAwait(false);
        await Assert.That(rpc.PendingRequestCount).IsEqualTo(1);

        long id = ReadRequestId(writer.Frames[0]);
        await rpc.ProcessInboundLineAsync(Utf8($$"""{"jsonrpc":"2.0","id":{{id}},"result":{"ok":true} }""")).ConfigureAwait(false);
        JsonElement ok = await realPending.ConfigureAwait(false);
        await Assert.That(ok.GetProperty("ok").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task JsonRpc_Inbound_Notifications_Requests_Errors_And_Cancellation()
    {
        RecordingLineWriter writer = new();
        JsonElement? seenNotifyParams = null;
        JsonElement? seenReqParams = null;
        DelegateRequestHandler handler = new((method, parameters, ct) =>
        {
            seenReqParams = parameters;
            if (string.Equals(method, "empty", StringComparison.Ordinal))
            {
                return ValueTask.FromResult(ReadOnlyMemory<byte>.Empty);
            }

            if (string.Equals(method, "rpcerr", StringComparison.Ordinal))
            {
                throw new JsonRpcException(new JsonRpcError(-32010, "no data"), method);
            }

            throw new OperationCanceledException(ct);
        });

        using JsonRpcConnection rpc = new(writer, handler, (_, p, _) =>
        {
            seenNotifyParams = p;
            return ValueTask.CompletedTask;
        });

        await rpc.ProcessInboundLineAsync(Utf8("""{"jsonrpc":"2.0","method":"ping"}""")).ConfigureAwait(false);
        await Assert.That(seenNotifyParams!.Value.ValueKind).IsEqualTo(JsonValueKind.Object);

        await rpc.ProcessInboundLineAsync(Utf8("""{"jsonrpc":"2.0","id":1,"method":"empty"}""")).ConfigureAwait(false);
        await Assert.That(seenReqParams!.Value.ValueKind).IsEqualTo(JsonValueKind.Object);
        using (JsonDocument emptyResp = JsonDocument.Parse(writer.Frames[0]))
        {
            await Assert.That(emptyResp.RootElement.GetProperty("result").ValueKind).IsEqualTo(JsonValueKind.Null);
        }

        await rpc.ProcessInboundLineAsync(Utf8("""{"jsonrpc":"2.0","id":2,"method":"rpcerr"}""")).ConfigureAwait(false);
        using (JsonDocument errResp = JsonDocument.Parse(writer.Frames[1]))
        {
            await Assert.That(errResp.RootElement.GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32010);
            await Assert.That(errResp.RootElement.GetProperty("error").TryGetProperty("data", out _)).IsFalse();
        }

        using CancellationTokenSource cts = new();
        await cts.CancelAsync().ConfigureAwait(false);
        await Assert.That(async () =>
            await rpc.ProcessInboundLineAsync(Utf8("""{"jsonrpc":"2.0","id":3,"method":"cancel"}"""), cts.Token).ConfigureAwait(false))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task JsonRpc_Error_Response_Fallbacks_And_Missing_Result_Fault_Pending()
    {
        RecordingLineWriter writer = new();
        using JsonRpcConnection rpc = new(writer);

        string[] errorCases =
        [
            """{"code":-32005,"message":"bad input"}""",
            """{"code":-32006}""",
            """{"code":-32007,"message":42}""",
            """{"message":"missing code"}""",
            """{"code":"not-int","message":"bad code"}""",
        ];
        (int Code, string Message)[] expected =
        [
            (-32005, "bad input"),
            (-32006, "Unknown JSON-RPC error."),
            (-32007, "Unknown JSON-RPC error."),
            (-32603, "missing code"),
            (-32603, "bad code"),
        ];

        for (int i = 0; i < errorCases.Length; i++)
        {
            Task<JsonElement> pending = rpc.SendRequestAsync($"err-{i}");
            long id = ReadRequestId(writer.Frames[i]);
            await rpc.ProcessInboundLineAsync(Utf8($$"""{"jsonrpc":"2.0","id":{{id}},"error":{{errorCases[i]}} }""")).ConfigureAwait(false);
            JsonRpcException? ex = await CaptureFaultAsync<JsonRpcException>(pending).ConfigureAwait(false);
            await Assert.That(ex!.Error.Code).IsEqualTo(expected[i].Code);
            await Assert.That(ex.Error.Message).IsEqualTo(expected[i].Message);
        }

        Task<JsonElement> nonObjectErr = rpc.SendRequestAsync("non-obj");
        long idA = ReadRequestId(writer.Frames[^1]);
        await rpc.ProcessInboundLineAsync(Utf8($$"""{"jsonrpc":"2.0","id":{{idA}},"error":"oops"}""")).ConfigureAwait(false);
        _ = await CaptureFaultAsync<AgentProtocolException>(nonObjectErr).ConfigureAwait(false);

        Task<JsonElement> missingResult = rpc.SendRequestAsync("missing-result");
        long idB = ReadRequestId(writer.Frames[^1]);
        await rpc.ProcessInboundLineAsync(Utf8($$"""{"jsonrpc":"2.0","id":{{idB}} }""")).ConfigureAwait(false);
        AgentProtocolException? missingEx = await CaptureFaultAsync<AgentProtocolException>(missingResult).ConfigureAwait(false);
        await Assert.That(missingEx!.Message).Contains("missing-result", StringComparison.Ordinal);
    }

    [Test]
    public async Task ExecutableResolver_Covers_Validation_Candidates_SearchPath_And_Missing()
    {
        await Assert.That(() => ExecutableResolver.Resolve(AgentProviderId.Claude, string.Empty)).Throws<ArgumentException>();
        await Assert.That(() => ExecutableResolver.Resolve(AgentProviderId.Claude, "   ")).Throws<ArgumentException>();

        string tempDir = Path.Combine(Path.GetTempPath(), $"agentsdk-exec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string exeName = OperatingSystem.IsWindows() ? "tool.cmd" : "tool";
            string exePath = Path.Combine(tempDir, exeName);
            await File.WriteAllTextAsync(exePath, "#!/bin/sh\necho ok\n").ConfigureAwait(false);
            string? nonExePath = null;
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(exePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                nonExePath = Path.Combine(tempDir, "not-exec");
                await File.WriteAllTextAsync(nonExePath, "nope").ConfigureAwait(false);
                File.SetUnixFileMode(nonExePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            string resolvedDirect = ExecutableResolver.Resolve(AgentProviderId.Claude, exePath);
            await Assert.That(resolvedDirect).IsEqualTo(Path.GetFullPath(exePath));

            string[] candidates = ["   ", nonExePath ?? Path.Combine(tempDir, "missing"), exePath];
            string resolvedCandidate = ExecutableResolver.Resolve(AgentProviderId.Claude, "missing-name", candidates, searchPath: string.Empty);
            await Assert.That(resolvedCandidate).IsEqualTo(Path.GetFullPath(exePath));

            string resolvedPath = ExecutableResolver.Resolve(AgentProviderId.Claude, exeName, candidatePaths: null, searchPath: tempDir);
            await Assert.That(resolvedPath).IsEqualTo(Path.GetFullPath(exePath));

            CliNotFoundException? missing = CaptureSync<CliNotFoundException>(
                () => ExecutableResolver.Resolve(AgentProviderId.Grok, "definitely-missing-cli", [], searchPath: tempDir));
            await Assert.That(missing).IsNotNull();
            await Assert.That(missing!.Provider).IsEqualTo(AgentProviderId.Grok);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public async Task ExecutableResolver_ExplicitPath_NeverFallsBack_And_PrefersRealBinaryOverHomeShim()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"agentsdk-exec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string shimDir = Path.Combine(tempDir, "shim-bin");
            string realDir = Path.Combine(tempDir, "real-bin");
            Directory.CreateDirectory(shimDir);
            Directory.CreateDirectory(realDir);

            string exeName = OperatingSystem.IsWindows() ? "tool.exe" : "tool";
            string realPath = Path.Combine(realDir, exeName);
            await File.WriteAllTextAsync(realPath, "binary-stub").ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    realPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            string missingRooted = Path.Combine(tempDir, "does-not-exist", exeName);
            CliNotFoundException? explicitMissing = CaptureSync<CliNotFoundException>(
                () => ExecutableResolver.Resolve(AgentProviderId.Claude, missingRooted, [realPath], searchPath: realDir));
            await Assert.That(explicitMissing).IsNotNull();

            if (!OperatingSystem.IsWindows())
            {
                string shimPath = Path.Combine(shimDir, exeName);
                await File.WriteAllTextAsync(shimPath, "#!/bin/bash\nexec \"$HOME/.local/bin/tool\" \"$@\"\n").ConfigureAwait(false);
                File.SetUnixFileMode(
                    shimPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

                string searchPath = string.Concat(shimDir, Path.PathSeparator, realDir);
                string resolved = ExecutableResolver.Resolve(AgentProviderId.Claude, exeName, candidatePaths: null, searchPath: searchPath);
                await Assert.That(resolved).IsEqualTo(Path.GetFullPath(realPath));

                // When only the shim exists on PATH, fall back to the shim instead of throwing.
                string resolvedFallback = ExecutableResolver.Resolve(AgentProviderId.Claude, exeName, candidatePaths: null, searchPath: shimDir);
                await Assert.That(resolvedFallback).IsEqualTo(Path.GetFullPath(shimPath));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Test]
    public async Task AcpBase_MapCanonicalToolKind_Covers_All_Branches()
    {
        using TestAcpHarness harness = await TestAcpHarness.CreateAsync(CreateSpec("acp-tools")).ConfigureAwait(false);
        (string Raw, CanonicalToolKind Expected)[] cases =
        [
            (string.Empty, CanonicalToolKind.Unknown),
            ("   ", CanonicalToolKind.Unknown),
            ("mcp__server__ping", CanonicalToolKind.McpTool),
            ("read_document", CanonicalToolKind.FileRead),
            ("view_source", CanonicalToolKind.FileRead),
            ("grep_code", CanonicalToolKind.FileSearch),
            ("glob_files", CanonicalToolKind.FileSearch),
            ("find_item", CanonicalToolKind.FileSearch),
            ("search_files", CanonicalToolKind.FileSearch),
            ("web_search", CanonicalToolKind.WebSearch),
            ("write_file", CanonicalToolKind.FileWrite),
            ("edit_file", CanonicalToolKind.FileWrite),
            ("delete_file", CanonicalToolKind.FileWrite),
            ("move_file", CanonicalToolKind.FileWrite),
            ("patch_file", CanonicalToolKind.FileWrite),
            ("shell_cmd", CanonicalToolKind.ShellExec),
            ("bash_run", CanonicalToolKind.ShellExec),
            ("exec_proc", CanonicalToolKind.ShellExec),
            ("run_command", CanonicalToolKind.ShellExec),
            ("open_terminal", CanonicalToolKind.ShellExec),
            ("fetch_url", CanonicalToolKind.WebFetch),
            ("opaque_tool", CanonicalToolKind.Unknown),
        ];

        foreach ((string raw, CanonicalToolKind expected) in cases)
        {
            await Assert.That(harness.Connection.ExposeMapCanonicalToolKind(raw)).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task AcpBase_NegotiateCapabilities_Covers_Missing_SnakeCase_And_LoadSession()
    {
        using TestAcpHarness harness = await TestAcpHarness.CreateAsync(CreateSpec("acp-caps")).ConfigureAwait(false);
        AgentCapabilities staticCaps = harness.Driver.StaticCapabilities;

        using JsonDocument noCaps = JsonDocument.Parse("{}");
        await Assert.That(harness.Connection.ExposeNegotiateCapabilities(noCaps.RootElement)).IsEqualTo(staticCaps);

        using JsonDocument snakeCaps = JsonDocument.Parse(
            """{"agentCapabilities":{"prompt_capabilities":{"image":false,"audio":true},"mcp_capabilities":{"http":false},"load_session":true,"session_capabilities":{"load":{},"fork":true}}}""");
        AgentCapabilities negotiatedSnake = harness.Connection.ExposeNegotiateCapabilities(snakeCaps.RootElement);
        await Assert.That(negotiatedSnake.SupportsImages).IsFalse();
        await Assert.That(negotiatedSnake.SupportsAudio).IsTrue();
        await Assert.That(negotiatedSnake.SupportsHttpMcp).IsFalse();
        await Assert.That(negotiatedSnake.SupportsResume).IsTrue();
        await Assert.That(negotiatedSnake.SupportsFork).IsTrue();

        using JsonDocument loadTrue = JsonDocument.Parse("""{"agentCapabilities":{"loadSession":true}}""");
        await Assert.That(harness.Connection.ExposeNegotiateCapabilities(loadTrue.RootElement).SupportsResume).IsTrue();

        using JsonDocument loadFalse = JsonDocument.Parse("""{"agentCapabilities":{"loadSession":false}}""");
        await Assert.That(harness.Connection.ExposeNegotiateCapabilities(loadFalse.RootElement).SupportsResume).IsFalse();

        // session_capabilities above omitted "close", so CloseAsync must not transmit session/close.
        await CompleteAcpHandshakeAsync(harness, snakeCaps.RootElement.GetRawText(), "v-noclose").ConfigureAwait(false);
        int writesBeforeClose = harness.Writer.Lines.Count;
        await harness.Connection.CloseAsync().ConfigureAwait(false);
        await Assert.That(harness.Writer.Lines.Count).IsEqualTo(writesBeforeClose);
    }

    [Test]
    public async Task AcpBase_Lifecycle_CancelTurn_Close_Dispose_Idempotency_And_Duplicate_Line()
    {
        using TestAcpHarness harness = await TestAcpHarness.CreateAsync(CreateSpec("acp-life")).ConfigureAwait(false);
        await CompleteAcpHandshakeAsync(
            harness,
            """{"_meta":{"agentVersion":"2.3.4"},"agentCapabilities":{"sessionCapabilities":{"close":{}}}}""",
            "v-life").ConfigureAwait(false);
        await Assert.That(harness.Connection.ExposeAgentVersion).IsEqualTo("2.3.4");

        IReadOnlyList<AgentEvent> duplicate = await harness.FeedAsync(1, "{}").ConfigureAwait(false);
        await Assert.That(duplicate.Count).IsEqualTo(0);

        await harness.Connection.CloseAsync().ConfigureAwait(false);
        int writesAfterFirstClose = harness.Writer.Lines.Count;
        await Assert.That(harness.Writer.Lines[^1]).Contains("session/close", StringComparison.Ordinal);

        await harness.Connection.CloseAsync().ConfigureAwait(false);
        await Assert.That(harness.Writer.Lines.Count).IsEqualTo(writesAfterFirstClose);

        await harness.Connection.CancelTurnAsync().ConfigureAwait(false);
        await Assert.That(harness.Writer.Lines.Count).IsEqualTo(writesAfterFirstClose);

        await Assert.That(async () =>
            await harness.Connection.SendPromptAsync(new PromptInput([new TextContentBlock("hi")]), "k").ConfigureAwait(false))
            .Throws<InvalidOperationException>();

        harness.Connection.Dispose();
        harness.Connection.Dispose();

        RecordingLineWriter emptyWriter = new();
        using JsonRpcConnection emptyRpc = new(emptyWriter);
        using TestAcpConnection emptySessionConn = new(
            CreateSpec("acp-empty-vendor") with { VendorSessionId = string.Empty },
            emptyRpc,
            new StaticPermissionCallback(allowed: true),
            harness.Driver.StaticCapabilities,
            new FakeTimeProvider(BaseTime),
            []);
        await emptySessionConn.CancelTurnAsync().ConfigureAwait(false);
        await Assert.That(emptyWriter.Lines.Count).IsEqualTo(0);
    }

    [Test]
    public async Task AcpBase_OnProcessExit_During_Active_And_Cancelled_Turn_Finalizes_Items()
    {
        using TestAcpHarness active = await TestAcpHarness.CreateAsync(CreateSpec("acp-exit-1")).ConfigureAwait(false);
        await CompleteAcpHandshakeAsync(active, """{"agentInfo":{"version":"1.2.3"}}""", "v-exit-1").ConfigureAwait(false);
        await Assert.That(active.Connection.ExposeAgentVersion).IsEqualTo("1.2.3");
        await active.Connection.SendPromptAsync(new PromptInput([new TextContentBlock("go")]), "k1").ConfigureAwait(false);
        await active.FeedAsync(3, """{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"agent_thought_chunk","content":{"text":"hmm"}}}}""").ConfigureAwait(false);
        await active.FeedAsync(4, """{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"agent_message_chunk","content":{"text":"part"}}}}""").ConfigureAwait(false);

        IReadOnlyList<AgentEvent> exitEvents = active.Connection.OnProcessExit(new ProcessExitInfo(137, ProcessExitReason.Crash, "crash"));
        await Assert.That(exitEvents.OfType<TranscriptItemEvent>().Any(static e => string.Equals(e.Kind, "thinking", StringComparison.Ordinal) && e.IsCompleted)).IsTrue();
        await Assert.That(exitEvents.OfType<TranscriptItemEvent>().Any(static e => string.Equals(e.Kind, "assistant_text", StringComparison.Ordinal) && e.IsCompleted)).IsTrue();
        await Assert.That(exitEvents.OfType<TurnEvent>().Single().Outcome).IsEqualTo(TurnOutcome.ProcessExit);
        await Assert.That(exitEvents.OfType<AgentProcessEvent>().Single().ExitCode).IsEqualTo(137);

        using TestAcpHarness cancelled = await TestAcpHarness.CreateAsync(CreateSpec("acp-exit-2")).ConfigureAwait(false);
        await CompleteAcpHandshakeAsync(cancelled, "{}", "v-exit-2").ConfigureAwait(false);
        await cancelled.Connection.SendPromptAsync(new PromptInput([new TextContentBlock("go")]), "k2").ConfigureAwait(false);
        await cancelled.Connection.CancelTurnAsync().ConfigureAwait(false);
        IReadOnlyList<AgentEvent> cancelExit = cancelled.Connection.OnProcessExit(new ProcessExitInfo(-9, ProcessExitReason.Signaled, "killed"));
        await Assert.That(cancelExit.OfType<TurnEvent>().Single().Outcome).IsEqualTo(TurnOutcome.Interrupted);
    }

    [Test]
    public async Task AcpBase_Updates_StopReasons_UsageUpdate_And_Permission_Fallbacks()
    {
        using TestAcpHarness harness = await TestAcpHarness.CreateAsync(CreateSpec("acp-upd"), allowPermissions: false).ConfigureAwait(false);
        await CompleteAcpHandshakeAsync(harness, "{}", "v-upd").ConfigureAwait(false);
        await harness.Connection.SendPromptAsync(new PromptInput([new TextContentBlock("run")]), "k1").ConfigureAwait(false);

        IReadOnlyList<AgentEvent> thoughtEvents = await harness.FeedAsync(3, """{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"agent_thought_chunk","content":{"text":"plan"}}}}""").ConfigureAwait(false);
        await Assert.That(thoughtEvents.OfType<TranscriptItemEvent>().Count()).IsEqualTo(0);
        ContentDeltaEvent thoughtDelta1 = thoughtEvents.OfType<ContentDeltaEvent>().Single();
        await Assert.That(thoughtDelta1.Sequence).IsEqualTo(0UL);
        await Assert.That(thoughtDelta1.Kind).IsEqualTo(ContentDeltaKind.Thinking);
        await Assert.That(thoughtDelta1.ByteOffset).IsEqualTo(0UL);
        await Assert.That(thoughtDelta1.DeltaText).IsEqualTo("plan");

        IReadOnlyList<AgentEvent> thoughtEvents2 = await harness.FeedAsync(4, """{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"agent_thought_chunk","content":{"text":"-α"}}}}""").ConfigureAwait(false);
        ContentDeltaEvent thoughtDelta2 = thoughtEvents2.OfType<ContentDeltaEvent>().Single();
        await Assert.That(thoughtDelta2.Kind).IsEqualTo(ContentDeltaKind.Thinking);
        await Assert.That(thoughtDelta2.ByteOffset).IsEqualTo(4UL);

        IReadOnlyList<AgentEvent> msgEvents = await harness.FeedAsync(5, """{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"agent_message_chunk","content":{"text":"ok"}}}}""").ConfigureAwait(false);
        await Assert.That(msgEvents.OfType<ContentDeltaEvent>().Single().Kind).IsEqualTo(ContentDeltaKind.Text);

        await harness.FeedAsync(6, """{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"tool_call","toolCallId":"t1","name":"shell_exec"}}}""").ConfigureAwait(false);
        IReadOnlyList<AgentEvent> inProg = await harness.FeedAsync(7, """{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"in_progress"}}}""").ConfigureAwait(false);
        await Assert.That(inProg.Count).IsEqualTo(0);

        IReadOnlyList<AgentEvent> failed = await harness.FeedAsync(8, """{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"failed","rawOutput":"boom"}}}""").ConfigureAwait(false);
        TranscriptItemEvent failedItem = failed.OfType<TranscriptItemEvent>().Single();
        await Assert.That(failedItem.IsError).IsTrue();
        await Assert.That(failedItem.ToolName).IsEqualTo("shell_exec");

        IReadOnlyList<AgentEvent> usageEvents = await harness.FeedAsync(9, """{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"usage_update","inputTokens":12,"outputTokens":3}}}""").ConfigureAwait(false);
        await Assert.That(usageEvents.OfType<UsageObservedEvent>().Single().IsTurnTotal).IsFalse();

        await harness.FeedAsync(10, """{"jsonrpc":"2.0","id":77,"method":"unsupported/op"}""").ConfigureAwait(false);
        await Assert.That(harness.Writer.Lines[^1]).Contains("-32601", StringComparison.Ordinal);

        await harness.FeedAsync(11, """{"jsonrpc":"2.0","id":78,"method":"session/request_permission","params":{"toolCall":{"toolCallId":"p1","title":"bash"},"options":[{"optionId":"opt-deny","kind":"reject_once"}]}}""").ConfigureAwait(false);
        await Assert.That(harness.Writer.Lines[^1]).Contains("opt-deny", StringComparison.Ordinal);

        long p1Id = ReadRequestId(harness.Writer.Lines.First(static l => l.Contains("session/prompt", StringComparison.Ordinal)));
        IReadOnlyList<AgentEvent> maxTok = await harness.FeedAsync(12, $$"""{"jsonrpc":"2.0","id":{{p1Id}},"result":{"stopReason":"max_tokens"} }""").ConfigureAwait(false);
        TranscriptItemEvent finalizedThinking = maxTok.OfType<TranscriptItemEvent>().Single(static e => string.Equals(e.Kind, "thinking", StringComparison.Ordinal));
        await Assert.That(finalizedThinking.IsCompleted).IsTrue();
        await Assert.That(finalizedThinking.Text).IsEqualTo("plan-α");
        await Assert.That(maxTok.OfType<TurnEvent>().Single().Outcome).IsEqualTo(TurnOutcome.MaxTurns);

        await harness.Connection.SendPromptAsync(new PromptInput([new TextContentBlock("run2")]), "k2").ConfigureAwait(false);
        long p2Id = ReadRequestId(harness.Writer.Lines.Last(static l => l.Contains("session/prompt", StringComparison.Ordinal)));
        IReadOnlyList<AgentEvent> resetThought = await harness.FeedAsync(13, """{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"agent_thought_chunk","content":{"text":"next"}}}}""").ConfigureAwait(false);
        await Assert.That(resetThought.OfType<ContentDeltaEvent>().Single().ByteOffset).IsEqualTo(0UL);
        await Assert.That((await harness.FeedAsync(14, $$"""{"jsonrpc":"2.0","id":{{p2Id}},"result":{"stopReason":"max_turn_requests"} }""").ConfigureAwait(false)).OfType<TurnEvent>().Single().Outcome).IsEqualTo(TurnOutcome.MaxTurns);
    }

    [Test]
    [Arguments("refusal")]
    [Arguments("content_filter")]
    public async Task AcpBase_StopReason_Refusal_And_ContentFilter_Map_To_TurnOutcome_Refusal(string stopReason)
    {
        using TestAcpHarness harness = await TestAcpHarness.CreateAsync(CreateSpec($"acp-refusal-{stopReason}")).ConfigureAwait(false);
        await CompleteAcpHandshakeAsync(harness, "{}", "v-refusal").ConfigureAwait(false);
        await harness.Connection.SendPromptAsync(new PromptInput([new TextContentBlock("prompt")]), "k-ref").ConfigureAwait(false);
        long promptId = ReadRequestId(harness.Writer.Lines.Last(static l => l.Contains("session/prompt", StringComparison.Ordinal)));

        IReadOnlyList<AgentEvent> events = await harness
            .FeedAsync(3, $$"""{"jsonrpc":"2.0","id":{{promptId}},"result":{"stopReason":"{{stopReason}}"} }""")
            .ConfigureAwait(false);
        TurnEvent turn = events.OfType<TurnEvent>().Single();
        await Assert.That(turn.Outcome).IsEqualTo(TurnOutcome.Refusal);
        await Assert.That(turn.StopReason).IsEqualTo(stopReason);
    }

    private static readonly string[] ExpectedRpcErrors = ["backend failure"];

    [Test]
    public async Task AcpBase_JsonRpcException_Populates_TurnEvent_Errors()
    {
        using TestAcpHarness harness = await TestAcpHarness.CreateAsync(CreateSpec("acp-rpc-errors")).ConfigureAwait(false);
        await CompleteAcpHandshakeAsync(harness, "{}", "v-err").ConfigureAwait(false);
        await harness.Connection.SendPromptAsync(new PromptInput([new TextContentBlock("prompt")]), "k-err").ConfigureAwait(false);
        long promptId = ReadRequestId(harness.Writer.Lines.Last(static l => l.Contains("session/prompt", StringComparison.Ordinal)));

        IReadOnlyList<AgentEvent> events = await harness
            .FeedAsync(3, $$"""{"jsonrpc":"2.0","id":{{promptId}},"error":{"code":-32603,"message":"backend failure"} }""")
            .ConfigureAwait(false);
        TurnEvent turn = events.OfType<TurnEvent>().Single();
        await Assert.That(turn.Outcome).IsEqualTo(TurnOutcome.Error);
        await Assert.That(turn.Errors).IsEquivalentTo(ExpectedRpcErrors);
    }

    [Test]
    public async Task HarnessDriverBase_AdditionalPathDirectories_And_ExtraEnvironment_Validation()
    {
        TestAcpDriver driver = new(new FakeTimeProvider(BaseTime), []);
        string extraDir = Path.Combine(Path.GetTempPath(), "agentsdk-extra-bin");
        HarnessStartSpec validSpec = CreateSpec("driver-env-valid") with
        {
            AdditionalPathDirectories = [extraDir],
            ExtraEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["MY_CUSTOM_VAR"] = "custom-value",
            },
        };

        AgentLaunchPlan plan = driver.PlanLaunch(validSpec);
        string[] pathEntries = plan.Environment["PATH"].Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        await Assert.That(pathEntries.Contains(extraDir, StringComparer.Ordinal)).IsTrue();
        await Assert.That(plan.Environment["MY_CUSTOM_VAR"]).IsEqualTo("custom-value");

        HarnessStartSpec relativePathSpec = CreateSpec("driver-env-rel-path") with
        {
            AdditionalPathDirectories = ["relative/bin"],
        };
        await Assert.That(() => driver.PlanLaunch(relativePathSpec)).Throws<ArgumentException>();

        string[] reservedKeys = ["PATH", "HOME", "TMPDIR", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME"];
        foreach (string key in reservedKeys)
        {
            HarnessStartSpec badEnvSpec = CreateSpec($"driver-env-bad-{key}") with
            {
                ExtraEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [key] = "override-attempt",
                },
            };
            await Assert.That(() => driver.PlanLaunch(badEnvSpec)).Throws<ArgumentException>();
        }
    }

    [Test]
    public async Task AcpBase_Handshake_Errors_Emit_Expected_Notice_Codes()
    {
        using TestAcpHarness authErr = await TestAcpHarness.CreateAsync(CreateSpec("acp-auth-err")).ConfigureAwait(false);
        IReadOnlyList<AgentEvent> authNotices = await authErr.FeedAsync(1, """{"jsonrpc":"2.0","id":1,"error":{"code":-32000,"message":"login required"}}""").ConfigureAwait(false);
        await Assert.That(authNotices.OfType<NoticeEvent>().Single().Code).IsEqualTo("acp.auth_or_quota_error");

        using TestAcpHarness initErr = await TestAcpHarness.CreateAsync(CreateSpec("acp-init-err")).ConfigureAwait(false);
        IReadOnlyList<AgentEvent> initNotices = await initErr.FeedAsync(1, """{"jsonrpc":"2.0","id":1,"error":{"code":-32001,"message":"bad init"}}""").ConfigureAwait(false);
        await Assert.That(initNotices.OfType<NoticeEvent>().Single().Code).IsEqualTo("acp.initialize_failed");

        using TestAcpHarness openErr = await TestAcpHarness.CreateAsync(CreateSpec("acp-open-err")).ConfigureAwait(false);
        await openErr.FeedAsync(1, """{"jsonrpc":"2.0","id":1,"result":{}}""").ConfigureAwait(false);
        IReadOnlyList<AgentEvent> openNotices = await openErr.FeedAsync(2, """{"jsonrpc":"2.0","id":2,"error":{"code":-32002,"message":"bad open"}}""").ConfigureAwait(false);
        await Assert.That(openNotices.OfType<NoticeEvent>().Single().Code).IsEqualTo("acp.session_open_failed");

        using TestAcpHarness cfgErr = await TestAcpHarness.CreateAsync(CreateSpec("acp-cfg-err"), configOptions: [new("model", "m1")]).ConfigureAwait(false);
        await cfgErr.FeedAsync(1, """{"jsonrpc":"2.0","id":1,"result":{}}""").ConfigureAwait(false);
        await cfgErr.FeedAsync(2, """{"jsonrpc":"2.0","id":2,"result":{"sessionId":"v-cfg"}}""").ConfigureAwait(false);
        IReadOnlyList<AgentEvent> cfgNotices = await cfgErr.FeedAsync(3, """{"jsonrpc":"2.0","id":3,"error":{"code":-32003,"message":"bad cfg"}}""").ConfigureAwait(false);
        await Assert.That(cfgNotices.OfType<NoticeEvent>().Single().Code).IsEqualTo("acp.session_config_failed");
    }

    [Test]
    public async Task AcpBase_Fork_McpTransports_And_Multimodal_Prompt_Blocks()
    {
        HarnessStartSpec spec = CreateSpec("acp-fork") with
        {
            Mode = StartMode.Fork,
            SourceVendorSessionId = "parent-v1",
            McpServers =
            [
                new McpServerConfig { Name = "z-stdio", Transport = McpTransportKind.Stdio, Command = "/bin/echo", Args = ["hi"], Env = new Dictionary<string, string>(StringComparer.Ordinal) { ["K"] = "V" } },
                new McpServerConfig { Name = "a-http", Transport = McpTransportKind.StreamableHttp, Endpoint = new Uri("https://example.test/http"), Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["H"] = "1" } },
                new McpServerConfig { Name = "m-sse", Transport = McpTransportKind.LegacySse, Endpoint = new Uri("https://example.test/sse") },
            ],
        };

        using TestAcpHarness harness = await TestAcpHarness.CreateAsync(spec).ConfigureAwait(false);
        await harness.FeedAsync(1, """{"jsonrpc":"2.0","id":1,"result":{}}""").ConfigureAwait(false);
        await Assert.That(harness.Writer.Lines[^1]).Contains("session/fork", StringComparison.Ordinal);
        await Assert.That(harness.Writer.Lines[^1]).Contains("parent-v1", StringComparison.Ordinal);
        await Assert.That(harness.Writer.Lines[^1]).Contains("\"type\":\"http\"", StringComparison.Ordinal);
        await Assert.That(harness.Writer.Lines[^1]).Contains("\"type\":\"sse\"", StringComparison.Ordinal);
        await Assert.That(harness.Writer.Lines[^1]).Contains("\"command\":\"/bin/echo\"", StringComparison.Ordinal);

        await harness.FeedAsync(2, """{"jsonrpc":"2.0","id":2,"result":{"sessionId":"fork-v2"}}""").ConfigureAwait(false);
        PromptInput prompt = new(
        [
            new TextContentBlock("txt"),
            new ImageContentBlock("image/png", "AA=="),
            new AudioContentBlock("audio/wav", "BB=="),
            new EmbeddedContextBlock("mem://doc", "text/plain", "body"),
        ]);
        await harness.Connection.SendPromptAsync(prompt, "k-multi").ConfigureAwait(false);
        string promptFrame = harness.Writer.Lines[^1];
        await Assert.That(promptFrame).Contains("\"type\":\"image\"", StringComparison.Ordinal);
        await Assert.That(promptFrame).Contains("\"type\":\"audio\"", StringComparison.Ordinal);
        await Assert.That(promptFrame).Contains("\"type\":\"resource\"", StringComparison.Ordinal);
    }

    [Test]
    public async Task Claude_StreamEvent_System_Assistant_And_Invalid_Lines_Cover_Gaps()
    {
        FakeTimeProvider time = new(BaseTime);
        RecordingLineWriter writer = new();
        ClaudeHarnessConnection conn = new(CreateSpec("cl-1"), writer, new StaticPermissionCallback(allowed: true), timeProvider: time);

        await Assert.That((await FeedClaudeAsync(conn, 1, "   ", time).ConfigureAwait(false)).Count).IsEqualTo(0);
        await Assert.That((await FeedClaudeAsync(conn, 1, "{}", time).ConfigureAwait(false)).Count).IsEqualTo(0);
        await Assert.That((await FeedClaudeAsync(conn, 2, "[1,2]", time).ConfigureAwait(false)).Count).IsEqualTo(0);
        await Assert.That((await FeedClaudeAsync(conn, 3, """{"type":"mystery"}""", time).ConfigureAwait(false)).Count).IsEqualTo(0);
        IReadOnlyList<AgentEvent> parseErr = await FeedClaudeAsync(conn, 4, "{bad", time).ConfigureAwait(false);
        await Assert.That(parseErr.OfType<NoticeEvent>().Single().Code).IsEqualTo("claude.parse_error");

        await Assert.That((await FeedClaudeAsync(conn, 5, """{"type":"system","subtype":"other"}""", time).ConfigureAwait(false)).Count).IsEqualTo(0);
        await Assert.That((await FeedClaudeAsync(conn, 6, """{"type":"stream_event"}""", time).ConfigureAwait(false)).Count).IsEqualTo(0);
        await Assert.That((await FeedClaudeAsync(conn, 7, """{"type":"stream_event","event":{"type":"content_block_start","index":0}}""", time).ConfigureAwait(false)).Count).IsEqualTo(0);
        await Assert.That((await FeedClaudeAsync(conn, 8, """{"type":"stream_event","event":{"type":"ping"}}""", time).ConfigureAwait(false)).Count).IsEqualTo(0);
        await Assert.That((await FeedClaudeAsync(conn, 9, """{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":""}}}""", time).ConfigureAwait(false)).Count).IsEqualTo(0);

        ContentDeltaEvent d1 = (await FeedClaudeAsync(conn, 10, """{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"αβ"}}}""", time).ConfigureAwait(false)).OfType<ContentDeltaEvent>().Single();
        ContentDeltaEvent d2 = (await FeedClaudeAsync(conn, 11, """{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{}"}}}""", time).ConfigureAwait(false)).OfType<ContentDeltaEvent>().Single();
        ContentDeltaEvent d3 = (await FeedClaudeAsync(conn, 12, """{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"custom","text":"!"}}}""", time).ConfigureAwait(false)).OfType<ContentDeltaEvent>().Single();
        await Assert.That(d1.ByteOffset).IsEqualTo(0UL);
        await Assert.That(d2.ByteOffset).IsEqualTo(4UL);
        await Assert.That(d3.ByteOffset).IsEqualTo(6UL);

        await Assert.That((await FeedClaudeAsync(conn, 13, """{"type":"assistant"}""", time).ConfigureAwait(false)).Count).IsEqualTo(0);
        await Assert.That((await FeedClaudeAsync(conn, 14, """{"type":"assistant","message":{}}""", time).ConfigureAwait(false)).Count).IsEqualTo(0);
        IReadOnlyList<AgentEvent> assistant = await FeedClaudeAsync(conn, 15, """{"type":"assistant","message":{"content":[42,{"type":"other"},{"type":"thinking","thinking":"t"},{"type":"tool_use","name":"Read"}]}}""", time).ConfigureAwait(false);
        await Assert.That(assistant.Count).IsEqualTo(2);
    }

    [Test]
    public async Task Claude_Result_RateLimit_ControlRequest_Lifecycle_And_Prompt_Gaps()
    {
        FakeTimeProvider time = new(BaseTime);
        RecordingLineWriter writer = new();
        ClaudeHarnessConnection conn = new(CreateSpec("cl-2"), writer, new StaticPermissionCallback(allowed: false, reason: "no"), timeProvider: time);

        IReadOnlyList<AgentEvent> idleExit = conn.OnProcessExit(new ProcessExitInfo(0, ProcessExitReason.Normal, string.Empty));
        await Assert.That(idleExit.Count).IsEqualTo(1);

        await Assert.That(async () =>
            await conn.SendPromptAsync(new PromptInput([new AudioContentBlock("audio/wav", "AA==")]), "k-aud").ConfigureAwait(false))
            .Throws<CapabilityNotSupportedException>();

        await conn.SendPromptAsync(new PromptInput([new TextContentBlock("a"), new ImageContentBlock("image/png", "AA=="), new EmbeddedContextBlock("u", "text/plain", "b")]), "k-multi").ConfigureAwait(false);
        await Assert.That(conn.IsQuiet).IsFalse();
        await conn.CancelTurnAsync().ConfigureAwait(false);
        await Assert.That(writer.Lines[^1]).Contains("interrupt", StringComparison.Ordinal);

        await Assert.That((await FeedClaudeAsync(conn, 1, """{"type":"rate_limit_event","status":"warning","resets_at":"2026-12-23T20:00:00Z"}""", time).ConfigureAwait(false)).OfType<QuotaObservedEvent>().Single().Status).IsEqualTo("warning");
        await FeedClaudeAsync(conn, 2, """{"type":"rate_limit_event","status":"rejected","resets_at":1798056000}""", time).ConfigureAwait(false);
        IReadOnlyList<AgentEvent> quotaRes = await FeedClaudeAsync(conn, 3, """{"type":"result","subtype":"error_api","is_error":true,"usage":{"cache_creation_input_tokens":7}}""", time).ConfigureAwait(false);
        await Assert.That(quotaRes.OfType<UsageObservedEvent>().Single().CacheWrite5mTokens).IsEqualTo(7UL);
        await Assert.That(quotaRes.OfType<TurnEvent>().Single().Outcome).IsEqualTo(TurnOutcome.QuotaLimit);

        await Assert.That((await FeedClaudeAsync(conn, 4, """{"type":"result","subtype":"error_max_turns"}""", time).ConfigureAwait(false)).OfType<TurnEvent>().Single().Outcome).IsEqualTo(TurnOutcome.MaxTurns);
        await Assert.That((await FeedClaudeAsync(conn, 5, """{"type":"result","subtype":"error_max_budget_usd"}""", time).ConfigureAwait(false)).OfType<TurnEvent>().Single().Outcome).IsEqualTo(TurnOutcome.BudgetExceeded);
        await Assert.That((await FeedClaudeAsync(conn, 6, """{"type":"result","subtype":"error_interrupted"}""", time).ConfigureAwait(false)).OfType<TurnEvent>().Single().Outcome).IsEqualTo(TurnOutcome.Interrupted);

        int beforeCtrl = writer.Lines.Count;
        await FeedClaudeAsync(conn, 7, """{"type":"control_request"}""", time).ConfigureAwait(false);
        await FeedClaudeAsync(conn, 8, """{"type":"control_request","request_id":"r1"}""", time).ConfigureAwait(false);
        await FeedClaudeAsync(conn, 9, """{"type":"control_request","request_id":"r2","request":{"subtype":"other"}}""", time).ConfigureAwait(false);
        await Assert.That(writer.Lines.Count).IsEqualTo(beforeCtrl);
        await FeedClaudeAsync(conn, 10, """{"type":"control_request","request_id":"r3","request":{"subtype":"can_use_tool","tool_name":"Bash"}}""", time).ConfigureAwait(false);
        await Assert.That(writer.Lines[^1]).Contains("\"behavior\":\"deny\"", StringComparison.Ordinal);

        await conn.CloseAsync().ConfigureAwait(false);
        await Assert.That(conn.IsQuiet).IsTrue();
    }

    [Test]
    public async Task Antigravity_Covers_ReasoningEffort_EmptySystemPrompt_ToolKinds_And_Usage_Dedup()
    {
        await Assert.That(AntigravityHarnessConnection.MapReasoningEffort(ReasoningEffort.Low)).IsEqualTo("low");
        await Assert.That(AntigravityHarnessConnection.MapReasoningEffort(ReasoningEffort.Medium)).IsEqualTo("medium");
        await Assert.That(AntigravityHarnessConnection.MapReasoningEffort(ReasoningEffort.High)).IsEqualTo("high");
        await Assert.That(AntigravityHarnessConnection.MapReasoningEffort(ReasoningEffort.ExtraHigh)).IsEqualTo("xhigh");
        await Assert.That(() => AntigravityHarnessConnection.MapReasoningEffort((ReasoningEffort)99)).Throws<ArgumentOutOfRangeException>();

        FakeTimeProvider time = new(BaseTime);
        AntigravityHarnessDriver driver = new("/usr/bin/env", time);
        RecordingLineWriter writer = new();
        HarnessStartSpec spec = CreateSpec("agy-gaps") with { SystemPromptSnapshot = string.Empty, Model = "m-agy", Effort = ReasoningEffort.Medium };
        IHarnessConnection conn = await driver.OpenConnectionAsync(spec, writer, new StaticPermissionCallback(allowed: true)).ConfigureAwait(false);

        await conn.OnLineAsync(1, Utf8("""{"jsonrpc":"2.0","id":1,"result":{}}"""), time.GetUtcNow()).ConfigureAwait(false);
        await Assert.That(writer.Lines[^1].Contains("_meta", StringComparison.Ordinal)).IsFalse();
        await conn.OnLineAsync(2, Utf8("""{"jsonrpc":"2.0","id":2,"result":{"sessionId":"v-agy"}}"""), time.GetUtcNow()).ConfigureAwait(false);
        await conn.OnLineAsync(3, Utf8("""{"jsonrpc":"2.0","id":3,"result":{}}"""), time.GetUtcNow()).ConfigureAwait(false);
        await conn.OnLineAsync(4, Utf8("""{"jsonrpc":"2.0","id":4,"result":{}}"""), time.GetUtcNow()).ConfigureAwait(false);

        await conn.OnLineAsync(5, Utf8("""{"jsonrpc":"2.0","method":"session/update","params":[]}"""), time.GetUtcNow()).ConfigureAwait(false);
        IReadOnlyList<AgentEvent> dedupNotif = await conn.OnLineAsync(6, Utf8("""{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"usage_update","inputTokens":5,"_meta":{"antigravity":{"turnUsage":{"prompt_tokens":9}}}}}}"""), time.GetUtcNow()).ConfigureAwait(false);
        await Assert.That(dedupNotif.OfType<UsageObservedEvent>().Count()).IsEqualTo(1);

        IReadOnlyList<AgentEvent> zeroMeta = await conn.OnLineAsync(7, Utf8("""{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"agent_message_chunk","_meta":{"antigravity":{"turnUsage":{}}}}}}"""), time.GetUtcNow()).ConfigureAwait(false);
        await Assert.That(zeroMeta.OfType<UsageObservedEvent>().Count()).IsEqualTo(0);

        IReadOnlyList<AgentEvent> nestedMeta = await conn.OnLineAsync(8, Utf8("""{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"agent_message_chunk","_meta":{"antigravity":{"turnUsage":{"prompt_tokens":4,"completion_tokens":2,"cached_tokens":1,"cache_write_1h_tokens":3,"estimated_cost_usd":0.25}}}}}}"""), time.GetUtcNow()).ConfigureAwait(false);
        UsageObservedEvent nestedUsage = nestedMeta.OfType<UsageObservedEvent>().Single();
        await Assert.That(nestedUsage.InputTokens).IsEqualTo(4UL);
        await Assert.That(nestedUsage.CacheWrite1hTokens).IsEqualTo(3UL);
        await Assert.That(nestedUsage.EstimatedCostUsd).IsEqualTo(0.25m);

        await conn.SendPromptAsync(new PromptInput([new TextContentBlock("hi")]), "k-agy").ConfigureAwait(false);
        long promptId = ReadRequestId(writer.Lines[^1]);
        IReadOnlyList<AgentEvent> respDedup = await conn.OnLineAsync(9, Utf8($$"""{"jsonrpc":"2.0","id":{{promptId}},"result":{"stopReason":"end_turn","usage":{"inputTokens":10},"_meta":{"antigravity":{"turnUsage":{"prompt_tokens":20} } } } }"""), time.GetUtcNow()).ConfigureAwait(false);
        await Assert.That(respDedup.OfType<UsageObservedEvent>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task Antigravity_Permission_ToolKinds_Cover_Empty_And_WebSearch()
    {
        FakeTimeProvider time = new(BaseTime);
        AntigravityHarnessDriver driver = new("/usr/bin/env", time);
        RecordingLineWriter writer = new();
        List<CanonicalToolKind> kinds = [];
        CallbackPermissionEvaluator permissions = new(req => kinds.Add(req.CanonicalKind));
        IHarnessConnection conn = await driver.OpenConnectionAsync(CreateSpec("agy-kinds"), writer, permissions).ConfigureAwait(false);

        await conn.OnLineAsync(1, Utf8("""{"jsonrpc":"2.0","id":1,"result":{}}"""), time.GetUtcNow()).ConfigureAwait(false);
        await conn.OnLineAsync(2, Utf8("""{"jsonrpc":"2.0","id":2,"result":{"sessionId":"v-agy-k"}}"""), time.GetUtcNow()).ConfigureAwait(false);
        await conn.OnLineAsync(3, Utf8("""{"jsonrpc":"2.0","id":10,"method":"session/request_permission","params":{"toolCall":{"toolCallId":"p1","title":"   "}}}"""), time.GetUtcNow()).ConfigureAwait(false);
        await conn.OnLineAsync(4, Utf8("""{"jsonrpc":"2.0","id":11,"method":"session/request_permission","params":{"toolCall":{"toolCallId":"p2","title":"search_web"}}}"""), time.GetUtcNow()).ConfigureAwait(false);
        await conn.OnLineAsync(5, Utf8("""{"jsonrpc":"2.0","id":12,"method":"session/request_permission","params":{"toolCall":{"toolCallId":"p3","title":"find_by_name"}}}"""), time.GetUtcNow()).ConfigureAwait(false);
        await conn.OnLineAsync(6, Utf8("""{"jsonrpc":"2.0","id":13,"method":"session/request_permission","params":{"toolCall":{"toolCallId":"p4","title":"write_file"}}}"""), time.GetUtcNow()).ConfigureAwait(false);

        await Assert.That(kinds.ToArray()).IsEquivalentTo(
            new[]
            {
                CanonicalToolKind.Unknown,
                CanonicalToolKind.WebSearch,
                CanonicalToolKind.FileSearch,
                CanonicalToolKind.FileWrite,
            });
    }

    private sealed class CallbackPermissionEvaluator(Action<ToolPermissionRequest> onRequest) : IRuntimePermissionCallback
    {
        public ValueTask<ToolPermissionDecision> EvaluateAsync(ToolPermissionRequest request, CancellationToken ct = default)
        {
            onRequest(request);
            return ValueTask.FromResult(new ToolPermissionDecision(Allowed: true));
        }
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static long ReadRequestId(ReadOnlyMemory<byte> frame)
    {
        using JsonDocument doc = JsonDocument.Parse(frame);
        return doc.RootElement.GetProperty("id").GetInt64();
    }

    private static long ReadRequestId(string frame)
    {
        using JsonDocument doc = JsonDocument.Parse(frame);
        return doc.RootElement.GetProperty("id").GetInt64();
    }

    private static async Task<List<TimestampedLine>> ReadAllLinesAsync(Utf8LinePipeReader reader, CancellationToken ct = default)
    {
        List<TimestampedLine> lines = [];
        await foreach (TimestampedLine line in reader.ReadLinesAsync(ct).ConfigureAwait(false))
        {
            lines.Add(line);
        }

        return lines;
    }

    private static async Task<TException?> CaptureFaultAsync<TException>(Task task)
        where TException : Exception
    {
        TaskCompletionSource<TException?> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = task.ContinueWith(
            static (completed, state) =>
            {
                TaskCompletionSource<TException?> target = (TaskCompletionSource<TException?>)state!;
                if (completed.IsCanceled && typeof(TException).IsAssignableFrom(typeof(OperationCanceledException)))
                {
                    target.TrySetResult((TException)(Exception)new OperationCanceledException());
                }
                else
                {
                    target.TrySetResult(completed.Exception?.InnerExceptions.OfType<TException>().FirstOrDefault());
                }
            },
            tcs,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }

    private static async Task<TException?> CaptureAsync<TException>(Func<Task> action)
        where TException : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
            return null;
        }
        catch (TException ex)
        {
            return ex;
        }
    }

    private static TException? CaptureSync<TException>(Action action)
        where TException : Exception
    {
        try
        {
            action();
            return null;
        }
        catch (TException ex)
        {
            return ex;
        }
    }

    private static ValueTask<IReadOnlyList<AgentEvent>> FeedClaudeAsync(
        ClaudeHarnessConnection conn,
        ulong lineNo,
        string json,
        FakeTimeProvider time) =>
        conn.OnLineAsync(lineNo, Utf8(json), time.GetUtcNow());

    private static async Task CompleteAcpHandshakeAsync(TestAcpHarness harness, string initResultJson, string vendorSessionId)
    {
        await harness.FeedAsync(1, $$"""{"jsonrpc":"2.0","id":1,"result":{{initResultJson}} }""").ConfigureAwait(false);
        await harness.FeedAsync(2, $$"""{"jsonrpc":"2.0","id":2,"result":{"sessionId":"{{vendorSessionId}}"} }""").ConfigureAwait(false);
    }

    private static HarnessStartSpec CreateSpec(string sessionId) => new()
    {
        SessionId = new SessionId(sessionId),
        VendorSessionId = $"vendor-{sessionId}",
        Mode = StartMode.New,
        AgentEpoch = 1,
        WorkingDirectory = "/tmp/work",
        ConfigDirectory = $"/tmp/{sessionId}-cfg",
        TempDirectory = $"/tmp/{sessionId}-tmp",
        SystemPromptSnapshot = "system prompt",
    };

    private sealed class RecordingLineWriter : ILineWriter
    {
        public List<ReadOnlyMemory<byte>> Frames { get; } = [];
        public List<string> Lines { get; } = [];

        public ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct = default)
        {
            Frames.Add(line.ToArray());
            Lines.Add(Encoding.UTF8.GetString(line.Span));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingLineWriter(Exception exception) : ILineWriter
    {
        public ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken ct = default) =>
            ValueTask.FromException(exception);
    }

    private sealed class DelegateRequestHandler(
        Func<string, JsonElement, CancellationToken, ValueTask<ReadOnlyMemory<byte>>> handler) : IJsonRpcRequestHandler
    {
        public ValueTask<ReadOnlyMemory<byte>> HandleRequestAsync(
            string method,
            JsonElement parameters,
            CancellationToken ct = default) => handler(method, parameters, ct);
    }

    private sealed class StaticPermissionCallback(bool allowed, string? reason = null) : IRuntimePermissionCallback
    {
        public ValueTask<ToolPermissionDecision> EvaluateAsync(ToolPermissionRequest request, CancellationToken ct = default) =>
            ValueTask.FromResult(new ToolPermissionDecision(allowed, reason));
    }

    private sealed class TestAcpHarness : IDisposable
    {
        private TestAcpHarness(
            TestAcpDriver driver,
            TestAcpConnection connection,
            RecordingLineWriter writer,
            FakeTimeProvider time)
        {
            Driver = driver;
            Connection = connection;
            Writer = writer;
            Time = time;
        }

        public TestAcpDriver Driver { get; }
        public TestAcpConnection Connection { get; }
        public RecordingLineWriter Writer { get; }
        public FakeTimeProvider Time { get; }

        public static async Task<TestAcpHarness> CreateAsync(
            HarnessStartSpec spec,
            bool allowPermissions = true,
            IReadOnlyList<KeyValuePair<string, string>>? configOptions = null)
        {
            FakeTimeProvider time = new(BaseTime);
            TestAcpDriver driver = new(time, configOptions ?? []);
            RecordingLineWriter writer = new();
            TestAcpConnection conn = (TestAcpConnection)await driver
                .OpenConnectionAsync(spec, writer, new StaticPermissionCallback(allowPermissions))
                .ConfigureAwait(false);
            return new TestAcpHarness(driver, conn, writer, time);
        }

        public ValueTask<IReadOnlyList<AgentEvent>> FeedAsync(ulong lineNo, string json) =>
            Connection.OnLineAsync(lineNo, Utf8(json), Time.GetUtcNow());

        public void Dispose() => Connection.Dispose();
    }

    private sealed class TestAcpDriver(
        TimeProvider timeProvider,
        IReadOnlyList<KeyValuePair<string, string>> configOptions) : AcpHarnessDriverBase(timeProvider)
    {
        private static readonly AgentCapabilities s_caps = new(
            SupportsResume: true,
            SupportsFork: true,
            SupportsStructuredOutput: false,
            SupportsImages: true,
            SupportsAudio: false,
            SupportsReasoningEffort: false,
            SupportsHttpMcp: true,
            SupportsStdioMcp: true,
            SupportsWarmMultiTurn: true);

        public override AgentProviderId ProviderId => AgentProviderId.Antigravity;
        public override AgentCapabilities StaticCapabilities => s_caps;
        protected override bool SupportsStdioMcp => true;
        protected override bool SupportsLegacySseMcp => true;

        protected override string? GetExecutableDirectory(HarnessStartSpec spec) => "/usr/bin";

        protected override AgentLaunchPlan PlanProviderLaunch(
            HarnessStartSpec spec,
            IReadOnlyDictionary<string, string> cleanEnvironment) => new()
            {
                ExecutablePath = "/usr/bin/env",
                Arguments = [],
                WorkingDirectory = spec.WorkingDirectory,
                Environment = new Dictionary<string, string>(cleanEnvironment, StringComparer.Ordinal),
                PreLaunchFiles = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal),
                Credentials = [],
            };

        protected override AcpHarnessConnectionBase CreateAcpConnection(
            HarnessStartSpec spec,
            JsonRpcConnection rpc,
            IRuntimePermissionCallback permissionCallback) =>
            new TestAcpConnection(spec, rpc, permissionCallback, s_caps, TimeProvider, configOptions);
    }

    private sealed class TestAcpConnection(
        HarnessStartSpec spec,
        JsonRpcConnection rpc,
        IRuntimePermissionCallback permissionCallback,
        AgentCapabilities staticCapabilities,
        TimeProvider timeProvider,
        IReadOnlyList<KeyValuePair<string, string>> configOptions)
        : AcpHarnessConnectionBase(spec, rpc, permissionCallback, staticCapabilities, timeProvider)
    {
        public string? ExposeAgentVersion => AgentVersion;
        public CanonicalToolKind ExposeMapCanonicalToolKind(string rawToolName) => MapCanonicalToolKind(rawToolName);
        public AgentCapabilities ExposeNegotiateCapabilities(JsonElement initResult) => NegotiateCapabilities(initResult);

        protected override IReadOnlyList<KeyValuePair<string, string>> GetInitialSessionConfigOptions(HarnessStartSpec spec) =>
            configOptions;
    }

    private sealed class ChunkedMemoryStream(byte[][] chunks) : Stream
    {
        private int _index;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_index >= chunks.Length)
            {
                return ValueTask.FromResult(0);
            }

            byte[] chunk = chunks[_index++];
            chunk.CopyTo(buffer.Span);
            return ValueTask.FromResult(chunk.Length);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

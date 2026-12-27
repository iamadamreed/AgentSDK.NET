extern alias idgen;

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AgentSdk.Abstractions.Events;
using AgentSdk.Abstractions.Identifiers;
using AgentSdk.Abstractions.Serialization;
using AgentSdk.Abstractions.Sessions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace AgentSdk.Extensions.Tests;

public sealed class StronglyTypedIdAndSerializerFastPathTests
{
    [Test]
    public async Task All_BuiltIn_Identifiers_Write_And_Read_Bare_Strings_Only()
    {
        await AssertBareStringRoundTripAndRejectWrapperAsync(new SessionId("sess-123")).ConfigureAwait(false);
        await AssertBareStringRoundTripAndRejectWrapperAsync(new RunId("run_456")).ConfigureAwait(false);
        await AssertBareStringRoundTripAndRejectWrapperAsync(new WorkerId("worker-01")).ConfigureAwait(false);
        await AssertBareStringRoundTripAndRejectWrapperAsync(new AccountId("acct_main")).ConfigureAwait(false);
        await AssertBareStringRoundTripAndRejectWrapperAsync(new ClientId("client-9")).ConfigureAwait(false);
        await AssertBareStringRoundTripAndRejectWrapperAsync(AgentProviderId.Claude).ConfigureAwait(false);
    }

    [Test]
    public async Task AgentSdkJsonContext_Writes_Bare_Strings_And_Rejects_Legacy_Wrapper_Object()
    {
        SessionSnapshot snapshot = new()
        {
            SessionId = new SessionId("sess-fast-1"),
            Provider = AgentProviderId.Antigravity,
            RunId = new RunId("run-1"),
            AccountId = new AccountId("acct-1"),
            ParentSessionId = new SessionId("sess-parent"),
            State = SessionState.WarmIdle,
            LastSequence = 7,
            JournalEpoch = "j1",
            WorkerEpoch = 1,
            AgentEpoch = 1,
            AdmittedSendKeys = new HashSet<string>(StringComparer.Ordinal) { "k-z", "k-a", "k-m" },
            UpdatedAtUtc = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero),
        };

        string json = JsonSerializer.Serialize(snapshot, AgentSdkJsonContext.Default.SessionSnapshot);
        await Assert.That(json).Contains("\"sessionId\":\"sess-fast-1\"", StringComparison.Ordinal);
        await Assert.That(json).Contains("\"provider\":\"antigravity\"", StringComparison.Ordinal);
        await Assert.That(json).Contains("\"runId\":\"run-1\"", StringComparison.Ordinal);
        await Assert.That(json).Contains("\"accountId\":\"acct-1\"", StringComparison.Ordinal);
        await Assert.That(json).Contains("\"parentSessionId\":\"sess-parent\"", StringComparison.Ordinal);
        await Assert.That(json).DoesNotContain("{\"value\":", StringComparison.Ordinal);

        SessionSnapshot roundTripped = JsonSerializer.Deserialize(json, AgentSdkJsonContext.Default.SessionSnapshot)!;
        await Assert.That(roundTripped.SessionId).IsEqualTo(snapshot.SessionId);
        await Assert.That(roundTripped.Provider).IsEqualTo(snapshot.Provider);
        await Assert.That(roundTripped.RunId).IsEqualTo(snapshot.RunId);
        await Assert.That(roundTripped.AccountId).IsEqualTo(snapshot.AccountId);
        await Assert.That(roundTripped.ParentSessionId).IsEqualTo(snapshot.ParentSessionId);

        const string legacyJson = """
            {
              "sessionId": { "value": "sess-legacy" },
              "provider": "claude",
              "state": "WarmIdle",
              "lastSequence": 1,
              "journalEpoch": "j1",
              "workerEpoch": 1,
              "agentEpoch": 1,
              "updatedAtUtc": "2026-12-27T12:00:00+00:00"
            }
            """;

        await Assert.That(static () => JsonSerializer.Deserialize(legacyJson, AgentSdkJsonContext.Default.SessionSnapshot))
            .ThrowsExactly<JsonException>();
    }

    [Test]
    public async Task Identifiers_Support_Dictionary_Key_RoundTrip()
    {
        JsonSerializerOptions options = new();

        Dictionary<SessionId, string> sessionMap = new()
        {
            [new SessionId("sess-a")] = "alpha",
            [new SessionId("sess-b")] = "beta",
        };
        string sessionJson = JsonSerializer.Serialize(sessionMap, options);
        Dictionary<SessionId, string>? decodedSessions = JsonSerializer.Deserialize<Dictionary<SessionId, string>>(sessionJson, options);
        await Assert.That(decodedSessions).IsNotNull();
        await Assert.That(decodedSessions![new SessionId("sess-a")]).IsEqualTo("alpha");
        await Assert.That(decodedSessions[new SessionId("sess-b")]).IsEqualTo("beta");

        Dictionary<AgentProviderId, int> providerMap = new()
        {
            [AgentProviderId.Claude] = 1,
            [AgentProviderId.Grok] = 2,
        };
        string providerJson = JsonSerializer.Serialize(providerMap, options);
        Dictionary<AgentProviderId, int>? decodedProviders = JsonSerializer.Deserialize<Dictionary<AgentProviderId, int>>(providerJson, options);
        await Assert.That(decodedProviders).IsNotNull();
        await Assert.That(decodedProviders![AgentProviderId.Claude]).IsEqualTo(1);
        await Assert.That(decodedProviders[AgentProviderId.Grok]).IsEqualTo(2);
    }

    [Test]
    public async Task Identifiers_Implement_SpanParsable_SpanFormattable_And_Utf8SpanFormattable()
    {
        SessionId parsed = SessionId.Parse("sess_ok-42".AsSpan(), CultureInfo.InvariantCulture);
        await Assert.That(parsed.Value).IsEqualTo("sess_ok-42");

        await Assert.That(SessionId.TryParse("valid-id", CultureInfo.InvariantCulture, out SessionId ok)).IsTrue();
        await Assert.That(ok.Value).IsEqualTo("valid-id");
        await Assert.That(SessionId.TryParse("invalid id!", CultureInfo.InvariantCulture, out _)).IsFalse();
        await Assert.That(SessionId.TryParse(string.Empty.AsSpan(), CultureInfo.InvariantCulture, out _)).IsFalse();
        await Assert.That(SessionId.TryParse(new string('a', 65).AsSpan(), CultureInfo.InvariantCulture, out _)).IsFalse();
        await Assert.That(static () => SessionId.Parse("bad id!", CultureInfo.InvariantCulture)).ThrowsExactly<FormatException>();

        (bool charOk, string charText, bool charTinyOk, int charTinyWritten) = FormatCharsSnapshot(parsed);
        await Assert.That(charOk).IsTrue();
        await Assert.That(charText).IsEqualTo("sess_ok-42");
        await Assert.That(charTinyOk).IsFalse();
        await Assert.That(charTinyWritten).IsEqualTo(0);

        (bool utf8Ok, string utf8Text, bool utf8TinyOk, int utf8TinyWritten) = FormatUtf8Snapshot(parsed);
        await Assert.That(utf8Ok).IsTrue();
        await Assert.That(utf8Text).IsEqualTo("sess_ok-42");
        await Assert.That(utf8TinyOk).IsFalse();
        await Assert.That(utf8TinyWritten).IsEqualTo(0);

        // Generic constraint compile check.
        SessionId viaGeneric = ParseViaInterface<SessionId>("generic-01");
        await Assert.That(viaGeneric.Value).IsEqualTo("generic-01");
    }

    private static (bool Ok, string Text, bool TinyOk, int TinyWritten) FormatCharsSnapshot(SessionId id)
    {
        Span<char> charBuf = stackalloc char[64];
        bool ok = id.TryFormat(charBuf, out int written, default, CultureInfo.InvariantCulture);
        Span<char> tiny = stackalloc char[4];
        bool tinyOk = id.TryFormat(tiny, out int tinyWritten, default, CultureInfo.InvariantCulture);
        return (ok, new string(charBuf[..written]), tinyOk, tinyWritten);
    }

    private static (bool Ok, string Text, bool TinyOk, int TinyWritten) FormatUtf8Snapshot(SessionId id)
    {
        Span<byte> utf8Buf = stackalloc byte[64];
        bool ok = id.TryFormat(utf8Buf, out int written, default, CultureInfo.InvariantCulture);
        Span<byte> tiny = stackalloc byte[4];
        bool tinyOk = id.TryFormat(tiny, out int tinyWritten, default, CultureInfo.InvariantCulture);
        return (ok, Encoding.UTF8.GetString(utf8Buf[..written]), tinyOk, tinyWritten);
    }

    [Test]
    public async Task Custom_StronglyTypedId_Supports_ValidateIdentifier_True_False_Nested_And_Global()
    {
        await Assert.That(StrictCustomId.TryParse("abc-123_Z", CultureInfo.InvariantCulture, out StrictCustomId strict)).IsTrue();
        await Assert.That(StrictCustomId.TryParse("not valid!", CultureInfo.InvariantCulture, out _)).IsFalse();
        await Assert.That(strict.ToString(null, CultureInfo.InvariantCulture)).IsEqualTo("abc-123_Z");

        await Assert.That(FreeformCustomId.TryParse("hello world / 123! café", CultureInfo.InvariantCulture, out FreeformCustomId freeform)).IsTrue();
        await Assert.That(FreeformCustomId.TryParse("   ", CultureInfo.InvariantCulture, out _)).IsFalse();
        await Assert.That(FreeformCustomId.TryParse(string.Empty, CultureInfo.InvariantCulture, out _)).IsFalse();

        (bool freeUtf8Ok, string freeUtf8Text) = FormatFreeformUtf8(freeform);
        await Assert.That(freeUtf8Ok).IsTrue();
        await Assert.That(freeUtf8Text).IsEqualTo("hello world / 123! café");

        await Assert.That(NestedIdContainer.NestedCustomId.TryParse("nested-1", CultureInfo.InvariantCulture, out var nested)).IsTrue();
        await Assert.That(nested.Value).IsEqualTo("nested-1");

        await Assert.That(GlobalTestId.TryParse("global_1", CultureInfo.InvariantCulture, out var globalId)).IsTrue();
        await Assert.That(globalId.Value).IsEqualTo("global_1");

        string freeJson = JsonSerializer.Serialize(freeform);
        await Assert.That(freeJson).IsEqualTo("\"hello world / 123! caf\\u00E9\"");
        FreeformCustomId freeBack = JsonSerializer.Deserialize<FreeformCustomId>(freeJson);
        await Assert.That(freeBack).IsEqualTo(freeform);

        await Assert.That(static () => JsonSerializer.Deserialize<StrictCustomId>("{\"value\":\"abc\"}"u8)).ThrowsExactly<JsonException>();
    }

    private static (bool Ok, string Text) FormatFreeformUtf8(FreeformCustomId id)
    {
        Span<byte> utf8 = stackalloc byte[64];
        bool ok = id.TryFormat(utf8, out int written, default, CultureInfo.InvariantCulture);
        return (ok, Encoding.UTF8.GetString(utf8[..written]));
    }

    [Test]
    public async Task SourceGenerator_Emits_AGID001_On_Invalid_Targets()
    {
        const string nonPartial = """
            using AgentSdk.Abstractions.Identifiers;
            namespace Bad;
            [StronglyTypedId]
            public readonly record struct NonPartialId(string Value);
            """;
        await AssertHasAgid001Async(nonPartial).ConfigureAwait(false);

        const string nonReadOnly = """
            using AgentSdk.Abstractions.Identifiers;
            namespace Bad;
            [StronglyTypedId]
            public partial record struct MutableId(string Value);
            """;
        await AssertHasAgid001Async(nonReadOnly).ConfigureAwait(false);

        const string recordClass = """
            using AgentSdk.Abstractions.Identifiers;
            namespace Bad;
            [StronglyTypedId]
            public partial record ClassId(string Value);
            """;
        await AssertHasAgid001Async(recordClass).ConfigureAwait(false);

        const string missingValue = """
            using AgentSdk.Abstractions.Identifiers;
            namespace Bad;
            [StronglyTypedId]
            public readonly partial record struct MissingValueId(int Number);
            """;
        await AssertHasAgid001Async(missingValue).ConfigureAwait(false);
    }

    [Test]
    public async Task SystemTextJsonAgentSerializer_Preserves_Context_Fast_Path_And_Pools_Writer_Reentrant()
    {
        SystemTextJsonAgentSerializer defaultSerializer = new();
        JsonTypeInfo<TurnUsage> defaultInfo = AgentSdkJsonContext.Default.TurnUsage;
        await Assert.That(defaultInfo.Options).IsSameReferenceAs(AgentSdkJsonContext.Default.Options);
        await Assert.That(defaultInfo.OriginatingResolver).IsSameReferenceAs(AgentSdkJsonContext.Default);

        // Verify AgentSdkJsonContext.Default.Options has zero global converters (uses property-level ReadOnlySetStringJsonConverter).
        await Assert.That(AgentSdkJsonContext.Default.Options.Converters.Count).IsEqualTo(0);

        // Verify ReadOnlySetStringJsonConverter sorts deterministically on SessionSnapshot.AdmittedSendKeys.
        SessionSnapshot snapshot = new()
        {
            SessionId = new SessionId("sess-set-sort"),
            Provider = AgentProviderId.Claude,
            State = SessionState.WarmIdle,
            LastSequence = 1,
            JournalEpoch = "j1",
            WorkerEpoch = 1,
            AgentEpoch = 1,
            AdmittedSendKeys = new HashSet<string>(StringComparer.Ordinal) { "zeta", "alpha", "middle" },
            UpdatedAtUtc = new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero),
        };
        string snapshotJson = Encoding.UTF8.GetString(defaultSerializer.Serialize(snapshot).Span);
        await Assert.That(snapshotJson).Contains("\"admittedSendKeys\":[\"alpha\",\"middle\",\"zeta\"]", StringComparison.Ordinal);

        // Verify pooled Utf8JsonWriter works cleanly across sequential calls and re-entrant serialization.
        ArrayBufferWriter<byte> outerBuffer = new();
        ReentrantWrapper payload = new()
        {
            Serializer = defaultSerializer,
            Inner = new TurnUsage { InputTokens = 11, OutputTokens = 22 },
        };

        JsonSerializerOptions reentrantOptions = new(AgentSdkJsonContext.Default.Options);
        reentrantOptions.TypeInfoResolver = JsonTypeInfoResolver.Combine(
            new SingleValueTypeResolver<ReentrantWrapper>(new ReentrantWrapperConverter()),
            AgentSdkJsonContext.Default);
        SystemTextJsonAgentSerializer reentrantSerializer = new(reentrantOptions);

        reentrantSerializer.Serialize(payload, outerBuffer);
        string outerJson = Encoding.UTF8.GetString(outerBuffer.WrittenSpan);
        await Assert.That(outerJson).Contains("\"inputTokens\":11", StringComparison.Ordinal);
        await Assert.That(outerJson).Contains("\"outputTokens\":22", StringComparison.Ordinal);

        // Verify default serializer can reuse pooled writer cleanly after prior serialization.
        ArrayBufferWriter<byte> secondBuffer = new();
        defaultSerializer.Serialize(new TurnUsage { InputTokens = 3, OutputTokens = 4 }, secondBuffer);
        TurnUsage decoded = defaultSerializer.Deserialize<TurnUsage>(secondBuffer.WrittenSpan);
        await Assert.That(decoded.InputTokens).IsEqualTo(3UL);
        await Assert.That(decoded.OutputTokens).IsEqualTo(4UL);
    }

    [Test]
    public async Task AgentProviderId_TryParseUtf8_Returns_Static_Singletons_And_Validates_Input()
    {
        await Assert.That(AgentProviderId.TryParseUtf8("claude"u8, out AgentProviderId claude)).IsTrue();
        await Assert.That(ReferenceEquals(claude.Value, AgentProviderId.Claude.Value)).IsTrue();

        await Assert.That(AgentProviderId.TryParseUtf8("antigravity"u8, out AgentProviderId antigravity)).IsTrue();
        await Assert.That(ReferenceEquals(antigravity.Value, AgentProviderId.Antigravity.Value)).IsTrue();

        await Assert.That(AgentProviderId.TryParseUtf8("grok"u8, out AgentProviderId grok)).IsTrue();
        await Assert.That(ReferenceEquals(grok.Value, AgentProviderId.Grok.Value)).IsTrue();

        await Assert.That(AgentProviderId.TryParseUtf8("custom-provider_1"u8, out AgentProviderId custom)).IsTrue();
        await Assert.That(custom.Value).IsEqualTo("custom-provider_1");

        await Assert.That(AgentProviderId.TryParseUtf8([], out _)).IsFalse();
        await Assert.That(AgentProviderId.TryParseUtf8("bad provider!"u8, out _)).IsFalse();
    }

    [Test]
    public async Task ReadOnlySetStringJsonConverter_Handles_0_1_2_N_Sorting_And_Returns_FrozenSet_Empty()
    {
        JsonSerializerOptions options = new();
        options.Converters.Add(new ReadOnlySetStringJsonConverter());

        // 0 elements -> [] and FrozenSet<string>.Empty
        IReadOnlySet<string> empty = new HashSet<string>(StringComparer.Ordinal);
        string emptyJson = JsonSerializer.Serialize(empty, options);
        await Assert.That(emptyJson).IsEqualTo("[]");
        IReadOnlySet<string>? emptyDecoded = JsonSerializer.Deserialize<IReadOnlySet<string>>(emptyJson, options);
        await Assert.That(emptyDecoded).IsSameReferenceAs(System.Collections.Frozen.FrozenSet<string>.Empty);

        // 1 element
        IReadOnlySet<string> one = new HashSet<string>(StringComparer.Ordinal) { "only" };
        string oneJson = JsonSerializer.Serialize(one, options);
        await Assert.That(oneJson).IsEqualTo("[\"only\"]");
        IReadOnlySet<string>? oneDecoded = JsonSerializer.Deserialize<IReadOnlySet<string>>(oneJson, options);
        await Assert.That(oneDecoded!.Count).IsEqualTo(1);
        await Assert.That(oneDecoded.Contains("only")).IsTrue();

        // 2 elements (unsorted input -> ordinal sorted output)
        IReadOnlySet<string> two = new HashSet<string>(StringComparer.Ordinal) { "beta", "alpha" };
        string twoJson = JsonSerializer.Serialize(two, options);
        await Assert.That(twoJson).IsEqualTo("[\"alpha\",\"beta\"]");
        IReadOnlySet<string>? twoDecoded = JsonSerializer.Deserialize<IReadOnlySet<string>>(twoJson, options);
        await Assert.That(twoDecoded!.Count).IsEqualTo(2);
        await Assert.That(twoDecoded.Contains("alpha")).IsTrue();
        await Assert.That(twoDecoded.Contains("beta")).IsTrue();

        // N elements (unsorted -> ordinal sorted)
        IReadOnlySet<string> many = new HashSet<string>(StringComparer.Ordinal) { "d", "a", "c", "b", "e" };
        string manyJson = JsonSerializer.Serialize(many, options);
        await Assert.That(manyJson).IsEqualTo("[\"a\",\"b\",\"c\",\"d\",\"e\"]");
        IReadOnlySet<string>? manyDecoded = JsonSerializer.Deserialize<IReadOnlySet<string>>(manyJson, options);
        await Assert.That(manyDecoded!.Count).IsEqualTo(5);
        await Assert.That(manyDecoded.Contains("c")).IsTrue();
    }

    [Test]
    public async Task StronglyTypedId_Implements_IStronglyTypedId_And_Uses_Generic_Converter()
    {
        await Assert.That(typeof(IStronglyTypedId<SessionId>).IsAssignableFrom(typeof(SessionId))).IsTrue();
        await Assert.That(AgentSdkJsonContext.Default.SessionId.Converter)
            .IsTypeOf<StronglyTypedIdJsonConverter<SessionId>>();
    }

    [Test]
    public async Task SourceGenerator_Emits_AGID002_When_SameAssembly_JsonContext_Serializes_StronglyTypedId_Without_Explicit_Converter()
    {
        const string directRoot = """
            using System.Text.Json.Serialization;
            using AgentSdk.Abstractions.Identifiers;
            namespace Bad;
            [StronglyTypedId]
            public readonly partial record struct MyId(string Value);
            [JsonSerializable(typeof(MyId))]
            public sealed partial class BadContext : JsonSerializerContext;
            """;
        await AssertHasAgid002Async(directRoot).ConfigureAwait(false);

        const string dictionaryRoot = """
            using System.Collections.Generic;
            using System.Text.Json.Serialization;
            using AgentSdk.Abstractions.Identifiers;
            namespace Bad;
            [StronglyTypedId]
            public readonly partial record struct MyId(string Value);
            [JsonSerializable(typeof(Dictionary<MyId, string>))]
            public sealed partial class BadDictContext : JsonSerializerContext;
            """;
        await AssertHasAgid002Async(dictionaryRoot).ConfigureAwait(false);

        const string dtoRoot = """
            using System.Text.Json.Serialization;
            using AgentSdk.Abstractions.Identifiers;
            namespace Bad;
            [StronglyTypedId]
            public readonly partial record struct MyId(string Value);
            public sealed record MyDto(MyId Id);
            [JsonSerializable(typeof(MyDto))]
            public sealed partial class BadDtoContext : JsonSerializerContext;
            """;
        await AssertHasAgid002Async(dtoRoot).ConfigureAwait(false);

        const string fixedRoot = """
            using System.Text.Json.Serialization;
            using AgentSdk.Abstractions.Identifiers;
            namespace Good;
            [StronglyTypedId]
            [JsonConverter(typeof(StronglyTypedIdJsonConverter<MyId>))]
            public readonly partial record struct MyId(string Value);
            [JsonSerializable(typeof(MyId))]
            public sealed partial class GoodContext : JsonSerializerContext;
            """;
        await AssertNoAgid002Async(fixedRoot).ConfigureAwait(false);
    }

    private static T ParseViaInterface<T>(string input)
        where T : ISpanParsable<T>
        => T.Parse(input.AsSpan(), CultureInfo.InvariantCulture);

    private static async Task AssertBareStringRoundTripAndRejectWrapperAsync<T>(T value)
        where T : struct, IEquatable<T>
    {
        string json = JsonSerializer.Serialize(value);
        await Assert.That(json).IsEqualTo($"\"{value}\"");

        T decoded = JsonSerializer.Deserialize<T>(json);
        await Assert.That(decoded.Equals(value)).IsTrue();

        string legacyWrapper = $"{{\"value\":\"{value}\"}}";
        await Assert.That(() => JsonSerializer.Deserialize<T>(legacyWrapper)).ThrowsExactly<JsonException>();
    }

    private static async Task AssertHasAgid001Async(string sourceCode)
    {
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(sourceCode);
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "StronglyTypedIdGeneratorTestAssembly",
            syntaxTrees: [syntaxTree],
            references: BuildMetadataReferences(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        idgen::AgentSdk.Identifiers.SourceGenerator.StronglyTypedIdSourceGenerator generator = new();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator.AsSourceGenerator());
        driver = driver.RunGenerators(compilation);
        GeneratorDriverRunResult result = driver.GetRunResult();

        await Assert.That(result.Diagnostics.Any(static d =>
            string.Equals(d.Id, "AGID001", StringComparison.Ordinal)
            && d.Severity == DiagnosticSeverity.Error)).IsTrue();
    }

    private static async Task AssertHasAgid002Async(string sourceCode)
    {
        GeneratorDriverRunResult result = RunIdGenerator(sourceCode);
        await Assert.That(result.Diagnostics.Any(static d =>
            string.Equals(d.Id, "AGID002", StringComparison.Ordinal)
            && d.Severity == DiagnosticSeverity.Error)).IsTrue();
    }

    private static async Task AssertNoAgid002Async(string sourceCode)
    {
        GeneratorDriverRunResult result = RunIdGenerator(sourceCode);
        await Assert.That(result.Diagnostics.Any(static d =>
            string.Equals(d.Id, "AGID002", StringComparison.Ordinal))).IsFalse();
    }

    private static GeneratorDriverRunResult RunIdGenerator(string sourceCode)
    {
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(sourceCode);
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "StronglyTypedIdGeneratorTestAssembly",
            syntaxTrees: [syntaxTree],
            references: BuildMetadataReferences(),
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        idgen::AgentSdk.Identifiers.SourceGenerator.StronglyTypedIdSourceGenerator generator = new();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator.AsSourceGenerator());
        driver = driver.RunGenerators(compilation);
        return driver.GetRunResult();
    }

    private static MetadataReference[] BuildMetadataReferences()
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        List<MetadataReference> refs = [];

        if (typeof(StronglyTypedIdAttribute).Assembly.Location is { Length: > 0 } abstractionsPath &&
            seen.Add(abstractionsPath))
        {
            refs.Add(MetadataReference.CreateFromFile(abstractionsPath));
        }

        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is string tpa)
        {
            foreach (string path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                if (seen.Add(path) && File.Exists(path))
                {
                    refs.Add(MetadataReference.CreateFromFile(path));
                }
            }
        }

        return [.. refs];
    }

    private sealed class ReentrantWrapper
    {
        public required SystemTextJsonAgentSerializer Serializer { get; init; }

        public required TurnUsage Inner { get; init; }
    }

    private sealed class ReentrantWrapperConverter : JsonConverter<ReentrantWrapper>
    {
        public override ReentrantWrapper Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, ReentrantWrapper value, JsonSerializerOptions options)
        {
            ArrayBufferWriter<byte> nestedBuffer = new();
            value.Serializer.Serialize(value.Inner, nestedBuffer);
            writer.WriteRawValue(nestedBuffer.WrittenSpan);
        }
    }

    private sealed class SingleValueTypeResolver<T>(JsonConverter<T> converter) : IJsonTypeInfoResolver
    {
        public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
            => type == typeof(T)
                ? JsonMetadataServices.CreateValueInfo<T>(options, converter)
                : null;
    }
}

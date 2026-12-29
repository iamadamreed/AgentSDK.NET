using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AgentSdk.BehaviorTree.SourceGenerator;

/// <summary>
/// Zero-dependency recursive-descent JSON reader for <c>.flow.json</c> genomes,
/// plus deterministic canonical SHA-256 hashing matching <c>BehaviorTreeDefinition.ComputeHash()</c>.
/// </summary>
internal static class SimpleFlowJsonParser
{
    private const int MaxDepth = 64;

    public static BehaviorTreeDefinition Parse(string json)
    {
        if (json is null)
        {
            throw new FormatException("Flow JSON input cannot be null.");
        }

        JsonReader reader = new(json);
        JsonValue root = reader.ReadValue(0);
        reader.SkipWhitespace();
        if (!reader.IsAtEnd)
        {
            throw new FormatException($"Unexpected trailing content at position {reader.Position}.");
        }

        return ParseDefinition(root);
    }

    private const string HexChars = "0123456789abcdef";

    public static string ComputeCanonicalHash(BehaviorTreeDefinition definition)
    {
        StringBuilder sb = new(1024);
        WriteDefinitionCanonical(sb, definition);
        byte[] utf8 = Encoding.UTF8.GetBytes(sb.ToString());
        using SHA256 sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(utf8);
        char[] hex = new char[hash.Length * 2];
        for (int i = 0; i < hash.Length; i++)
        {
            byte b = hash[i];
            hex[i * 2] = HexChars[b >> 4];
            hex[(i * 2) + 1] = HexChars[b & 0x0F];
        }

        return new string(hex);
    }

    private static BehaviorTreeDefinition ParseDefinition(JsonValue value)
    {
        Dictionary<string, JsonValue> obj = ExpectObject(value, "BehaviorTreeDefinition");
        RejectUnknownProperties(obj, "BehaviorTreeDefinition", s_definitionProps);

        string id = RequireString(obj, "id", "BehaviorTreeDefinition");
        string version = OptionalString(obj, "version", "BehaviorTreeDefinition") ?? "1.0.0";
        string? parentFlowHash = OptionalString(obj, "parentFlowHash", "BehaviorTreeDefinition");
        string? doc = OptionalString(obj, "doc", "BehaviorTreeDefinition");

        if (!obj.TryGetValue("root", out JsonValue? rootVal))
        {
            throw new FormatException("BehaviorTreeDefinition is missing required property 'root'.");
        }

        BehaviorNode root = ParseNode(rootVal, "BehaviorTreeDefinition.root");

        Dictionary<string, BehaviorNode> nodes = new(StringComparer.Ordinal);
        if (obj.TryGetValue("nodes", out JsonValue? nodesVal) && nodesVal.Kind != JsonKind.Null)
        {
            Dictionary<string, JsonValue> nodesObj = ExpectObject(nodesVal, "BehaviorTreeDefinition.nodes");
            foreach (KeyValuePair<string, JsonValue> kvp in nodesObj)
            {
                nodes[kvp.Key] = ParseNode(kvp.Value, $"nodes.{kvp.Key}");
            }
        }

        BehaviorLimits limits = new();
        if (obj.TryGetValue("limits", out JsonValue? limitsVal) && limitsVal.Kind != JsonKind.Null)
        {
            limits = ParseLimits(limitsVal);
        }

        return new BehaviorTreeDefinition
        {
            Id = id,
            Version = version,
            ParentFlowHash = parentFlowHash,
            Doc = doc,
            Root = root,
            Nodes = nodes,
            Limits = limits,
        };
    }

    private static BehaviorLimits ParseLimits(JsonValue value)
    {
        Dictionary<string, JsonValue> obj = ExpectObject(value, "BehaviorLimits");
        RejectUnknownProperties(obj, "BehaviorLimits", s_limitsProps);

        int maxSteps = OptionalInt(obj, "maxStepsPerTick", "BehaviorLimits") ?? BehaviorLimits.DefaultMaxStepsPerTick;
        return new BehaviorLimits { MaxStepsPerTick = maxSteps };
    }

    private static Dictionary<string, BehaviorCountSpec>? ParseCounts(
        Dictionary<string, JsonValue> parent,
        string context)
    {
        if (!parent.TryGetValue("counts", out JsonValue? val) || val.Kind == JsonKind.Null)
        {
            return null;
        }

        Dictionary<string, JsonValue> obj = ExpectObject(val, $"{context}.counts");
        Dictionary<string, BehaviorCountSpec> result = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, JsonValue> kvp in obj)
        {
            Dictionary<string, JsonValue> specObj = ExpectObject(kvp.Value, $"{context}.counts.{kvp.Key}");
            RejectUnknownProperties(specObj, "BehaviorCountSpec", s_countSpecProps);

            int cap = RequireInt(specObj, "cap", $"BehaviorCountSpec({kvp.Key})");
            CountScope scope = OptionalCountScope(specObj, "scope", $"BehaviorCountSpec({kvp.Key})") ?? CountScope.Node;
            NextTarget exhausted = OptionalNextTarget(specObj, "exhausted", $"BehaviorCountSpec({kvp.Key})") ?? FlowDirective.Escalate;
            string? exhaustedReason = OptionalString(specObj, "exhaustedReason", $"BehaviorCountSpec({kvp.Key})");

            result[kvp.Key] = new BehaviorCountSpec
            {
                Cap = cap,
                Scope = scope,
                Exhausted = exhausted,
                ExhaustedReason = exhaustedReason,
            };
        }

        return result;
    }

    private static BehaviorNode ParseNode(JsonValue value, string context)
    {
        Dictionary<string, JsonValue> obj = ExpectObject(value, context);
        string kind = RequireString(obj, "kind", context);

        string? id = OptionalString(obj, "id", context);
        string? doc = OptionalString(obj, "doc", context);
        IReadOnlyDictionary<string, BehaviorCountSpec>? counts = ParseCounts(obj, context);

        switch (kind)
        {
            case "select":
                RejectUnknownProperties(obj, "SelectNode", s_selectProps);
                return new SelectNode
                {
                    Id = id,
                    Doc = doc,
                    Counts = counts,
                    Children = RequireChildren(obj, "children", context),
                };

            case "fallback":
                RejectUnknownProperties(obj, "FallbackNode", s_fallbackProps);
                return new FallbackNode
                {
                    Id = id,
                    Doc = doc,
                    Counts = counts,
                    Children = RequireChildren(obj, "children", context),
                    Otherwise = OptionalNextTarget(obj, "otherwise", context),
                };

            case "sequence":
                RejectUnknownProperties(obj, "SequenceNode", s_sequenceProps);
                return new SequenceNode
                {
                    Id = id,
                    Doc = doc,
                    Counts = counts,
                    Children = RequireChildren(obj, "children", context),
                    OnFail = OptionalNextTarget(obj, "onFail", context),
                };

            case "parallel":
                RejectUnknownProperties(obj, "ParallelNode", s_parallelProps);
                return new ParallelNode
                {
                    Id = id,
                    Doc = doc,
                    Counts = counts,
                    Join = OptionalParallelJoinMode(obj, "join", context) ?? ParallelJoinMode.All,
                    Quorum = OptionalInt(obj, "quorum", context) ?? 0,
                    Children = RequireChildren(obj, "children", context),
                    OnFail = OptionalNextTarget(obj, "onFail", context),
                    SpendOnFail = OptionalString(obj, "spendOnFail", context),
                };

            case "agent":
                RejectUnknownProperties(obj, "AgentNode", s_agentProps);
                return new AgentNode
                {
                    Id = id,
                    Doc = doc,
                    Counts = counts,
                    AgentSlug = RequireString(obj, "agentSlug", context),
                    SessionMode = OptionalString(obj, "sessionMode", context) ?? "spawn",
                    PromptTemplate = OptionalString(obj, "promptTemplate", context),
                    MutatesWorkspace = OptionalBool(obj, "mutatesWorkspace", context) ?? false,
                    ProducesArtifacts = OptionalStringList(obj, "producesArtifacts", context),
                    RequiresGates = OptionalStringList(obj, "requiresGates", context),
                    DoneCue = OptionalString(obj, "doneCue", context) ?? "work.ok",
                    FailCue = obj.ContainsKey("failCue") ? OptionalString(obj, "failCue", context) : "work.fail",
                    SpendOnFail = OptionalString(obj, "spendOnFail", context),
                    OnFail = OptionalNextTarget(obj, "onFail", context),
                    Placement = OptionalPlacement(obj, "placement", context),
                };

            case "gate":
                RejectUnknownProperties(obj, "GateNode", s_gateProps);
                return new GateNode
                {
                    Id = id,
                    Doc = doc,
                    Counts = counts,
                    GateName = RequireString(obj, "gateName", context),
                    RequiresGates = OptionalStringList(obj, "requiresGates", context),
                    PassCue = OptionalString(obj, "passCue", context) ?? "verify.pass",
                    FailCue = OptionalString(obj, "failCue", context) ?? "verify.fail",
                    MarkGateOnPass = OptionalBool(obj, "markGateOnPass", context) ?? true,
                    ClearGatesOnFail = OptionalBool(obj, "clearGatesOnFail", context) ?? false,
                    SpendOnFail = OptionalString(obj, "spendOnFail", context),
                    OnFail = OptionalNextTarget(obj, "onFail", context),
                    Placement = OptionalPlacement(obj, "placement", context),
                };

            case "await":
                RejectUnknownProperties(obj, "AwaitNode", s_awaitProps);
                return new AwaitNode
                {
                    Id = id,
                    Doc = doc,
                    Counts = counts,
                    GateName = OptionalString(obj, "gateName", context),
                    Reason = OptionalString(obj, "reason", context),
                    RequiresGates = OptionalStringList(obj, "requiresGates", context),
                    Branches = OptionalRuleList(obj, "branches", context),
                    Otherwise = OptionalNextTarget(obj, "otherwise", context),
                };

            case "rule":
                return ParseRuleFromObject(obj, id, doc, counts, context);

            case "use":
                RejectUnknownProperties(obj, "UseNode", s_useProps);
                return new UseNode
                {
                    Id = id,
                    Doc = doc,
                    Counts = counts,
                    Target = RequireString(obj, "target", context),
                };

            case "directive":
                RejectUnknownProperties(obj, "DirectiveNode", s_directiveProps);
                return new DirectiveNode
                {
                    Id = id,
                    Doc = doc,
                    Counts = counts,
                    Then = RequireNextTarget(obj, "then", context),
                    Spends = OptionalStringList(obj, "spends", context),
                    MarkGatePassed = OptionalString(obj, "markGatePassed", context),
                    ClearPassedGates = OptionalBool(obj, "clearPassedGates", context) ?? false,
                    Reason = OptionalString(obj, "reason", context),
                };

            default:
                throw new FormatException($"Unknown BehaviorNode kind '{kind}' in {context}.");
        }
    }

    private static RuleNode ParseRuleFromObject(
        Dictionary<string, JsonValue> obj,
        string? id,
        string? doc,
        IReadOnlyDictionary<string, BehaviorCountSpec>? counts,
        string context)
    {
        RejectUnknownProperties(obj, "RuleNode", s_ruleProps);
        if (!obj.TryGetValue("when", out JsonValue? whenVal))
        {
            throw new FormatException($"RuleNode is missing required property 'when' in {context}.");
        }

        CuePattern whenPattern = ParseCuePattern(whenVal, $"{context}.when");
        NextTarget then = RequireNextTarget(obj, "then", context);

        return new RuleNode
        {
            Id = id,
            Doc = doc,
            Counts = counts,
            When = whenPattern,
            Guard = OptionalString(obj, "guard", context),
            Spends = OptionalStringList(obj, "spends", context),
            Once = OptionalOnceScope(obj, "once", context) ?? OnceScope.None,
            ByOwner = OptionalBool(obj, "byOwner", context) ?? false,
            RequiredArtifact = OptionalString(obj, "requiredArtifact", context),
            RequiresGates = OptionalStringList(obj, "requiresGates", context),
            MarkGatePassed = OptionalString(obj, "markGatePassed", context),
            ClearPassedGates = OptionalBool(obj, "clearPassedGates", context) ?? false,
            BudgetCostUsd = OptionalDecimal(obj, "budgetCostUsd", context),
            Then = then,
            Reason = OptionalString(obj, "reason", context),
        };
    }

    private static List<BehaviorChild> RequireChildren(
        Dictionary<string, JsonValue> obj,
        string prop,
        string context)
    {
        if (!obj.TryGetValue(prop, out JsonValue? val) || val.Kind != JsonKind.Array)
        {
            throw new FormatException($"{context} is missing required array property '{prop}'.");
        }

        List<JsonValue> arr = val.ArrayValue!;
        List<BehaviorChild> children = new(arr.Count);
        for (int i = 0; i < arr.Count; i++)
        {
            JsonValue item = arr[i];
            if (item.Kind == JsonKind.String)
            {
                children.Add(BehaviorChild.FromRef(item.StringValue!));
            }
            else if (item.Kind == JsonKind.Object)
            {
                children.Add(BehaviorChild.FromNode(ParseNode(item, $"{context}.{prop}[{i}]")));
            }
            else
            {
                throw new FormatException($"Expected string node reference or inline node object in {context}.{prop}[{i}].");
            }
        }

        return children;
    }

    private static List<RuleNode> OptionalRuleList(
        Dictionary<string, JsonValue> obj,
        string prop,
        string context)
    {
        if (!obj.TryGetValue(prop, out JsonValue? val) || val.Kind == JsonKind.Null)
        {
            return [];
        }

        if (val.Kind != JsonKind.Array)
        {
            throw new FormatException($"Expected array for property '{prop}' in {context}.");
        }

        List<JsonValue> arr = val.ArrayValue!;
        List<RuleNode> rules = new(arr.Count);
        for (int i = 0; i < arr.Count; i++)
        {
            string itemCtx = $"{context}.{prop}[{i}]";
            Dictionary<string, JsonValue> ruleObj = ExpectObject(arr[i], itemCtx);
            if (ruleObj.TryGetValue("kind", out JsonValue? kindVal) && kindVal.Kind == JsonKind.String &&
                !string.Equals(kindVal.StringValue, "rule", StringComparison.Ordinal))
            {
                throw new FormatException($"Expected 'rule' node in {itemCtx}, got '{kindVal.StringValue}'.");
            }

            rules.Add(ParseRuleFromObject(
                ruleObj,
                OptionalString(ruleObj, "id", itemCtx),
                OptionalString(ruleObj, "doc", itemCtx),
                ParseCounts(ruleObj, itemCtx),
                itemCtx));
        }

        return rules;
    }

    private static CuePattern ParseCuePattern(JsonValue val, string context)
    {
        if (val.Kind == JsonKind.String)
        {
            return CuePattern.FromCue(val.StringValue!);
        }

        if (val.Kind == JsonKind.Array)
        {
            List<JsonValue> arr = val.ArrayValue!;
            string[] cues = new string[arr.Count];
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i].Kind != JsonKind.String)
                {
                    throw new FormatException($"Expected string cue in {context}[{i}].");
                }

                cues[i] = arr[i].StringValue!;
            }

            return new CuePattern(cues);
        }

        throw new FormatException($"Expected string or string array for cue pattern in {context}.");
    }

    private static NextTarget RequireNextTarget(Dictionary<string, JsonValue> obj, string prop, string context)
    {
        if (!obj.TryGetValue(prop, out JsonValue? val) || val.Kind != JsonKind.String)
        {
            throw new FormatException($"{context} is missing required string property '{prop}'.");
        }

        return NextTarget.Parse(val.StringValue!);
    }

    private static NextTarget? OptionalNextTarget(Dictionary<string, JsonValue> obj, string prop, string context)
    {
        if (!obj.TryGetValue(prop, out JsonValue? val) || val.Kind == JsonKind.Null)
        {
            return null;
        }

        if (val.Kind != JsonKind.String)
        {
            throw new FormatException($"Expected string for property '{prop}' in {context}.");
        }

        return NextTarget.Parse(val.StringValue!);
    }

    private static Dictionary<string, JsonValue> ExpectObject(JsonValue val, string context)
    {
        if (val.Kind != JsonKind.Object)
        {
            throw new FormatException($"Expected JSON object for {context}.");
        }

        return val.ObjectValue!;
    }

    private static void RejectUnknownProperties(
        Dictionary<string, JsonValue> obj,
        string typeName,
        HashSet<string> allowed)
    {
        foreach (string key in obj.Keys)
        {
            if (!allowed.Contains(key))
            {
                throw new FormatException($"Unknown property '{key}' on {typeName}.");
            }
        }
    }

    private static string RequireString(Dictionary<string, JsonValue> obj, string prop, string context)
    {
        if (!obj.TryGetValue(prop, out JsonValue? val) || val.Kind != JsonKind.String)
        {
            throw new FormatException($"{context} is missing required string property '{prop}'.");
        }

        return val.StringValue!;
    }

    private static string? OptionalString(Dictionary<string, JsonValue> obj, string prop, string context)
    {
        if (!obj.TryGetValue(prop, out JsonValue? val) || val.Kind == JsonKind.Null)
        {
            return null;
        }

        if (val.Kind != JsonKind.String)
        {
            throw new FormatException($"Expected string for property '{prop}' in {context}.");
        }

        return val.StringValue!;
    }

    private static string[]? OptionalStringList(Dictionary<string, JsonValue> obj, string prop, string context)
    {
        if (!obj.TryGetValue(prop, out JsonValue? val) || val.Kind == JsonKind.Null)
        {
            return null;
        }

        if (val.Kind != JsonKind.Array)
        {
            throw new FormatException($"Expected string array for property '{prop}' in {context}.");
        }

        List<JsonValue> arr = val.ArrayValue!;
        string[] list = new string[arr.Count];
        for (int i = 0; i < arr.Count; i++)
        {
            if (arr[i].Kind != JsonKind.String)
            {
                throw new FormatException($"Expected string item in {context}.{prop}[{i}].");
            }

            list[i] = arr[i].StringValue!;
        }

        return list;
    }

    private static bool? OptionalBool(Dictionary<string, JsonValue> obj, string prop, string context)
    {
        if (!obj.TryGetValue(prop, out JsonValue? val) || val.Kind == JsonKind.Null)
        {
            return null;
        }

        if (val.Kind != JsonKind.Bool)
        {
            throw new FormatException($"Expected boolean for property '{prop}' in {context}.");
        }

        return val.BoolValue;
    }

    private static int RequireInt(Dictionary<string, JsonValue> obj, string prop, string context)
    {
        if (!obj.TryGetValue(prop, out JsonValue? val) || val.Kind != JsonKind.Number)
        {
            throw new FormatException($"{context} is missing required integer property '{prop}'.");
        }

        if (!int.TryParse(val.NumberText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
        {
            throw new FormatException($"Invalid integer '{val.NumberText}' for property '{prop}' in {context}.");
        }

        return result;
    }

    private static int? OptionalInt(Dictionary<string, JsonValue> obj, string prop, string context)
    {
        if (!obj.TryGetValue(prop, out JsonValue? val) || val.Kind == JsonKind.Null)
        {
            return null;
        }

        if (val.Kind != JsonKind.Number)
        {
            throw new FormatException($"Expected integer for property '{prop}' in {context}.");
        }

        if (!int.TryParse(val.NumberText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
        {
            throw new FormatException($"Invalid integer '{val.NumberText}' for property '{prop}' in {context}.");
        }

        return result;
    }

    private static decimal? OptionalDecimal(Dictionary<string, JsonValue> obj, string prop, string context)
    {
        if (!obj.TryGetValue(prop, out JsonValue? val) || val.Kind == JsonKind.Null)
        {
            return null;
        }

        if (val.Kind != JsonKind.Number)
        {
            throw new FormatException($"Expected number for property '{prop}' in {context}.");
        }

        if (!decimal.TryParse(val.NumberText, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal result))
        {
            throw new FormatException($"Invalid decimal '{val.NumberText}' for property '{prop}' in {context}.");
        }

        return result;
    }

    private static CountScope? OptionalCountScope(Dictionary<string, JsonValue> obj, string prop, string context)
    {
        if (!obj.TryGetValue(prop, out JsonValue? val) || val.Kind == JsonKind.Null)
        {
            return null;
        }

        if (val.Kind == JsonKind.Number && int.TryParse(val.NumberText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num))
        {
            return num switch
            {
                1 => CountScope.Node,
                2 => CountScope.Run,
                _ => throw new FormatException($"Invalid CountScope value '{num}' in {context}."),
            };
        }

        if (val.Kind == JsonKind.String)
        {
            return val.StringValue!.ToLowerInvariant() switch
            {
                "node" => CountScope.Node,
                "run" => CountScope.Run,
                _ => throw new FormatException($"Invalid CountScope value '{val.StringValue}' in {context}."),
            };
        }

        throw new FormatException($"Invalid CountScope value in {context}.");
    }

    private static OnceScope? OptionalOnceScope(Dictionary<string, JsonValue> obj, string prop, string context)
    {
        if (!obj.TryGetValue(prop, out JsonValue? val) || val.Kind == JsonKind.Null)
        {
            return null;
        }

        if (val.Kind == JsonKind.Number && int.TryParse(val.NumberText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num))
        {
            return num switch
            {
                0 => OnceScope.None,
                1 => OnceScope.Node,
                2 => OnceScope.Run,
                _ => throw new FormatException($"Invalid OnceScope value '{num}' in {context}."),
            };
        }

        if (val.Kind == JsonKind.String)
        {
            return val.StringValue!.ToLowerInvariant() switch
            {
                "none" => OnceScope.None,
                "node" => OnceScope.Node,
                "run" => OnceScope.Run,
                _ => throw new FormatException($"Invalid OnceScope value '{val.StringValue}' in {context}."),
            };
        }

        throw new FormatException($"Invalid OnceScope value in {context}.");
    }

    private static ParallelJoinMode? OptionalParallelJoinMode(Dictionary<string, JsonValue> obj, string prop, string context)
    {
        if (!obj.TryGetValue(prop, out JsonValue? val) || val.Kind == JsonKind.Null)
        {
            return null;
        }

        if (val.Kind == JsonKind.Number && int.TryParse(val.NumberText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num))
        {
            return num switch
            {
                1 => ParallelJoinMode.All,
                2 => ParallelJoinMode.Any,
                3 => ParallelJoinMode.Quorum,
                _ => throw new FormatException($"Invalid ParallelJoinMode value '{num}' in {context}."),
            };
        }

        if (val.Kind == JsonKind.String)
        {
            return val.StringValue!.ToLowerInvariant() switch
            {
                "all" => ParallelJoinMode.All,
                "any" => ParallelJoinMode.Any,
                "quorum" => ParallelJoinMode.Quorum,
                _ => throw new FormatException($"Invalid ParallelJoinMode value '{val.StringValue}' in {context}."),
            };
        }

        throw new FormatException($"Invalid ParallelJoinMode value in {context}.");
    }

    private static NodePlacementSpec? OptionalPlacement(
        Dictionary<string, JsonValue> obj,
        string prop,
        string context)
    {
        if (!obj.TryGetValue(prop, out JsonValue? val) || val.Kind == JsonKind.Null)
        {
            return null;
        }

        string placementCtx = $"{context}.{prop}";
        Dictionary<string, JsonValue> placementObj = ExpectObject(val, placementCtx);
        RejectUnknownProperties(placementObj, "NodePlacementSpec", s_placementProps);

        return new NodePlacementSpec
        {
            TargetWorkerId = OptionalString(placementObj, "targetWorkerId", placementCtx),
            StrictTarget = OptionalBool(placementObj, "strictTarget", placementCtx) ?? false,
            PlacementTags = OptionalStringList(placementObj, "placementTags", placementCtx) ?? [],
            RequiredHostCapabilities = OptionalStringList(placementObj, "requiredHostCapabilities", placementCtx) ?? [],
        };
    }

    // ---- Canonical JSON writer for deterministic SHA-256 hashing ----

    private static void WriteDefinitionCanonical(StringBuilder sb, BehaviorTreeDefinition def)
    {
        sb.Append("{\"id\":");
        WriteJsonString(sb, def.Id);
        sb.Append(",\"version\":");
        WriteJsonString(sb, def.Version);
        if (def.ParentFlowHash is not null)
        {
            sb.Append(",\"parentFlowHash\":");
            WriteJsonString(sb, def.ParentFlowHash);
        }

        if (def.Doc is not null)
        {
            sb.Append(",\"doc\":");
            WriteJsonString(sb, def.Doc);
        }

        sb.Append(",\"root\":");
        WriteNodeCanonical(sb, def.Root);
        sb.Append(",\"nodes\":{");
        List<string> nodeKeys = new(def.Nodes.Keys);
        nodeKeys.Sort(StringComparer.Ordinal);
        for (int i = 0; i < nodeKeys.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            WriteJsonString(sb, nodeKeys[i]);
            sb.Append(':');
            WriteNodeCanonical(sb, def.Nodes[nodeKeys[i]]);
        }

        sb.Append("},\"limits\":{\"maxStepsPerTick\":");
        sb.Append(def.Limits.MaxStepsPerTick.ToString(CultureInfo.InvariantCulture));
        sb.Append("}}");
    }

    private static void WriteNodeCanonical(StringBuilder sb, BehaviorNode node)
    {
        sb.Append("{\"kind\":");
        switch (node)
        {
            case SelectNode select:
                WriteJsonString(sb, "select");
                WriteNodeBaseProps(sb, node);
                WriteChildrenProp(sb, "children", select.Children);
                break;

            case FallbackNode fallback:
                WriteJsonString(sb, "fallback");
                WriteNodeBaseProps(sb, node);
                WriteChildrenProp(sb, "children", fallback.Children);
                WriteOptionalStringProp(sb, "otherwise", fallback.Otherwise?.ToTokenString());
                break;

            case SequenceNode sequence:
                WriteJsonString(sb, "sequence");
                WriteNodeBaseProps(sb, node);
                WriteChildrenProp(sb, "children", sequence.Children);
                WriteOptionalStringProp(sb, "onFail", sequence.OnFail?.ToTokenString());
                break;

            case ParallelNode parallel:
                WriteJsonString(sb, "parallel");
                WriteNodeBaseProps(sb, node);
                sb.Append(",\"join\":");
                WriteJsonString(sb, parallel.Join.ToString().ToLowerInvariant());
                if (parallel.Quorum != 0)
                {
                    sb.Append(",\"quorum\":");
                    sb.Append(parallel.Quorum.ToString(CultureInfo.InvariantCulture));
                }

                WriteChildrenProp(sb, "children", parallel.Children);
                WriteOptionalStringProp(sb, "onFail", parallel.OnFail?.ToTokenString());
                WriteOptionalStringProp(sb, "spendOnFail", parallel.SpendOnFail);
                break;

            case AgentNode agent:
                WriteJsonString(sb, "agent");
                WriteNodeBaseProps(sb, node);
                WriteStringProp(sb, "agentSlug", agent.AgentSlug);
                WriteStringProp(sb, "sessionMode", agent.SessionMode);
                WriteOptionalStringProp(sb, "promptTemplate", agent.PromptTemplate);
                sb.Append(",\"mutatesWorkspace\":");
                sb.Append(agent.MutatesWorkspace ? "true" : "false");
                WriteOptionalStringListProp(sb, "producesArtifacts", agent.ProducesArtifacts);
                WriteOptionalStringListProp(sb, "requiresGates", agent.RequiresGates);
                WriteStringProp(sb, "doneCue", agent.DoneCue);
                WriteOptionalStringProp(sb, "failCue", agent.FailCue);
                WriteOptionalStringProp(sb, "spendOnFail", agent.SpendOnFail);
                WriteOptionalStringProp(sb, "onFail", agent.OnFail?.ToTokenString());
                WriteOptionalPlacementProp(sb, agent.Placement);
                break;

            case GateNode gate:
                WriteJsonString(sb, "gate");
                WriteNodeBaseProps(sb, node);
                WriteStringProp(sb, "gateName", gate.GateName);
                WriteOptionalStringListProp(sb, "requiresGates", gate.RequiresGates);
                WriteStringProp(sb, "passCue", gate.PassCue);
                WriteStringProp(sb, "failCue", gate.FailCue);
                sb.Append(",\"markGateOnPass\":");
                sb.Append(gate.MarkGateOnPass ? "true" : "false");
                sb.Append(",\"clearGatesOnFail\":");
                sb.Append(gate.ClearGatesOnFail ? "true" : "false");
                WriteOptionalStringProp(sb, "spendOnFail", gate.SpendOnFail);
                WriteOptionalStringProp(sb, "onFail", gate.OnFail?.ToTokenString());
                WriteOptionalPlacementProp(sb, gate.Placement);
                break;

            case AwaitNode awaitNode:
                WriteJsonString(sb, "await");
                WriteNodeBaseProps(sb, node);
                WriteOptionalStringProp(sb, "gateName", awaitNode.GateName);
                WriteOptionalStringProp(sb, "reason", awaitNode.Reason);
                WriteOptionalStringListProp(sb, "requiresGates", awaitNode.RequiresGates);
                sb.Append(",\"branches\":[");
                for (int i = 0; i < awaitNode.Branches.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',');
                    }

                    WriteNodeCanonical(sb, awaitNode.Branches[i]);
                }

                sb.Append(']');
                WriteOptionalStringProp(sb, "otherwise", awaitNode.Otherwise?.ToTokenString());
                break;

            case RuleNode rule:
                WriteJsonString(sb, "rule");
                WriteNodeBaseProps(sb, node);
                sb.Append(",\"when\":");
                IReadOnlyList<string> cues = rule.When.Values;
                if (cues.Count == 1)
                {
                    WriteJsonString(sb, cues[0]);
                }
                else
                {
                    sb.Append('[');
                    for (int i = 0; i < cues.Count; i++)
                    {
                        if (i > 0)
                        {
                            sb.Append(',');
                        }

                        WriteJsonString(sb, cues[i]);
                    }

                    sb.Append(']');
                }

                WriteOptionalStringProp(sb, "guard", rule.Guard);
                WriteOptionalStringListProp(sb, "spends", rule.Spends);
                if (rule.Once != OnceScope.None)
                {
                    sb.Append(",\"once\":");
                    WriteJsonString(sb, rule.Once.ToString().ToLowerInvariant());
                }

                if (rule.ByOwner)
                {
                    sb.Append(",\"byOwner\":true");
                }

                WriteOptionalStringProp(sb, "requiredArtifact", rule.RequiredArtifact);
                WriteOptionalStringListProp(sb, "requiresGates", rule.RequiresGates);
                WriteOptionalStringProp(sb, "markGatePassed", rule.MarkGatePassed);
                if (rule.ClearPassedGates)
                {
                    sb.Append(",\"clearPassedGates\":true");
                }

                if (rule.BudgetCostUsd.HasValue)
                {
                    sb.Append(",\"budgetCostUsd\":");
                    sb.Append(rule.BudgetCostUsd.Value.ToString(CultureInfo.InvariantCulture));
                }

                WriteStringProp(sb, "then", rule.Then.ToTokenString());
                WriteOptionalStringProp(sb, "reason", rule.Reason);
                break;

            case UseNode use:
                WriteJsonString(sb, "use");
                WriteNodeBaseProps(sb, node);
                WriteStringProp(sb, "target", use.Target);
                break;

            case DirectiveNode directive:
                WriteJsonString(sb, "directive");
                WriteNodeBaseProps(sb, node);
                WriteStringProp(sb, "then", directive.Then.ToTokenString());
                WriteOptionalStringListProp(sb, "spends", directive.Spends);
                WriteOptionalStringProp(sb, "markGatePassed", directive.MarkGatePassed);
                if (directive.ClearPassedGates)
                {
                    sb.Append(",\"clearPassedGates\":true");
                }

                WriteOptionalStringProp(sb, "reason", directive.Reason);
                break;

            default:
                throw new InvalidOperationException($"Unsupported node type '{node.GetType().Name}'.");
        }

        sb.Append('}');
    }

    private static void WriteNodeBaseProps(StringBuilder sb, BehaviorNode node)
    {
        WriteOptionalStringProp(sb, "id", node.Id);
        WriteOptionalStringProp(sb, "doc", node.Doc);
        if (node.Counts is { Count: > 0 } counts)
        {
            sb.Append(",\"counts\":{");
            List<string> keys = new(counts.Keys);
            keys.Sort(StringComparer.Ordinal);
            for (int i = 0; i < keys.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                BehaviorCountSpec spec = counts[keys[i]];
                WriteJsonString(sb, keys[i]);
                sb.Append(":{\"cap\":");
                sb.Append(spec.Cap.ToString(CultureInfo.InvariantCulture));
                sb.Append(",\"scope\":");
                WriteJsonString(sb, spec.Scope.ToString().ToLowerInvariant());
                sb.Append(",\"exhausted\":");
                WriteJsonString(sb, spec.Exhausted.ToTokenString());
                WriteOptionalStringProp(sb, "exhaustedReason", spec.ExhaustedReason);
                sb.Append('}');
            }

            sb.Append('}');
        }
    }

    private static void WriteChildrenProp(StringBuilder sb, string name, IReadOnlyList<BehaviorChild> children)
    {
        sb.Append(",\"");
        sb.Append(name);
        sb.Append("\":[");
        for (int i = 0; i < children.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            BehaviorChild child = children[i];
            if (child.IsRef)
            {
                WriteJsonString(sb, child.RefName!);
            }
            else if (child.InlineNode is not null)
            {
                WriteNodeCanonical(sb, child.InlineNode);
            }
            else
            {
                sb.Append("null");
            }
        }

        sb.Append(']');
    }

    private static void WriteStringProp(StringBuilder sb, string name, string value)
    {
        sb.Append(",\"");
        sb.Append(name);
        sb.Append("\":");
        WriteJsonString(sb, value);
    }

    private static void WriteOptionalStringProp(StringBuilder sb, string name, string? value)
    {
        if (value is null)
        {
            return;
        }

        WriteStringProp(sb, name, value);
    }

    private static void WriteOptionalStringListProp(StringBuilder sb, string name, IReadOnlyList<string>? values)
    {
        if (values is null)
        {
            return;
        }

        sb.Append(",\"");
        sb.Append(name);
        sb.Append("\":[");
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            WriteJsonString(sb, values[i]);
        }

        sb.Append(']');
    }

    private static void WriteOptionalPlacementProp(StringBuilder sb, NodePlacementSpec? placement)
    {
        if (placement is null)
        {
            return;
        }

        sb.Append(",\"placement\":{");
        bool wroteProp = false;
        if (placement.TargetWorkerId is not null)
        {
            sb.Append("\"targetWorkerId\":");
            WriteJsonString(sb, placement.TargetWorkerId);
            wroteProp = true;
        }

        if (wroteProp)
        {
            sb.Append(',');
        }

        sb.Append("\"strictTarget\":");
        sb.Append(placement.StrictTarget ? "true" : "false");
        WriteOptionalStringListProp(sb, "placementTags", placement.PlacementTags);
        WriteOptionalStringListProp(sb, "requiredHostCapabilities", placement.RequiredHostCapabilities);
        sb.Append('}');
    }

    internal static void WriteJsonString(StringBuilder sb, string value)
    {
        sb.Append('"');
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20)
                    {
                        sb.Append("\\u");
                        sb.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        sb.Append('"');
    }

    // ---- Allowed property sets (mirrors UnmappedMemberHandling.Disallow) ----

    private static readonly HashSet<string> s_definitionProps = new(StringComparer.Ordinal)
    {
        "id", "version", "parentFlowHash", "doc", "root", "nodes", "limits",
    };

    private static readonly HashSet<string> s_limitsProps = new(StringComparer.Ordinal)
    {
        "maxStepsPerTick",
    };

    private static readonly HashSet<string> s_countSpecProps = new(StringComparer.Ordinal)
    {
        "cap", "scope", "exhausted", "exhaustedReason",
    };

    private static readonly HashSet<string> s_selectProps = new(StringComparer.Ordinal)
    {
        "kind", "id", "doc", "counts", "children",
    };

    private static readonly HashSet<string> s_fallbackProps = new(StringComparer.Ordinal)
    {
        "kind", "id", "doc", "counts", "children", "otherwise",
    };

    private static readonly HashSet<string> s_sequenceProps = new(StringComparer.Ordinal)
    {
        "kind", "id", "doc", "counts", "children", "onFail",
    };

    private static readonly HashSet<string> s_parallelProps = new(StringComparer.Ordinal)
    {
        "kind", "id", "doc", "counts", "join", "quorum", "children", "onFail", "spendOnFail",
    };

    private static readonly HashSet<string> s_agentProps = new(StringComparer.Ordinal)
    {
        "kind", "id", "doc", "counts",
        "agentSlug", "sessionMode", "promptTemplate", "mutatesWorkspace",
        "producesArtifacts", "requiresGates", "doneCue", "failCue",
        "spendOnFail", "onFail", "placement",
    };

    private static readonly HashSet<string> s_gateProps = new(StringComparer.Ordinal)
    {
        "kind", "id", "doc", "counts",
        "gateName", "requiresGates", "passCue", "failCue",
        "markGateOnPass", "clearGatesOnFail", "spendOnFail", "onFail", "placement",
    };

    private static readonly HashSet<string> s_placementProps = new(StringComparer.Ordinal)
    {
        "targetWorkerId", "strictTarget", "placementTags", "requiredHostCapabilities",
    };

    private static readonly HashSet<string> s_awaitProps = new(StringComparer.Ordinal)
    {
        "kind", "id", "doc", "counts",
        "gateName", "reason", "requiresGates", "branches", "otherwise",
    };

    private static readonly HashSet<string> s_ruleProps = new(StringComparer.Ordinal)
    {
        "kind", "id", "doc", "counts",
        "when", "guard", "spends", "once", "byOwner",
        "requiredArtifact", "requiresGates", "markGatePassed",
        "clearPassedGates", "budgetCostUsd", "then", "reason",
    };

    private static readonly HashSet<string> s_useProps = new(StringComparer.Ordinal)
    {
        "kind", "id", "doc", "counts", "target",
    };

    private static readonly HashSet<string> s_directiveProps = new(StringComparer.Ordinal)
    {
        "kind", "id", "doc", "counts",
        "then", "spends", "markGatePassed", "clearPassedGates", "reason",
    };

    // ---- Lightweight JSON DOM & recursive-descent lexer/parser ----

    private enum JsonKind
    {
        Null,
        Bool,
        Number,
        String,
        Array,
        Object,
    }

    private sealed class JsonValue
    {
        public static readonly JsonValue Null = new(JsonKind.Null);
        public static readonly JsonValue True = new(JsonKind.Bool) { BoolValue = true };
        public static readonly JsonValue False = new(JsonKind.Bool) { BoolValue = false };

        public JsonValue(JsonKind kind)
        {
            Kind = kind;
        }

        public JsonKind Kind { get; }

        public bool BoolValue { get; private set; }

        public string? NumberText { get; set; }

        public string? StringValue { get; set; }

        public List<JsonValue>? ArrayValue { get; set; }

        public Dictionary<string, JsonValue>? ObjectValue { get; set; }
    }

    private struct JsonReader
    {
        private readonly string _json;

        public JsonReader(string json)
        {
            _json = json;
            Position = 0;
        }

        public int Position { get; private set; }

        public readonly bool IsAtEnd => Position >= _json.Length;

        public void SkipWhitespace()
        {
            while (Position < _json.Length)
            {
                char c = _json[Position];
                if (c is ' ' or '\t' or '\r' or '\n')
                {
                    Position++;
                }
                else
                {
                    break;
                }
            }
        }

        public JsonValue ReadValue(int depth)
        {
            if (depth > MaxDepth)
            {
                throw new FormatException($"JSON exceeds maximum nesting depth of {MaxDepth}.");
            }

            SkipWhitespace();
            if (IsAtEnd)
            {
                throw new FormatException("Unexpected end of JSON input.");
            }

            char c = _json[Position];
            switch (c)
            {
                case '{': return ReadObject(depth + 1);
                case '[': return ReadArray(depth + 1);
                case '"': return new JsonValue(JsonKind.String) { StringValue = ReadString() };
                case 't': ExpectLiteral("true"); return JsonValue.True;
                case 'f': ExpectLiteral("false"); return JsonValue.False;
                case 'n': ExpectLiteral("null"); return JsonValue.Null;
                case '-':
                case >= '0' and <= '9':
                    return new JsonValue(JsonKind.Number) { NumberText = ReadNumber() };
                default:
                    throw new FormatException($"Unexpected character '{c}' at position {Position}.");
            }
        }

        private JsonValue ReadObject(int depth)
        {
            Position++; // '{'
            Dictionary<string, JsonValue> obj = new(StringComparer.Ordinal);
            SkipWhitespace();
            if (!IsAtEnd && _json[Position] == '}')
            {
                Position++;
                return new JsonValue(JsonKind.Object) { ObjectValue = obj };
            }

            while (true)
            {
                SkipWhitespace();
                if (IsAtEnd || _json[Position] != '"')
                {
                    throw new FormatException($"Expected string property name at position {Position}.");
                }

                string key = ReadString();
                SkipWhitespace();
                if (IsAtEnd || _json[Position] != ':')
                {
                    throw new FormatException($"Expected ':' after property '{key}' at position {Position}.");
                }

                Position++;
                JsonValue val = ReadValue(depth);
                obj[key] = val;

                SkipWhitespace();
                if (IsAtEnd)
                {
                    throw new FormatException("Unterminated JSON object.");
                }

                char sep = _json[Position++];
                if (sep == '}')
                {
                    break;
                }

                if (sep != ',')
                {
                    throw new FormatException($"Expected ',' or '}}' at position {Position - 1}.");
                }
            }

            return new JsonValue(JsonKind.Object) { ObjectValue = obj };
        }

        private JsonValue ReadArray(int depth)
        {
            Position++; // '['
            List<JsonValue> arr = new();
            SkipWhitespace();
            if (!IsAtEnd && _json[Position] == ']')
            {
                Position++;
                return new JsonValue(JsonKind.Array) { ArrayValue = arr };
            }

            while (true)
            {
                arr.Add(ReadValue(depth));
                SkipWhitespace();
                if (IsAtEnd)
                {
                    throw new FormatException("Unterminated JSON array.");
                }

                char sep = _json[Position++];
                if (sep == ']')
                {
                    break;
                }

                if (sep != ',')
                {
                    throw new FormatException($"Expected ',' or ']' at position {Position - 1}.");
                }
            }

            return new JsonValue(JsonKind.Array) { ArrayValue = arr };
        }

        private string ReadString()
        {
            Position++; // opening '"'
            StringBuilder? sb = null;
            int start = Position;

            while (Position < _json.Length)
            {
                char c = _json[Position++];
                if (c == '"')
                {
                    if (sb is null)
                    {
                        return _json.Substring(start, Position - start - 1);
                    }

                    sb.Append(_json, start, Position - start - 1);
                    return sb.ToString();
                }

                if (c == '\\')
                {
                    sb ??= new StringBuilder();
                    sb.Append(_json, start, Position - start - 1);
                    if (IsAtEnd)
                    {
                        throw new FormatException("Unterminated escape sequence in JSON string.");
                    }

                    char esc = _json[Position++];
                    switch (esc)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (Position + 4 > _json.Length)
                            {
                                throw new FormatException("Incomplete \\u escape sequence in JSON string.");
                            }

                            string hex = _json.Substring(Position, 4);
                            if (!int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int codeUnit))
                            {
                                throw new FormatException($"Invalid \\u escape sequence '\\u{hex}' in JSON string.");
                            }

                            sb.Append((char)codeUnit);
                            Position += 4;
                            break;
                        default:
                            throw new FormatException($"Invalid escape character '\\{esc}' in JSON string.");
                    }

                    start = Position;
                }
                else if (c < 0x20)
                {
                    throw new FormatException($"Unescaped control character at position {Position - 1}.");
                }
            }

            throw new FormatException("Unterminated JSON string.");
        }

        private string ReadNumber()
        {
            int start = Position;
            if (_json[Position] == '-')
            {
                Position++;
            }

            if (IsAtEnd)
            {
                throw new FormatException($"Invalid number at position {start}.");
            }

            if (_json[Position] == '0')
            {
                Position++;
            }
            else if (_json[Position] is >= '1' and <= '9')
            {
                while (Position < _json.Length && _json[Position] is >= '0' and <= '9')
                {
                    Position++;
                }
            }
            else
            {
                throw new FormatException($"Invalid number at position {start}.");
            }

            if (Position < _json.Length && _json[Position] == '.')
            {
                Position++;
                if (IsAtEnd || _json[Position] is < '0' or > '9')
                {
                    throw new FormatException($"Invalid fractional number at position {start}.");
                }

                while (Position < _json.Length && _json[Position] is >= '0' and <= '9')
                {
                    Position++;
                }
            }

            if (Position < _json.Length && (_json[Position] is 'e' or 'E'))
            {
                Position++;
                if (Position < _json.Length && (_json[Position] is '+' or '-'))
                {
                    Position++;
                }

                if (IsAtEnd || _json[Position] is < '0' or > '9')
                {
                    throw new FormatException($"Invalid exponent in number at position {start}.");
                }

                while (Position < _json.Length && _json[Position] is >= '0' and <= '9')
                {
                    Position++;
                }
            }

            return _json.Substring(start, Position - start);
        }

        private void ExpectLiteral(string literal)
        {
            if (Position + literal.Length > _json.Length ||
                string.Compare(_json, Position, literal, 0, literal.Length, StringComparison.Ordinal) != 0)
            {
                throw new FormatException($"Expected '{literal}' at position {Position}.");
            }

            Position += literal.Length;
        }
    }
}

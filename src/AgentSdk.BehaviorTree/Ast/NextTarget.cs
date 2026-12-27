#if !NETSTANDARD2_0
using System.Text.Json.Serialization;
#endif

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Value-union representing either a built-in <see cref="FlowDirective"/> or a directed jump to a named node.
/// </summary>
/// <param name="Directive">Built-in directive when non-null.</param>
/// <param name="TargetNodeName">Named node target when non-null.</param>
#if !NETSTANDARD2_0
[JsonConverter(typeof(NextTargetJsonConverter))]
#endif
public readonly record struct NextTarget(FlowDirective? Directive, string? TargetNodeName)
{
    /// <summary>True when targeting a named node rather than a directive.</summary>
    public bool IsNodeRef => TargetNodeName is not null;

    /// <summary>Parses a JSON token string into either a reserved lowercase <see cref="FlowDirective"/> or a node name.</summary>
    public static NextTarget Parse(string token) => token switch
    {
        "succeed" => new(FlowDirective.Succeed, null),
        "fail" => new(FlowDirective.Fail, null),
        "retry" => new(FlowDirective.Retry, null),
        "park" => new(FlowDirective.Park, null),
        "resume" => new(FlowDirective.Resume, null),
        "complete" => new(FlowDirective.Complete, null),
        "escalate" => new(FlowDirective.Escalate, null),
        "abort" => new(FlowDirective.Abort, null),
        _ => new(null, token),
    };

    /// <summary>Formats this target as its canonical JSON token string.</summary>
    public string ToTokenString() => Directive switch
    {
        FlowDirective.Succeed => "succeed",
        FlowDirective.Fail => "fail",
        FlowDirective.Retry => "retry",
        FlowDirective.Park => "park",
        FlowDirective.Resume => "resume",
        FlowDirective.Complete => "complete",
        FlowDirective.Escalate => "escalate",
        FlowDirective.Abort => "abort",
        _ => TargetNodeName ?? "escalate",
    };

    /// <summary>Implicitly wraps a <see cref="FlowDirective"/>.</summary>
    public static implicit operator NextTarget(FlowDirective directive) => new(directive, null);

    /// <summary>Implicitly wraps a <see cref="NodeRef"/>.</summary>
    public static implicit operator NextTarget(NodeRef nodeRef) => new(null, nodeRef.Name);

    /// <summary>Implicitly parses a directive token or node name string.</summary>
    public static implicit operator NextTarget(string token) => Parse(token);

    /// <inheritdoc />
    public override string ToString() => ToTokenString();
}

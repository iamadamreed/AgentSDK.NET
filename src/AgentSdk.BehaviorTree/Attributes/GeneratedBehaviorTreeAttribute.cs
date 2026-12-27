namespace AgentSdk.BehaviorTree;

/// <summary>
/// Marks a <c>partial</c> class or struct to be populated at compile time by the bundled
/// <c>AgentSdk.BehaviorTree.SourceGenerator</c> with a verified, zero-allocation bitmask reducer.
/// </summary>
/// <param name="jsonOrPath">
/// Inline Behavior Tree genome JSON (starting with <c>{</c>) or a relative path suffix matching a
/// <c>*.flow.json</c> item in <c>AdditionalFiles</c>.
/// </param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class GeneratedBehaviorTreeAttribute(string jsonOrPath) : Attribute
{
    /// <summary>
    /// Gets the inline JSON genome or relative <c>*.flow.json</c> path suffix.
    /// </summary>
    public string JsonOrPath { get; } = jsonOrPath;
}

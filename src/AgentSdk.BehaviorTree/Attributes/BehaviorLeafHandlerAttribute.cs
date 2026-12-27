namespace AgentSdk.BehaviorTree;

/// <summary>
/// Marks a method inside a <c>partial</c> class as a typed handler for a Behavior Tree effect
/// work-item payload type, wired at compile time by <c>AgentSdk.BehaviorTree.SourceGenerator</c>.
/// </summary>
/// <param name="payloadType">Work item payload discriminator (for example <c>"fx.spawn_agent"</c>).</param>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class BehaviorLeafHandlerAttribute(string payloadType) : Attribute
{
    /// <summary>
    /// Gets the work-item payload discriminator bound to this handler method.
    /// </summary>
    public string PayloadType { get; } = payloadType;
}

namespace AgentSdk.Abstractions.Prompts;

/// <summary>
/// Embedded textual context resource attached to a prompt.
/// </summary>
/// <param name="Uri">Logical URI identifying the embedded context.</param>
/// <param name="MediaType">MIME media type (for example <c>"text/markdown"</c>).</param>
/// <param name="Text">Textual payload of the embedded resource.</param>
public sealed record EmbeddedContextBlock(string Uri, string MediaType, string Text) : PromptContentBlock;

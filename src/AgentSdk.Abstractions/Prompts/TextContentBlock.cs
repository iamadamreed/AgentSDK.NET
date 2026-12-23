namespace AgentSdk.Abstractions.Prompts;

/// <summary>
/// Plain text prompt content block.
/// </summary>
/// <param name="Text">The text content.</param>
public sealed record TextContentBlock(string Text) : PromptContentBlock;

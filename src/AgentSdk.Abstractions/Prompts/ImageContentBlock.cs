namespace AgentSdk.Abstractions.Prompts;

/// <summary>
/// Base64-encoded image prompt content block.
/// </summary>
/// <param name="MediaType">MIME media type (for example <c>"image/png"</c>).</param>
/// <param name="Base64Data">Base64-encoded image payload.</param>
public sealed record ImageContentBlock(string MediaType, string Base64Data) : PromptContentBlock;

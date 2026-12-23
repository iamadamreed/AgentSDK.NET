namespace AgentSdk.Abstractions.Prompts;

/// <summary>
/// Base64-encoded audio prompt content block.
/// </summary>
/// <param name="MediaType">MIME media type (for example <c>"audio/wav"</c>).</param>
/// <param name="Base64Data">Base64-encoded audio payload.</param>
public sealed record AudioContentBlock(string MediaType, string Base64Data) : PromptContentBlock;

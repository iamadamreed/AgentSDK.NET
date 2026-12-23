using System.Text.Json.Serialization;

namespace AgentSdk.Abstractions.Prompts;

/// <summary>
/// Represents a user turn composed of one or more multimodal content blocks.
/// </summary>
/// <param name="Blocks">Ordered content blocks composing the prompt.</param>
public sealed record PromptInput(IReadOnlyList<PromptContentBlock> Blocks)
{
    /// <summary>
    /// Gets all text blocks concatenated with newline separators.
    /// </summary>
    [JsonIgnore]
    public string CombinedText => string.Join(
        '\n',
        Blocks.OfType<TextContentBlock>().Select(static b => b.Text));

    /// <summary>
    /// Creates a plain-text <see cref="PromptInput"/>.
    /// </summary>
    /// <param name="text">The prompt text.</param>
    public static PromptInput FromText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new PromptInput([new TextContentBlock(text)]);
    }

    /// <summary>
    /// Converts a string implicitly to a single-block text prompt.
    /// </summary>
    /// <param name="text">The prompt text.</param>
    public static implicit operator PromptInput(string text) => FromText(text);

    /// <summary>
    /// Explicit helper for converting a string to a <see cref="PromptInput"/>.
    /// </summary>
    /// <param name="text">The prompt text.</param>
    public static PromptInput ToPromptInput(string text) => FromText(text);
}

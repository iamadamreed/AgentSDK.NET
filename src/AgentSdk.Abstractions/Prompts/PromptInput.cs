using System.Text;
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
    public string CombinedText => GetCombinedText(Blocks);

    private static string GetCombinedText(IReadOnlyList<PromptContentBlock> blocks)
    {
        int count = blocks.Count;
        if (count == 0)
        {
            return string.Empty;
        }

        if (count == 1)
        {
            return blocks[0] is TextContentBlock single ? single.Text : string.Empty;
        }

        string? first = null;
        StringBuilder? builder = null;
        for (int i = 0; i < count; i++)
        {
            if (blocks[i] is not TextContentBlock textBlock)
            {
                continue;
            }

            if (first is null)
            {
                first = textBlock.Text;
                continue;
            }

            if (builder is null)
            {
                builder = new StringBuilder(first.Length + textBlock.Text.Length + 1);
                builder.Append(first);
            }

            builder.Append('\n').Append(textBlock.Text);
        }

        return builder is not null ? builder.ToString() : (first ?? string.Empty);
    }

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

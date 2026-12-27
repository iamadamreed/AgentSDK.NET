using System.Text;
using System.Text.Json;
using AgentSdk.Hosting.Processes.Execution;

namespace AgentSdk.Harness.Claude;

/// <summary>
/// Builds Claude <c>settings.json</c> hook stanza JSON pointing at an external hook shim command
/// only when <c>PreToolUse</c> or <c>PostToolUse</c> hooks are explicitly opted in.
/// </summary>
public static class ClaudeHookConfigBuilder
{
    /// <summary>
    /// Generates a Claude <c>settings.json</c> JSON fragment registering command hooks for the explicitly
    /// enabled lifecycle events. Returns <c>"{}"</c> when neither hook event is opted in.
    /// </summary>
    /// <param name="shimCommand">Command invoked by Claude Code to forward hook payloads to the shim.</param>
    /// <param name="enablePreToolUse">When <see langword="true"/>, emits a <c>PreToolUse</c> hook stanza.</param>
    /// <param name="enablePostToolUse">When <see langword="true"/>, emits a <c>PostToolUse</c> hook stanza.</param>
    /// <param name="matcher">Optional tool matcher pattern written to each stanza. Defaults to <c>"*"</c>.</param>
    /// <param name="timeoutSeconds">Optional per-hook timeout in seconds. Must be positive when specified.</param>
    /// <returns>Valid UTF-8 JSON suitable for Claude <c>settings.json</c>.</returns>
    public static string BuildSettingsJson(
        string shimCommand,
        bool enablePreToolUse = false,
        bool enablePostToolUse = false,
        string? matcher = "*",
        int? timeoutSeconds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shimCommand);
        if (shimCommand.Contains('\r', StringComparison.Ordinal)
            || shimCommand.Contains('\n', StringComparison.Ordinal)
            || shimCommand.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("Shim command must not contain CR, LF, or NUL characters.", nameof(shimCommand));
        }

        if (timeoutSeconds.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeoutSeconds.Value, 0, nameof(timeoutSeconds));
        }

        if (!enablePreToolUse && !enablePostToolUse)
        {
            return "{}";
        }

        string effectiveMatcher = string.IsNullOrWhiteSpace(matcher) ? "*" : matcher;
        using PooledBufferWriter buffer = new(256);
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WritePropertyName("hooks"u8);
            writer.WriteStartObject();

            if (enablePreToolUse)
            {
                WriteHookEventStanza(writer, "PreToolUse"u8, effectiveMatcher, shimCommand, timeoutSeconds);
            }

            if (enablePostToolUse)
            {
                WriteHookEventStanza(writer, "PostToolUse"u8, effectiveMatcher, shimCommand, timeoutSeconds);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteHookEventStanza(
        Utf8JsonWriter writer,
        ReadOnlySpan<byte> eventName,
        string matcher,
        string shimCommand,
        int? timeoutSeconds)
    {
        writer.WritePropertyName(eventName);
        writer.WriteStartArray();
        writer.WriteStartObject();
        writer.WriteString("matcher"u8, matcher);
        writer.WritePropertyName("hooks"u8);
        writer.WriteStartArray();
        writer.WriteStartObject();
        writer.WriteString("type"u8, "command"u8);
        writer.WriteString("command"u8, shimCommand);
        if (timeoutSeconds.HasValue)
        {
            writer.WriteNumber("timeout"u8, timeoutSeconds.Value);
        }

        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.WriteEndArray();
    }
}

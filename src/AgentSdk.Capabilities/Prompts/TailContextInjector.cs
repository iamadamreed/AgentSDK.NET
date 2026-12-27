using System.Text;
using AgentSdk.Abstractions.Security;
using AgentSdk.Capabilities.Skills;

namespace AgentSdk.Capabilities.Prompts;

/// <summary>
/// Builds cache-safe, tail-only dynamic context combining <see cref="SkillStatusProbeRunner.ProbeResult"/>
/// outputs and trigger-matched lesson snippets within a strict token budget while leaving the frozen
/// system prompt snapshot byte-identical.
/// </summary>
public static class TailContextInjector
{
    /// <summary>Strict maximum token budget for appended tail context.</summary>
    public const int DefaultMaxTokens = 1500;

    /// <summary>Heuristic character-per-token divisor used for deterministic budget accounting.</summary>
    public const int CharsPerToken = 4;

    /// <summary>Strict maximum character budget (<see cref="DefaultMaxTokens"/> * <see cref="CharsPerToken"/>).</summary>
    public const int DefaultMaxChars = DefaultMaxTokens * CharsPerToken;

    private const string HeaderLine = "## Dynamic Context\n";
    private const string ProbesHeading = "### Skill Status Probes\n";
    private const string LessonsHeading = "### Relevant Lessons\n";
    private const string Ellipsis = "...";

    /// <summary>
    /// Produces a cache-safe <see cref="TailContextResult"/> containing an untouched
    /// <paramref name="systemPromptSnapshot"/> and a budgeted tail block for the current turn.
    /// </summary>
    /// <param name="systemPromptSnapshot">Frozen system prompt snapshot; returned verbatim without modification.</param>
    /// <param name="turnPrompt">Current turn prompt text used for case-insensitive lesson trigger matching.</param>
    /// <param name="probeResults">Optional skill status probe results to append.</param>
    /// <param name="lessons">Optional lesson snippets filtered by trigger match against <paramref name="turnPrompt"/>.</param>
    /// <param name="maxTokens">Token budget cap (must be in <c>1..1500</c>).</param>
    /// <returns>Tuple-like result holding the unchanged system prompt snapshot and bounded tail text.</returns>
    public static TailContextResult Build(
        string systemPromptSnapshot,
        string turnPrompt,
        IReadOnlyList<SkillStatusProbeRunner.ProbeResult>? probeResults = null,
        IReadOnlyList<LessonSnippet>? lessons = null,
        int maxTokens = DefaultMaxTokens)
    {
        ArgumentNullException.ThrowIfNull(systemPromptSnapshot);
        ArgumentNullException.ThrowIfNull(turnPrompt);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTokens);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxTokens, DefaultMaxTokens);

        List<SkillStatusProbeRunner.ProbeResult> orderedProbes = SortProbes(probeResults);
        List<LessonSnippet> matchedLessons = MatchAndSortLessons(turnPrompt, lessons);
        if (orderedProbes.Count == 0 && matchedLessons.Count == 0)
        {
            return new TailContextResult(systemPromptSnapshot, string.Empty, 0, WasTruncated: false, [], []);
        }

        int maxChars = maxTokens * CharsPerToken;
        StringBuilder builder = new(Math.Min(maxChars, 1024));
        List<string> includedProbeNames = [];
        List<string> includedLessonIds = [];
        bool wasTruncated = false;

        if (!TryAppend(builder, HeaderLine, maxChars))
        {
            return new TailContextResult(systemPromptSnapshot, string.Empty, 0, WasTruncated: true, [], []);
        }

        wasTruncated |= AppendProbes(builder, orderedProbes, maxChars, includedProbeNames);
        wasTruncated |= AppendLessons(builder, matchedLessons, maxChars, includedLessonIds);

        string tail = includedProbeNames.Count == 0 && includedLessonIds.Count == 0
            ? string.Empty
            : builder.ToString().TrimEnd('\n');

        int estimatedTokens = EstimateTokens(tail);
        return new TailContextResult(
            systemPromptSnapshot,
            tail,
            estimatedTokens,
            wasTruncated,
            includedLessonIds,
            includedProbeNames);
    }

    /// <summary>
    /// Estimates the token count of <paramref name="text"/> using the ceiling <c>chars / 4</c> heuristic.
    /// </summary>
    /// <param name="text">Text to estimate.</param>
    /// <returns>Estimated non-negative token count.</returns>
    public static int EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        return (text.Length + CharsPerToken - 1) / CharsPerToken;
    }

    private static List<SkillStatusProbeRunner.ProbeResult> SortProbes(
        IReadOnlyList<SkillStatusProbeRunner.ProbeResult>? probeResults)
    {
        if (probeResults is null || probeResults.Count == 0)
        {
            return [];
        }

        List<SkillStatusProbeRunner.ProbeResult> sorted = [.. probeResults];
        sorted.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return sorted;
    }

    private static List<LessonSnippet> MatchAndSortLessons(
        string turnPrompt,
        IReadOnlyList<LessonSnippet>? lessons)
    {
        if (lessons is null || lessons.Count == 0 || turnPrompt.Length == 0)
        {
            return [];
        }

        List<LessonSnippet> matched = [];
        for (int i = 0; i < lessons.Count; i++)
        {
            LessonSnippet lesson = lessons[i];
            if (IsTriggered(turnPrompt, lesson))
            {
                matched.Add(lesson);
            }
        }

        matched.Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));
        return matched;
    }

    private static bool IsTriggered(string turnPrompt, LessonSnippet lesson)
    {
        if (lesson.Triggers.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < lesson.Triggers.Count; i++)
        {
            string trigger = lesson.Triggers[i];
            if (!string.IsNullOrWhiteSpace(trigger)
                && turnPrompt.Contains(trigger, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool AppendProbes(
        StringBuilder builder,
        List<SkillStatusProbeRunner.ProbeResult> probes,
        int maxChars,
        List<string> includedNames)
    {
        if (probes.Count == 0)
        {
            return false;
        }

        int checkpoint = builder.Length;
        if (!TryAppend(builder, ProbesHeading, maxChars))
        {
            return true;
        }

        bool truncated = false;
        for (int i = 0; i < probes.Count; i++)
        {
            SkillStatusProbeRunner.ProbeResult probe = probes[i];
            string status = probe.TimedOut ? "timeout" : probe.Succeeded ? "ok" : "fail";
            string redacted = SecretRedactor.Redact(probe.Output);

            if (TryAppendProbeLine(builder, status, probe.Name, redacted, maxChars, out bool lineTruncated))
            {
                includedNames.Add(probe.Name);
                truncated |= lineTruncated || probe.WasTruncated;
            }
            else
            {
                truncated = true;
                break;
            }
        }

        if (includedNames.Count == 0)
        {
            builder.Length = checkpoint;
        }

        return truncated;
    }

    private static bool AppendLessons(
        StringBuilder builder,
        List<LessonSnippet> lessons,
        int maxChars,
        List<string> includedIds)
    {
        if (lessons.Count == 0)
        {
            return false;
        }

        int checkpoint = builder.Length;
        if (!TryAppend(builder, LessonsHeading, maxChars))
        {
            return true;
        }

        bool truncated = false;
        for (int i = 0; i < lessons.Count; i++)
        {
            LessonSnippet lesson = lessons[i];
            string redacted = SecretRedactor.Redact(lesson.Content);

            if (TryAppendLessonLine(builder, lesson.Id, redacted, maxChars, out bool lineTruncated))
            {
                includedIds.Add(lesson.Id);
                truncated |= lineTruncated;
            }
            else
            {
                truncated = true;
                break;
            }
        }

        if (includedIds.Count == 0)
        {
            builder.Length = checkpoint;
        }

        return truncated;
    }

    private static bool TryAppend(StringBuilder builder, string text, int maxChars)
    {
        if (builder.Length + text.Length > maxChars)
        {
            return false;
        }

        builder.Append(text);
        return true;
    }

    private static bool TryAppendProbeLine(
        StringBuilder builder,
        string status,
        string name,
        string rawOutput,
        int maxChars,
        out bool wasTruncated)
    {
        int lineStart = builder.Length;
        int remaining = maxChars - lineStart;
        if (remaining <= 0)
        {
            wasTruncated = true;
            return false;
        }

        builder.Append("- [").Append(status).Append("] ").Append(name).Append(": ");
        AppendSingleLineCapped(builder, rawOutput.AsSpan(), maxChars);
        builder.Append('\n');
        return FinalizeLineBudget(builder, lineStart, maxChars, out wasTruncated);
    }

    private static bool TryAppendLessonLine(
        StringBuilder builder,
        string id,
        string rawContent,
        int maxChars,
        out bool wasTruncated)
    {
        int lineStart = builder.Length;
        int remaining = maxChars - lineStart;
        if (remaining <= 0)
        {
            wasTruncated = true;
            return false;
        }

        builder.Append("- [").Append(id).Append("] ");
        AppendSingleLineCapped(builder, rawContent.AsSpan(), maxChars);
        builder.Append('\n');
        return FinalizeLineBudget(builder, lineStart, maxChars, out wasTruncated);
    }

    private static bool FinalizeLineBudget(
        StringBuilder builder,
        int lineStart,
        int maxChars,
        out bool wasTruncated)
    {
        if (builder.Length <= maxChars)
        {
            wasTruncated = false;
            return true;
        }

        int remaining = maxChars - lineStart;
        if (remaining <= Ellipsis.Length + 8)
        {
            builder.Length = lineStart;
            wasTruncated = true;
            return false;
        }

        builder.Length = maxChars - Ellipsis.Length - 1;
        builder.Append(Ellipsis);
        builder.Append('\n');
        wasTruncated = true;
        return true;
    }

    private static void AppendSingleLineCapped(StringBuilder builder, ReadOnlySpan<char> value, int maxChars)
    {
        ReadOnlySpan<char> trimmed = value.Trim();
        if (trimmed.IsEmpty)
        {
            return;
        }

        // Allow 1 extra char past maxChars so FinalizeLineBudget can distinguish exact fit from overflow.
        int hardStop = maxChars + 1;
        if (!trimmed.ContainsAny('\r', '\n'))
        {
            int copy = Math.Min(trimmed.Length, Math.Max(0, hardStop - builder.Length));
            if (copy > 0)
            {
                builder.Append(trimmed[..copy]);
            }

            return;
        }

        for (int i = 0; i < trimmed.Length && builder.Length < hardStop; i++)
        {
            char c = trimmed[i];
            if (c == '\r')
            {
                if (i + 1 < trimmed.Length && trimmed[i + 1] == '\n')
                {
                    i++;
                }

                builder.Append(' ');
            }
            else if (c == '\n')
            {
                builder.Append(' ');
            }
            else
            {
                builder.Append(c);
            }
        }
    }

    /// <summary>
    /// Trigger-matched lesson snippet eligible for tail-only turn injection.
    /// </summary>
    /// <param name="Id">Stable unique lesson identifier.</param>
    /// <param name="Content">Concise lesson guidance text.</param>
    /// <param name="Triggers">Case-insensitive substring triggers matching the current turn prompt.</param>
    public sealed record LessonSnippet(
        string Id,
        string Content,
        IReadOnlyList<string> Triggers);

    /// <summary>
    /// Cache-safe result pairing an unmodified system prompt snapshot with the budgeted turn tail.
    /// </summary>
    /// <param name="SystemPromptSnapshot">Byte-identical frozen system prompt snapshot.</param>
    /// <param name="AppendedTurnTail">Dynamic tail context block bounded to the configured token budget.</param>
    /// <param name="EstimatedTokens">Estimated token count of <see cref="AppendedTurnTail"/>.</param>
    /// <param name="WasTruncated">Whether any probe output or lesson snippet was truncated or omitted.</param>
    /// <param name="IncludedLessonIds">Lesson IDs emitted in <see cref="AppendedTurnTail"/>.</param>
    /// <param name="IncludedProbeNames">Probe names emitted in <see cref="AppendedTurnTail"/>.</param>
    public sealed record TailContextResult(
        string SystemPromptSnapshot,
        string AppendedTurnTail,
        int EstimatedTokens,
        bool WasTruncated,
        IReadOnlyList<string> IncludedLessonIds,
        IReadOnlyList<string> IncludedProbeNames);
}

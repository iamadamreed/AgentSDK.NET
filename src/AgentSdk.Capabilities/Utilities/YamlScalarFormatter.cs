using System.Buffers;

namespace AgentSdk.Capabilities.Utilities;

internal static class YamlScalarFormatter
{
    private static readonly SearchValues<char> SpecialChars = SearchValues.Create(['\r', '\n', '\\', '"']);

    public static string Format(string value)
    {
        ReadOnlySpan<char> trimmed = value.AsSpan().Trim();
        if (trimmed.IsEmpty)
        {
            return "\"\"";
        }

        int startOffset = value.Length - value.AsSpan().TrimStart().Length;
        if (!trimmed.ContainsAny(SpecialChars))
        {
            return string.Create(trimmed.Length + 2, (value, startOffset, trimmed.Length), static (dest, state) =>
            {
                dest[0] = '"';
                state.value.AsSpan(state.startOffset, state.Length).CopyTo(dest[1..]);
                dest[^1] = '"';
            });
        }

        return FormatEscaped(value, startOffset, trimmed);
    }

    private static string FormatEscaped(string value, int startOffset, ReadOnlySpan<char> trimmed)
    {
        int outputLength = 2;
        for (int i = 0; i < trimmed.Length; i++)
        {
            char c = trimmed[i];
            if (c == '\r' && i + 1 < trimmed.Length && trimmed[i + 1] == '\n')
            {
                i++;
            }

            outputLength += c is '\\' or '"' ? 2 : 1;
        }

        return string.Create(outputLength, (value, startOffset, trimmed.Length), static (dest, state) =>
        {
            ReadOnlySpan<char> src = state.value.AsSpan(state.startOffset, state.Length);
            WriteEscaped(src, dest);
        });
    }

    private static void WriteEscaped(ReadOnlySpan<char> src, Span<char> dest)
    {
        int pos = 0;
        dest[pos++] = '"';
        for (int i = 0; i < src.Length; i++)
        {
            char c = src[i];
            if (c == '\r')
            {
                if (i + 1 < src.Length && src[i + 1] == '\n')
                {
                    i++;
                }

                dest[pos++] = ' ';
            }
            else if (c == '\n')
            {
                dest[pos++] = ' ';
            }
            else if (c is '\\' or '"')
            {
                dest[pos++] = '\\';
                dest[pos++] = c;
            }
            else
            {
                dest[pos++] = c;
            }
        }

        dest[pos] = '"';
    }
}

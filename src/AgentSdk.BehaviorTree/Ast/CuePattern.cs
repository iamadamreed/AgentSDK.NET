#if !NETSTANDARD2_0
using System.Text.Json.Serialization;
#endif

namespace AgentSdk.BehaviorTree;

/// <summary>
/// Value-union representing one cue or an ordered list of alternative cues matched by a <see cref="RuleNode"/>.
/// Stores a single cue string directly without allocating a backing array.
/// </summary>
#if !NETSTANDARD2_0
[JsonConverter(typeof(CuePatternJsonConverter))]
#endif
public readonly record struct CuePattern
{
    private readonly object? _storage;

    private CuePattern(object? storage, bool _)
    {
        _storage = storage;
    }

    /// <summary>Creates a cue pattern from an ordered list of cue names.</summary>
    /// <param name="cues">Ordered cue names.</param>
    public CuePattern(IReadOnlyList<string> cues)
    {
        if (cues is null || cues.Count == 0)
        {
            _storage = null;
        }
        else if (cues.Count == 1)
        {
            _storage = cues[0];
        }
        else if (cues is string[] arr)
        {
            _storage = arr;
        }
        else
        {
            string[] copy = new string[cues.Count];
            for (int i = 0; i < copy.Length; i++)
            {
                copy[i] = cues[i];
            }

            _storage = copy;
        }
    }

    /// <summary>Gets the ordered cue names.</summary>
    public IReadOnlyList<string> Cues => Values;

    /// <summary>Gets the number of cues in this pattern without allocating.</summary>
    internal int Count => _storage switch
    {
        string => 1,
        string[] arr => arr.Length,
        _ => 0,
    };

    /// <summary>Gets the cue at the specified zero-based index without allocating.</summary>
    internal string GetAt(int index) => _storage switch
    {
        string s when index == 0 => s,
        string[] arr => arr[index],
        _ => throw new ArgumentOutOfRangeException(nameof(index)),
    };

    /// <summary>Returns true when this pattern matches <paramref name="cue"/> without allocating.</summary>
    internal bool Matches(string cue)
    {
        if (_storage is string single)
        {
            return string.Equals(single, cue, StringComparison.Ordinal);
        }

        if (_storage is string[] arr)
        {
            for (int i = 0; i < arr.Length; i++)
            {
                if (string.Equals(arr[i], cue, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Creates a single-cue pattern without allocating a backing array.</summary>
    public static CuePattern FromCue(string cue) => new(cue, true);

    /// <summary>Creates a multi-cue pattern.</summary>
    public static CuePattern AnyOf(params string[] cues) =>
        cues is null || cues.Length == 0
            ? default
            : cues.Length == 1
                ? new(cues[0], true)
                : new(cues, true);

    /// <summary>Gets the non-null list of cue names.</summary>
    public IReadOnlyList<string> Values => _storage switch
    {
        string s => [s],
        string[] arr => arr,
        _ => [],
    };

    /// <summary>Deconstructs this pattern into its ordered cue list.</summary>
    public void Deconstruct(out IReadOnlyList<string> Cues) => Cues = Values;

    /// <summary>Implicitly wraps a single cue string without allocating a backing array.</summary>
    public static implicit operator CuePattern(string cue) => new(cue, true);

    /// <inheritdoc />
    public bool Equals(CuePattern other)
    {
        int count = Count;
        if (count != other.Count)
        {
            return false;
        }

        for (int i = 0; i < count; i++)
        {
            if (!string.Equals(GetAt(i), other.GetAt(i), StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        int hash = 17;
        int count = Count;
        for (int i = 0; i < count; i++)
        {
            string cue = GetAt(i);
            hash = unchecked((hash * 31) + (cue is null ? 0 : StringComparer.Ordinal.GetHashCode(cue)));
        }

        return hash;
    }
}

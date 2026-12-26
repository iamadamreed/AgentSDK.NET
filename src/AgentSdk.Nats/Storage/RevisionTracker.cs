using System.Collections.Concurrent;

namespace AgentSdk.Nats.Storage;

/// <summary>
/// Lock-free monotonic per-key revision tracker used to suppress duplicate or stale KV watch events.
/// </summary>
internal sealed class RevisionTracker
{
    private readonly ConcurrentDictionary<string, ulong> _revisions = new(StringComparer.Ordinal);

    /// <summary>
    /// Advances the tracked revision for <paramref name="key"/> if <paramref name="revision"/> is strictly greater
    /// than any previously observed revision.
    /// </summary>
    internal bool TryAdvance(string key, ulong revision)
    {
        if (revision == 0)
        {
            return false;
        }

        while (true)
        {
            if (_revisions.TryGetValue(key, out ulong existing))
            {
                if (revision <= existing)
                {
                    return false;
                }

                if (_revisions.TryUpdate(key, revision, existing))
                {
                    return true;
                }
            }
            else if (_revisions.TryAdd(key, revision))
            {
                return true;
            }
        }
    }
}

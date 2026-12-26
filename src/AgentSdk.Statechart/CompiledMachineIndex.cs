using System.Runtime.CompilerServices;

namespace AgentSdk.Statechart;

/// <summary>
/// Per-<see cref="MachineDefinition"/> immutable lookup index cached via
/// <see cref="ConditionalWeakTable{TKey, TValue}"/> to avoid repeated linear scans
/// and hash recomputation on hot transition and verification paths.
/// </summary>
internal sealed class CompiledMachineIndex
{
    private static readonly ConditionalWeakTable<MachineDefinition, CompiledMachineIndex> Cache = new();

    private readonly Dictionary<string, Dictionary<string, TransitionDefinition[]>> _transitionsBySourceAndEvent;
    private readonly Dictionary<string, string[]> _outgoingEventsBySource;
    private readonly Dictionary<string, string[]> _ancestorsByState;

    private CompiledMachineIndex(MachineDefinition definition)
    {
        DefinitionHash = MachineDefinitionHasher.ComputeHash(definition);
        _ancestorsByState = BuildAncestorsByState(definition);
        (_transitionsBySourceAndEvent, _outgoingEventsBySource) = BuildTransitionIndexes(definition);
        ParallelNodes = BuildSortedParallelNodes(definition);
    }

    public string DefinitionHash { get; }

    public StateNode[] ParallelNodes { get; }

    public static CompiledMachineIndex Get(MachineDefinition definition) =>
        Cache.GetValue(definition, static def => new CompiledMachineIndex(def));

    public string[] GetAncestorChain(string stateId) =>
        _ancestorsByState.TryGetValue(stateId, out string[]? chain) ? chain : [stateId];

    public TransitionDefinition[] GetTransitions(string sourceStateId, string eventName) =>
        _transitionsBySourceAndEvent.TryGetValue(sourceStateId, out Dictionary<string, TransitionDefinition[]>? byEvent)
        && byEvent.TryGetValue(eventName, out TransitionDefinition[]? transitions)
            ? transitions
            : [];

    public string[] GetOutgoingEventsForState(string sourceStateId) =>
        _outgoingEventsBySource.TryGetValue(sourceStateId, out string[]? events) ? events : [];

    public SortedSet<string> GetOutgoingEvents(
        IReadOnlySet<string> activeLeafIds,
        string? globalParkEvent = null)
    {
        var events = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string leafId in activeLeafIds)
        {
            string[] chain = GetAncestorChain(leafId);
            for (int i = 0; i < chain.Length; i++)
            {
                string[] stateEvents = GetOutgoingEventsForState(chain[i]);
                for (int j = 0; j < stateEvents.Length; j++)
                {
                    events.Add(stateEvents[j]);
                }
            }
        }

        if (!string.IsNullOrEmpty(globalParkEvent))
        {
            events.Add(globalParkEvent);
        }

        return events;
    }

    public static bool IsInternalDoneEvent(string eventName) =>
        eventName.StartsWith("@done.", StringComparison.Ordinal);

    private static Dictionary<string, string[]> BuildAncestorsByState(MachineDefinition definition)
    {
        var map = new Dictionary<string, string[]>(definition.States.Count, StringComparer.Ordinal);
        var chain = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (string stateId in definition.States.Keys)
        {
            chain.Clear();
            seen.Clear();
            string? current = stateId;
            while (current is not null && seen.Add(current))
            {
                chain.Add(current);
                if (!definition.States.TryGetValue(current, out StateNode? node))
                {
                    break;
                }

                current = node.ParentId;
            }

            map[stateId] = [.. chain];
        }

        return map;
    }

    private static (
        Dictionary<string, Dictionary<string, TransitionDefinition[]>> Transitions,
        Dictionary<string, string[]> OutgoingEvents) BuildTransitionIndexes(MachineDefinition definition)
    {
        var temp = new Dictionary<string, Dictionary<string, List<TransitionDefinition>>>(StringComparer.Ordinal);
        var outgoingTemp = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        for (int i = 0; i < definition.Transitions.Count; i++)
        {
            TransitionDefinition t = definition.Transitions[i];
            if (!temp.TryGetValue(t.SourceStateId, out Dictionary<string, List<TransitionDefinition>>? byEvent))
            {
                byEvent = new Dictionary<string, List<TransitionDefinition>>(StringComparer.Ordinal);
                temp[t.SourceStateId] = byEvent;
            }

            if (!byEvent.TryGetValue(t.EventName, out List<TransitionDefinition>? list))
            {
                list = [];
                byEvent[t.EventName] = list;
            }

            list.Add(t);

            if (!IsInternalDoneEvent(t.EventName))
            {
                if (!outgoingTemp.TryGetValue(t.SourceStateId, out HashSet<string>? eventSet))
                {
                    eventSet = new HashSet<string>(StringComparer.Ordinal);
                    outgoingTemp[t.SourceStateId] = eventSet;
                }

                eventSet.Add(t.EventName);
            }
        }

        var transitions = new Dictionary<string, Dictionary<string, TransitionDefinition[]>>(temp.Count, StringComparer.Ordinal);
        foreach ((string sourceId, Dictionary<string, List<TransitionDefinition>> byEvent) in temp)
        {
            var frozenByEvent = new Dictionary<string, TransitionDefinition[]>(byEvent.Count, StringComparer.Ordinal);
            foreach ((string eventName, List<TransitionDefinition> list) in byEvent)
            {
                frozenByEvent[eventName] = [.. list];
            }

            transitions[sourceId] = frozenByEvent;
        }

        var outgoing = new Dictionary<string, string[]>(outgoingTemp.Count, StringComparer.Ordinal);
        foreach ((string sourceId, HashSet<string> eventSet) in outgoingTemp)
        {
            outgoing[sourceId] = [.. eventSet];
        }

        return (transitions, outgoing);
    }

    private static StateNode[] BuildSortedParallelNodes(MachineDefinition definition)
    {
        List<StateNode>? parallel = null;
        foreach (StateNode node in definition.States.Values)
        {
            if (node.Kind == StateNodeKind.Parallel && node.ChildIds.Count > 0)
            {
                parallel ??= [];
                parallel.Add(node);
            }
        }

        if (parallel is null)
        {
            return [];
        }

        parallel.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Id, b.Id));
        return [.. parallel];
    }
}

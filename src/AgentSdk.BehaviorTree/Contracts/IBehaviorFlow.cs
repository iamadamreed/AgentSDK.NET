namespace AgentSdk.BehaviorTree;

/// <summary>
/// Compiled Behavior Tree flow supporting introspection and human blueprint rendering.
/// </summary>
public interface IBehaviorFlow : IRunReducer<BehaviorState, BehaviorInput>
{
    /// <summary>Gets the sorted list of cues currently enabled from <paramref name="currentState"/>.</summary>
    IReadOnlyList<string> GetLegalCues(BehaviorState currentState);

    /// <summary>Evaluates a candidate cue choice synchronously and returns legal cues.</summary>
    ChoiceEvaluationResult EvaluateChoice(BehaviorState currentState, BehaviorInput input);

    /// <summary>Renders the one-way top-to-bottom Unicode human review blueprint.</summary>
    string RenderBlueprint(Func<string, string?>? annotateAddress = null);
}

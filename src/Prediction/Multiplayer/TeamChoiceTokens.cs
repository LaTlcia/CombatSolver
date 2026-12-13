namespace CombatSolver;

// Only local directed replay can produce a binding. Never deserialize choice plans from a peer.
// A collective End binds to the first actor, with its tokens carried by the final actor.
internal sealed class TeamChoiceTokens(string fingerprint)
{
    internal string? SettledPrompt { get; private set; }
    internal void RecordPrompt(TeamNativePotionBranch branch)
    {
        Record(0, branch, end: false);
        SettledPrompt = branch.PlayDigest();
    }

    private Dictionary<int, PlanCardChoice[]>? _plans;
    private IReadOnlyList<TeamAction>? _actions;

    internal void Record(int index, TeamNativePotionBranch child, bool end)
    {
        var action = child.LastPotionChoices;
        var round = child.LastRoundChoices;
        if (round.Count == 0 && (end || action.Count == 0)) return;
        (_plans ??= []).Add(index, end ? [.. round] : [.. action, .. round]);
    }

    internal TeamChoiceTokens Bind(IReadOnlyList<TeamAction> actions)
    {
        _actions = actions;
        return this;
    }

    internal IReadOnlyList<PlanCardChoice>? Read(TeamDecisionRoot root, TeamAction[] actions, int index)
    {
        if (root.Fingerprint != fingerprint || !ReferenceEquals(actions, _actions)) return null;
        return _plans?.GetValueOrDefault(index) ?? [];
    }

    internal static IReadOnlyList<PlanCardChoice>? Head(TeamDecisionRoot root, TeamSearchResult route)
    {
        var actions = route.Actions;
        if (actions.Length == 0) return null;
        int last = 0;
        if (actions[0].Kind == "End")
        {
            int count = 0;
            foreach (var seat in root.Seats)
            {
                if (seat.Ready) continue;
                if (count >= actions.Length || actions[count].Kind != "End" || actions[count].ActorId != seat.Id)
                    return null;
                ++count;
            }
            if (count == 0) return null;
            last = count - 1;
        }
        if (actions[last].Choices is not { Length: > 0 }) return [];
        return route.PreparedChoices?.Read(root, actions, 0) is { Count: > 0 } plans ? plans : null;
    }
}

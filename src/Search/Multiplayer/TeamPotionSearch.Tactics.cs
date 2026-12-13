namespace CombatSolver;

internal static partial class TeamPotionSearch
{
    // Re-open the most costly *following* phase, never a pending response
    // or a terminal state. Prefix actions remain attached for full-root replay.
    private static List<Step>? RestartBoundary(List<Step>? source, TeamSearchOptions options,
        TeamActionCache cache, int trial)
    {
        if (source == null) return null;
        int anchor = -1, best = -1;
        for (int i = 1; i + 1 < source.Count; i++)
        {
            var step = source[i];
            if (step.Phase <= source[i - 1].Phase || step.Deaths != 0 || step.Terminal
                || step.Phase >= options.MaxPhases) continue;
            if (trial != 0) { anchor = i; break; }
            int j = i + 1;
            while (j + 1 < source.Count && source[j].Phase == step.Phase) j++;
            int harm = source[j].Deaths * 1000 + source[j].Loss - step.Loss;
            if (harm > best) (anchor, best) = (i, harm);
        }
        if (anchor < 0) return null;
        var prior = source[anchor];
        var detached = prior.State.ForSearch(options, cache);
        var prefix = source.GetRange(0, anchor);
        prefix.Add(new(detached, prior.Actions, prior.Phase, prior.Members));
        return prefix;
    }

    // Keep the mutation together until its same-phase continuation is
    // settled. A self setup can be followed by the same actor, a gift by
    // its recipient, and debuff setups by a different seat attacking it.
    private static double? JointMutation(Step parent, Step child, int joint, TeamAction[]? displaced,
        double utility, Random random)
    {
        if (displaced != null && !SameSequence(displaced, child.Actions))
            return utility + SearchNoise(random, 7);
        if (joint == 0 || displaced != null || child.IsEnd || child.Terminal) return null;
        var prior = parent.Actions[0];
        var next = child.Actions[0];
        bool linked = next.ActorId == prior.ActorId || prior.TargetId is { } target &&
            (next.TargetId == target || parent.State.Simulator.State.Players.Any(
                p => p.NetId == next.ActorId && p.Creature.CombatId == target));
        return utility + (linked ? 3 : 0) + SearchNoise(random, 4);
    }
}

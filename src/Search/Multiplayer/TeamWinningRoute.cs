namespace CombatSolver;

internal static partial class TeamPotionSearch
{
    private static List<Step>? RestoreWinningRoute(TeamDecisionRoot root, Step first, TeamAction[] actions,
        CancellationToken cancellation)
    {
        var path = new List<Step> { first };
        if (!Replay(root, actions, false, out var members, out bool won, out _, out _, cancellation, path)
            || !won || members.Any(member => member.HpAfter <= 0))
            return null;
        // Exact replay checks one edge per parent. A repair may probe for alternatives.
        for (int i = 0; i < path.Count - 1; i++) path[i].Alternatives = true;
        return path;
    }

    private static List<Step>? TryConserveTeamPotion(TeamDecisionRoot root, List<Step> route,
        TeamSearchOptions policy, int budget, ref int transitions, ref int trials, CancellationToken token)
    {
        var original = route[^1];
        for (int i = route.Count - 1; i > 0 && trials > 0; i--)
        {
            if (route[i].Actions is not [{ Kind: "Potion", Slot: int slot } drink] ||
                policy.PotionDirectives.Any(d => d.Matches(drink.ActorId, slot, drink.ItemId) &&
                    d.Directive != SolverPotionDirective.Smart)) continue;
            token.ThrowIfCancellationRequested();
            var suffix = route.Skip(i + 1).SelectMany(s => s.Actions).ToArray();
            if (suffix.Length == 0 || suffix.Length > budget - transitions) continue;
            trials--;
            // Exact matching probes at most one edge for each step. Reserve its work before replay.
            transitions += suffix.Length;
            List<Step> alternate = [route[i - 1]];
            if (!Replay(root, suffix, false, out _, out bool won, out bool terminal, out int consumed, token, alternate) ||
                !won || !terminal || consumed != suffix.Length) continue;
            var kept = alternate[^1];
            if (kept.Loss > original.Loss || kept.Potions != original.Potions - 1 || kept.Phase != original.Phase ||
                kept.Members.Zip(original.Members).Any(pair => pair.First.PlayerId != pair.Second.PlayerId ||
                    pair.First.HpLost > pair.Second.HpLost) ||
                !PotionConservation.EquivalentExceptBottle(original.State.Simulator, kept.State.Simulator,
                    drink.ActorId, slot, route[i - 1].State.BottleAt(drink.ActorId, slot))) continue;
            token.ThrowIfCancellationRequested();
            var candidate = route.Take(i - 1).Concat(alternate).ToList();
            if (TeamPotionPolicy.AllowsResult(policy.PotionDirectives, candidate.SelectMany(s => s.Actions).ToArray(), true))
                return candidate;
        }
        return null;
    }

    // Choose a damage event proportional to damage, then change an action in its
    // preparation window. A prior phase can matter even when ending it cost no HP.
    private static int ChooseRepairCut(List<Step> route, Random random, int maxPhases, int maxSteps)
    {
        int lastParent = Math.Min(maxSteps - 1, route.Count - 2);
        while (lastParent >= 0 && route[lastParent].Phase >= maxPhases) lastParent--;
        if (lastParent < 0) return -1;
        int injury = -1;
        long damage = 0;
        for (int i = 1; i < route.Count; i++)
        {
            int increment = route[i].Loss - route[i - 1].Loss;
            if (increment <= 0) continue;
            damage += increment;
            if (random.NextInt64(damage) < increment) injury = i - 1;
        }
        if (injury < 0) injury = lastParent;
        injury = Math.Min(injury, lastParent);
        int firstPhase = Math.Max(0, route[injury].Phase - random.Next(2));
        int cut = -1, candidates = 0;
        for (int i = injury; i >= 0 && route[i].Phase >= firstPhase; i--)
            if (route[i].Alternatives && random.Next(++candidates) == 0)
                cut = i;
        return cut;
    }
}

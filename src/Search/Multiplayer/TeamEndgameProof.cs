using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver;

internal static class TeamEndgameProof
{
    // No visited-state key: every legal action prefix retains its own piles, RNG and pending effects.
    // In this audited subset, a partial ready/undo only changes which seats can issue further actions.
    // Postponing these markers until all other cards have been played realizes the identical transition.
    internal static (bool Complete, TeamAction[]? Route, int Nodes) Explore(TeamNativePotionBranch root, int limit,
        CancellationToken token, Func<bool> stop)
    {
        int nodes = 0;
        List<TeamAction> prefix = [];
        TeamAction[]? victory = null;
        bool complete = Visit(root.ForkForProof(), 0);
        return (complete, victory, nodes);

        bool Visit(TeamNativePotionBranch state, int depth)
        {
            if (stop() || token.IsCancellationRequested || state.Simulator.HasRisk) return false;
            if (state.TerminalOutcome is { } outcome)
            {
                if (outcome == CombatTerminalOutcome.Victory) victory = prefix.ToArray();
                return true;
            }
            if (depth >= 16 || !state.CanExhaust || ++nodes > limit) return false;
            foreach (var (action, child) in state.Successors(token))
            {
                prefix.Add(action);
                bool resolved = Visit(child, depth + 1);
                prefix.RemoveAt(prefix.Count - 1);
                if (victory != null || !resolved) return victory != null;
            }
            if (state.HasUnresolvedSuccessors || state.RoundBoundaryReason != null) return false;
            var actors = state.EndingPlayers();
            if (actors.Length == 0) return false;
            bool ended = false;
            foreach (var (choices, next) in state.EndRoundSuccessors(token))
            {
                // The reviewed cards have no selections at phase boundaries.
                if (choices is { Length: > 0 }) return false;
                int length = prefix.Count;
                prefix.AddRange(actors.Select(id => new TeamAction(id, "End", "", null)));
                ended = true;
                bool resolved = Visit(next, depth + 1);
                prefix.RemoveRange(length, prefix.Count - length);
                if (victory != null || !resolved) return victory != null;
            }
            return ended && !state.HasUnresolvedSuccessors && state.RoundBoundaryReason == null;
        }
    }

    // With independent strikes the only influence of an earlier target on the next action is its remaining HP.
    internal static (bool Complete, TeamAction[]? Route, int Nodes) Solve(TeamFixedEndgame model, int budget,
        Func<bool> shouldStop)
    {
        if (budget < 1 || shouldStop()) return default;
        var hps = (int[])model.Hp.Clone();
        var targets = new int[model.Attacks.Length];
        int nodes = 0;
        bool stopped = false;
        if (hps.Length == 2)
        {
            // FixedDamageAllocation records predecessors and accounts for overkill.
            if (!FixedDamageAllocation.TrySolve(model.Attacks.Select(s => s.Damage).ToArray(), hps[0], hps[1],
                    () => shouldStop(), out var result)) return default;
            if (result == null) return (true, null, 1);
            targets = result;
            nodes++;
        }
        else if (!Visit(0)) return (!stopped, null, nodes);
        var played = new List<TeamFixedAttack>();
        var actions = new List<TeamAction>();
        hps = (int[])model.Hp.Clone();
        for (int i = 0; i < targets.Length && hps.Any(h => h > 0); i++)
        {
            var card = model.Attacks[i];
            int slot = card.Slot - played.Count(c => c.Actor == card.Actor && c.Slot < card.Slot);
            int target = targets[i];
            actions.Add(new(card.Actor, "Card", card.Id, model.Targets[target], slot));
            played.Add(card);
            hps[target] = Math.Max(0, hps[target] - card.Damage);
        }
        return (true, actions.ToArray(), nodes);

        bool Visit(int i)
        {
            if (hps.All(h => h == 0)) return true;
            if (i == targets.Length) return false;
            for (int j = 0; j < hps.Length; j++)
            {
                int old = hps[j];
                if (old == 0) continue;
                if (nodes >= budget || shouldStop()) { stopped = true; return false; }
                nodes++;
                hps[j] = Math.Max(0, old - model.Attacks[i].Damage);
                targets[i] = j;
                bool found = Visit(i + 1);
                hps[j] = old;
                if (found || stopped) return found;
            }
            return false;
        }
    }
}

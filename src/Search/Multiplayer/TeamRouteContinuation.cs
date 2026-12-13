using System.Runtime.CompilerServices;
using CombatSolver.Engine.Common;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

// A trace labels an old action with the card that occupied its slot before that action.
// References here are identity handles only. All game state reads use a frozen simulator.
internal static class TeamRouteContinuation
{
    private sealed record Binding(uint? NetworkId, CardModel Original, string StateKey, bool UniqueName, bool WasInRoot);
    private sealed record Item(TeamAction Action, int Phase, int Round, bool Advances, Binding? Card,
        string[]? EndChoices);

    // A verified suffix may be advanced again before its predecessor's background work unwinds.
    // Cache only immutable action bindings, scoped to the exact array and capture that produced them.
    private sealed record Traced(TeamDecisionRoot Root, List<Item> Items);
    private static readonly ConditionalWeakTable<TeamAction[], Traced> Traces = new();

    internal static TeamSearchResult? TryResume(TeamDecisionRoot oldRoot, TeamDecisionRoot current,
        TeamSearchResult previous, TeamObservedAction[] observed, TeamSearchOptions options,
        CancellationToken token, out string mode, out int attempts, int workLimit = int.MaxValue)
    {
        mode = "unsupported";
        attempts = 0;
        token.ThrowIfCancellationRequested();
        if (oldRoot.BattleId != current.BattleId || oldRoot.NativeRoot == null || current.NativeRoot == null ||
            oldRoot.Boundary != null || current.Boundary != null || previous.Actions.Length == 0)
            return null;
        using var isolation = SimulationNotificationIsolation.Enter();
        if (current.Pending != null) return null;
        if (oldRoot.Pending is { } prompt)
        {
            // A real receipt only proves that the prompt finished. Compare the
            // settled simulation for every seat, then replay the suffix afresh.
            if (previous.Actions is not [{ Kind: "Choice" } choice, _, ..] || previous.Actions.Length > workLimit ||
                previous.PreparedChoices?.SettledPrompt is not { } expected || current.NativeRoot.PlayDigest() != expected ||
                observed.Length == 0 || observed[0].Action.Kind != "Choice" || observed[0].Action.ActorId != prompt.Actor ||
                observed[0].Action.ItemId != prompt.Prompt || choice.ItemId != prompt.Prompt ||
                observed.Length > 1 && (observed.Length != 2 || prompt.Trigger is not { } input ||
                    observed[1].Action != input)) return null;
            var tail = previous.Actions[1..];
            var plans = new TeamChoiceTokens(current.Fingerprint);
            attempts = 1;
            int hp = 0, effective = 0, phases = 0;
            HopperTheftForecast? forecast = null;
            if (!TeamPotionSearch.TryReplayDetailed(current, tail, out var members, out bool won,
                    out bool terminal, token, f => forecast = f, plans,
                    (a, b, c) => (hp, effective, phases) = (a, b, c)) || previous.Won != won ||
                previous.Terminal != terminal || !TeamPotionPolicy.AllowsResult(options.PotionDirectives, tail, terminal))
                return null;
            mode = "settled_choice";
            var allowance = forecast == null ? null : options.HopperRecoveryHpAllowance;
            return new TeamSearchResult(tail, members, null, false, won, tail.Length)
            {
                Terminal = terminal, PreparedChoices = plans, RemainingEnemyHp = hp, EffectiveEnemyHp = effective,
                TurnsAdvanced = phases, HopperForecast = forecast, HopperAllowance = allowance,
                HopperRoot = allowance.HasValue ? current.Fingerprint : null,
                HopperRoutes = TeamHopperRoutes.FromRoute(members, forecast, allowance, tail, won)
            };
        }
        var released = observed.Where(e => e.Action.Kind == "UndoEnd").ToArray();
        var readyAgain = released.Select(e => e.Action.ActorId).ToHashSet();
        if (released.Length > 0 || observed.Length == 0)
        {
            if (!oldRoot.NativeRoot.SamePlayerPhase(current.NativeRoot)) return null;
            var canAct = current.NativeRoot.EndingPlayers().ToHashSet();
            if (released.Any(e => e.Round != oldRoot.NativeRoot.RoundNumber ||
                !oldRoot.NativeRoot.WasReady(e.Action.ActorId) || !canAct.Contains(e.Action.ActorId))) return null;
        }
        // Counting one allowance per old action is conservative for grouped End operations.
        bool cached = Traces.TryGetValue(previous.Actions, out var oldTrace) && ReferenceEquals(oldTrace.Root, oldRoot);
        int work = cached ? 0 : previous.Actions.Length;
        if (work > workLimit) { mode = "budget"; return null; }
        var plan = cached ? oldTrace!.Items : Trace(oldRoot, previous.Actions, token);
        if (plan == null) { mode = "old-replay"; return null; }
        if (!Align(plan, current.NativeRoot, observed.Where(e => e.Action.Kind != "UndoEnd"), out var remaining, out bool reordered))
        { mode = "mismatch"; return null; }
        reordered |= readyAgain.Count != 0;
        if (remaining.Length == 0) { mode = previous.Terminal || previous.Won ? "mismatch" : "consumed"; return null; }
        int width = Math.Clamp(options.ChoiceWidth, 1, TeamSearchOptions.ChoiceWidthLimit);
        int maxAttempts = 1 + Math.Min(width * 4, 32);
        int maxWork = (int)Math.Min(workLimit, (long)work + Math.Max(remaining.Length + 1, Math.Min(8192, remaining.Length * 4 + width * 16)));
        var frozen = current.NativeRoot.ForSearch(options, null);
        TeamSearchResult? fallback = null;
        foreach (var (path, name) in Candidates(remaining, reordered, width))
        {
            token.ThrowIfCancellationRequested();
            if (attempts >= maxAttempts || work >= maxWork) break;
            attempts++;
            var replay = Follow(current, frozen, path, options, readyAgain, name == "exact" ? oldRoot : null,
                token, ref work, maxWork);
            if (replay == null || previous.Terminal && !replay.Terminal) continue;
            if (!previous.Won || replay.Won)
            { mode = name; return replay with { Transitions = work }; }
            if (fallback == null || TeamAdviceSearch.Compare(replay, fallback) < 0)
            { fallback = replay; mode = name; }
        }
        if (fallback != null) return fallback with { Transitions = work };
        mode = attempts >= maxAttempts || work >= maxWork ? "budget" : "mismatch";
        return null;
    }

    private static List<Item>? Trace(TeamDecisionRoot root, TeamAction[] actions, CancellationToken token)
    {
        var result = new List<Item>(actions.Length);
        int phase = 0;
        bool valid = TeamPotionSearch.VisitRoute(root, actions, token, (parent, edge, advance) =>
        {
            string[]? endChoices = edge[0].Kind == "End" ? edge[^1].Choices : null;
            foreach (var action in edge)
                result.Add(Describe(root, parent, action, phase, advance, endChoices));
            if (advance) phase++;
        });
        if (!valid) return null;
        Traces.GetValue(actions, _ => new(root, result));
        return result;
    }

    private static Item Describe(TeamDecisionRoot root, TeamNativePotionBranch parent, TeamAction action,
        int phase, bool advance, string[]? endChoices = null)
    {
        Binding? binding = null;
        if (action.Kind == "Card" && action.Slot is int slot)
        {
            var hand = parent.Hand(action.ActorId);
            var card = hand[slot];
            binding = new(root.PhysicalId(card.Original), card.Original, CardChoiceSupport.ChoiceCardKey(card),
                hand.Count(c => c.Preview.Id == card.Preview.Id) == 1, root.IncludesCard(card.Original));
        }
        return new(action, phase, parent.RoundNumber, advance, binding, endChoices);
    }

    private static bool Align(List<Item> plan, TeamNativePotionBranch current, IEnumerable<TeamObservedAction> observed,
        out Item[] remaining, out bool reordered)
    {
        remaining = [];
        reordered = false;
        int phase = 0;
        var used = new bool[plan.Count];
        foreach (var actual in observed)
        {
            int first = plan.FindIndex(i => i.Phase == phase);
            while (first >= 0 && actual.Round > plan[first].Round)
            {
                // An off-plan automatic end can cross the boundary without a matching planned End.
                phase++;
                reordered = true;
                first = plan.FindIndex(i => i.Phase == phase);
            }
            if (first < 0) break; // A received phase-only route can finish before this journal batch.
            if (actual.Round != plan[first].Round) return false;
            int last = plan.FindLastIndex(i => i.Phase == phase);
            int next = first;
            while (next <= last && used[next]) next++;
            int index = -1;
            for (int i = next; i <= last; i++)
            {
                if (used[i] || !Matches(plan[i], actual, !reordered && i == next)) continue;
                index = i;
                break;
            }
            if (index < 0)
            {
                // An extra ordinary play can still leave the old actions executable.
                if (actual.Action.Kind == "End")
                {
                    for (int i = next; i <= last; i++)
                        if (plan[i].Action.ActorId == actual.Action.ActorId) used[i] = true;
                    reordered = true;
                    continue;
                }
                if (actual.Action.Kind is not ("Card" or "Potion")) return false;
                // The receipt cannot distinguish same-name copies without a physical id.
                if (actual.Action.Kind == "Card" && actual.PhysicalCardId == null &&
                    plan.Skip(next).Take(last - next + 1).Any(i => i.Card is { UniqueName: false } &&
                    i.Action.ActorId == actual.Action.ActorId && i.Action.ItemId == actual.Action.ItemId)) return false;
                reordered = true;
                continue;
            }
            used[index] = true;
            reordered |= index != next;
            if (actual.Action.Kind == "End")
                for (int i = first; i < index; i++)
                    if (!used[i] && plan[i].Action.ActorId == actual.Action.ActorId)
                    { used[i] = true; reordered = true; }
            if (plan[index].Advances && (plan[index].Action.Kind != "End" ||
                Enumerable.Range(first, last - first + 1).Where(i => plan[i].Action.Kind == "End").All(i => used[i])))
            {
                // The phase has ended. Unplayed choices from that phase cannot carry into the next.
                if (Enumerable.Range(first, last - first + 1).Any(i => !used[i])) reordered = true;
                phase++;
            }
        }
        int activePhase = phase;
        reordered |= plan.Where((s, i) => !used[i] && s.Phase >= activePhase).Any(s => s.Round < current.RoundNumber);
        remaining = plan.Where((s, i) => !used[i] && s.Phase >= activePhase && s.Round >= current.RoundNumber).ToArray();
        return remaining.Length == 0 || current.RoundNumber == remaining[0].Round;
    }

    private static bool Matches(Item planned, TeamObservedAction actual, bool ordered)
    {
        var a = actual.Action;
        var p = planned.Action;
        if (a.Kind != p.Kind || a.ActorId != p.ActorId || a.ItemId != p.ItemId || a.TargetId != p.TargetId)
            return false;
        if (a.Kind == "End") return true; // Group choices settle when the last ready player ends.
        if (a.Choices != null && !(p.Choices ?? []).SequenceEqual(a.Choices)) return false;
        if (planned.Card == null) return a.Slot == p.Slot;
        if (planned.Card.NetworkId is uint id && actual.PhysicalCardId is uint observedId) return id == observedId;
        if (ordered && !planned.Card.WasInRoot && actual.GeneratedCardKey == planned.Card.StateKey)
            return a.Slot == p.Slot;
        return planned.Card.UniqueName && a.Slot == p.Slot;
    }

    private static IEnumerable<(Item[] Path, string Mode)> Candidates(Item[] path, bool reordered, int width)
    {
        yield return (path, reordered ? "reordered" : "exact");
        int n = Math.Min(Math.Clamp(width + 1, 2, 8), path.TakeWhile(a =>
            a.Phase == path[0].Phase && a.Action.Kind != "End" && !a.Advances).Count());
        // A bounded bridge moves one of the next planned physical actions earlier;
        // any remaining actions and every later phase retain their original relative order.
        for (int gap = 1; gap < n; gap++)
            for (int start = 0; start + gap < n; start++)
            {
                var candidate = (Item[])path.Clone();
                Array.Copy(path, start, candidate, start + 1, gap);
                candidate[start] = path[start + gap];
                yield return (candidate, "bridge");
            }
        if (!reordered) yield break;
        // Off-plan actions can replace part of the planned opening. A later anchor is
        // only a proposal; replay every retained action from the actual new root.
        int ordinary = path.TakeWhile(a => a.Phase == path[0].Phase && a.Action.Kind != "End" && !a.Advances).Count();
        for (int skip = 1; skip <= Math.Min(width, ordinary) && skip < path.Length; skip++)
            yield return (path[skip..], "bridge");
        if (ordinary > width && ordinary < path.Length) yield return (path[ordinary..], "bridge");
    }

    private static TeamSearchResult? Follow(TeamDecisionRoot current, TeamNativePotionBranch state,
        Item[] path, TeamSearchOptions options, HashSet<ulong> readyAgain, TeamDecisionRoot? orderedOrigin,
        CancellationToken token, ref int work, int limit)
    {
        var verified = new List<Item>(path.Length);
        var plans = new TeamChoiceTokens(current.Fingerprint);
        int phases = 0;
        bool endedPhase = false;
        foreach (var group in path.GroupBy(i => i.Phase))
        {
            var ends = new List<Item>();
            foreach (var item in group)
            {
                token.ThrowIfCancellationRequested();
                if (item.Action.Kind == "End") { ends.Add(item); continue; }
                if (work >= limit) return null;
                work++;
                TeamAction? action = Bind(current, state, item, orderedOrigin);
                if (action == null) return null;
                var next = state.Successors(token, action).FirstOrDefault().Branch;
                if (next == null) return null;
                plans.Record(verified.Count, next, end: false);
                verified.Add(Describe(current, state, action, phases, next.LastActionAdvancedPhase));
                state = next;
                endedPhase = state.LastActionAdvancedPhase;
                if (endedPhase) phases++;
                if (state.TerminalOutcome != null) return Finish();
                if (endedPhase != item.Advances) return null;
            }
            if (ends.Count == 0) continue;
            var actors = state.EndingPlayers();
            var expected = ends.Select(i => i.Action.ActorId).ToHashSet();
            if (group.Key == path[0].Phase) expected.UnionWith(readyAgain);
            if (actors.Length == 0 || !actors.ToHashSet().SetEquals(expected)) return null;
            if (work >= limit) return null;
            work++;
            var choices = ends[0].EndChoices;
            var nextPhase = state.EndRoundSuccessors(token, choices ?? []).FirstOrDefault().Branch;
            if (nextPhase == null) return null;
            plans.Record(verified.Count, nextPhase, end: true);
            foreach (ulong actor in actors)
            {
                var end = new TeamAction(actor, "End", "", null, Choices: actor == actors[^1] ? choices : null);
                verified.Add(Describe(current, state, end, phases, true, choices));
            }
            state = nextPhase;
            endedPhase = true;
            phases++;
            if (state.TerminalOutcome != null) return Finish();
        }
        return endedPhase ? Finish() : null;

        TeamSearchResult? Finish()
        {
            bool terminal = state.TerminalOutcome.HasValue;
            var moves = verified.Select(item => item.Action).ToArray();
            if (!TeamPotionPolicy.AllowsResult(options.PotionDirectives, moves, terminal)) return null;
            Traces.Add(moves, new(current, verified));
            var members = state.Members();
            return new(moves, members, null,
                false, state.Won, moves.Length)
            { PreparedChoices = plans.Bind(moves), HopperRoot = state.HopperAllowance.HasValue ? current.Fingerprint : null,
                HopperAllowance = state.HopperAllowance, HopperRoutes = TeamHopperRoutes.FromRoute(members, state.HopperForecast, state.HopperAllowance, moves, state.Won),
                HopperForecast = HopperTheftForecast.FromBranch(state.Simulator), RemainingEnemyHp = state.EnemyHp, EffectiveEnemyHp = state.EffectiveEnemyHp,
                Terminal = terminal, TurnsAdvanced = phases };
        }
    }

    private static TeamAction? Bind(TeamDecisionRoot root, TeamNativePotionBranch state, Item item, TeamDecisionRoot? orderedOrigin)
    {
        var binding = item.Card;
        if (binding == null) return item.Action;
        var hand = state.Hand(item.Action.ActorId);
        var fallback = -1;
        int? orderedSlot = null;
        int names = 0;
        for (int i = 0; i < hand.Count; i++)
        {
            var card = hand[i];
            if (card.Preview.Id.Entry != item.Action.ItemId) continue;
            names++;
            if (ReferenceEquals(card.Original, binding.Original) ||
                binding.NetworkId is uint id && root.PhysicalId(card.Original) == id)
                return item.Action with { Slot = i };
            if (CardChoiceSupport.ChoiceCardKey(card) != binding.StateKey) continue;
            // A generated combat-only copy has different object identities in two simulations.
            // Bind at the expected slot when this replay created the card, or when the observed
            // prefix generated it in the same order. Registered originals always require identity.
            if (!binding.WasInRoot && i == item.Action.Slot && binding.Original.DeckVersion == null &&
                card.Original.DeckVersion == null && (!root.IncludesCard(card.Original) ||
                    orderedOrigin != null && !orderedOrigin.IncludesCard(card.Original)))
                orderedSlot = i;
            fallback = i;
        }
        // Generated during prediction and absent from the old physical-card registry.
        // Never replace a registered card with a different same-name card.
        if (orderedSlot.HasValue) return item.Action;
        return !binding.WasInRoot && binding.UniqueName && names == 1 && fallback >= 0
            ? item.Action with { Slot = fallback } : null;
    }
}

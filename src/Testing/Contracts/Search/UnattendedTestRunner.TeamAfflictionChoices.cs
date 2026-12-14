using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Afflictions;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertTeamAfflictionChoicesAsync(CombatState state)
    {
        var first = state.Players[0];
        var second = state.Players[1];
        var enemy = state.Enemies.Single();
        foreach (var p in state.Players) await ClearPlayerPilesAsync(p);
        await InjectPowerAsync(state, first, new() { Target = "Player", Amount = 3,
            PowerId = ModelDb.Power<ChainsOfBindingPower>().Id.Entry });
        await InjectPowerAsync(state, second, new() { Target = "Player", Amount = 1,
            PowerId = ModelDb.Power<ForegoneConclusionPower>().Id.Entry });
        await InjectCardAsync(state, first, new() { CardId = "STRIKE_IRONCLAD", Pile = "Draw", Count = 8 });
        foreach (string id in new[] { "STRIKE_IRONCLAD", "DEFEND_IRONCLAD", "BASH" })
            await InjectCardAsync(state, second, new() { CardId = id, Pile = "Draw", Count = 3 });

        var stamp = ContinuationStamp.CaptureLive(state);
        var root = TeamDecisionRoot.Capture(state);
        var stats = new TeamActionCache(0) { PauseLog = [] };
        var parent = root.NativeRoot?.ForSearch(new(), stats) ?? throw new InvalidOperationException(root.Boundary);
        MoveStateSnapshot[] Snapshots(TeamNativePotionBranch branch) => state.Players.Select(p =>
            CaptureSimulated(branch.Simulator, (SimulatedCombatState)branch.Simulator.State.CombatState, p, enemy, false)).ToArray();
        var initial = Snapshots(parent);
        var originalRng = parent.RngPosition();
        using var alternatives = parent.EndRoundSuccessors(default).GetEnumerator();
        if (!alternatives.MoveNext())
            throw new InvalidOperationException($"Bound blocked the teammate's opening: {parent.RoundBoundaryReason}");
        var chosen = alternatives.Current;
        var expected = Snapshots(chosen.Branch);
        var expectedRng = chosen.Branch.RngPosition();
        if (!alternatives.MoveNext() || stats.Resumes < 2 || stats.PauseLog is not [{ Point: TeamResumePoint.BeforeHand } pause]
            || pause.Chooser != second.NetId || pause.Source != "FOREGONE_CONCLUSION_POWER")
            throw new InvalidOperationException("Expected two answers to one frozen Foregone Conclusion prompt.");
        var sibling = alternatives.Current.Branch;
        var entries = CheckAttachments(chosen.Branch);
        var other = CheckAttachments(sibling);
        for (int i = 0; i < entries.Length; i++)
        {
            if (ReferenceEquals(entries[i], other[i]) || ReferenceEquals(entries[i].Affliction, other[i].Affliction)
                || ReferenceEquals(entries[i].Affliction.Card, other[i].Affliction.Card))
                throw new InvalidOperationException("Two answers shared a mutable Bound attachment.");
        }
        var shadow = (ICombatPredictionExecutionContinuationState)sibling.Simulator.State.CombatState;
        var card = shadow.FindExecutionCard(other[0].Card.Original)!;
        var isolated = new CombatPredictionHistory(new PredictionTrace());
        isolated.CardAfflicted(card, other[0].Affliction);
        if (!isolated.SupportsExecutionContinuation(0, shadow, [], []))
            throw new InvalidOperationException("A materialized Bound was rejected.");
        using (var unmapped = new PredictionForkContext())
        {
            try
            {
                CombatPredictionHistory.PrepareExecutionBound(other[0], shadow, unmapped);
                throw new InvalidOperationException("A missing branch-card mapping was accepted.");
            }
            catch (InvalidOperationException error) when (error.Message.Contains("has no fork mapping", StringComparison.Ordinal)) { }
        }
        card.ClearAffliction();
        if (isolated.SupportsExecutionContinuation(0, shadow, [], []))
            throw new InvalidOperationException("A detached Bound was accepted.");
        CheckAttachments(chosen.Branch);
        if (ContinuationStamp.CaptureLive(state) != stamp || !originalRng.SequenceEqual(parent.RngPosition())
            || !expectedRng.SequenceEqual(chosen.Branch.RngPosition()))
            throw new InvalidOperationException("Choosing a sibling changed the original root or RNG.");
        var after = Snapshots(parent);
        var retained = Snapshots(chosen.Branch);
        for (int i = 0; i < state.Players.Count; i++)
        {
            AssertSnapshotEqual(initial[i], after[i], "TeamBoundParent", $"P{i+1}");
            AssertSnapshotEqual(expected[i], retained[i], "TeamBoundSibling", $"P{i+1}");
        }
        var actions = parent.EndingPlayers().Select(id => new TeamAction(id, "End", "", null)).ToArray();
        actions[^1] = actions[^1] with { Choices = chosen.Choices };
        if (!TeamPotionSearch.TryReplay(root, actions, out _))
            throw new InvalidOperationException("Team Bound choice did not replay.");
        var selectors = state.Players.Select(p => new PlannedCardSelector(
            chosen.Branch.LastRoundChoices.Where(c => c.Chooser == p.NetId).ToArray())).ToArray();
        var manager = RunManager.Instance;
        using var scopes = new NativeTeamChoiceScope(state.Players.Select((p,i) =>
            manager.CardSelectorStack.PushSelector(p, selectors[i])).ToArray());
        int turn = first.PlayerCombatState!.TurnNumber;
        foreach (var p in state.Players) manager.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(p, turn));
        while (state.Players.Any(p => p.PlayerCombatState!.TurnNumber <= turn || p.PlayerCombatState.Phase != PlayerTurnPhase.Play))
        { EnsureWithinDeadline(); await NextFrameAsync(); }
        for (int i = 0; i < state.Players.Count; i++)
        {
            selectors[i].AssertConsumed();
            AssertSnapshotEqual(expected[i], CaptureActual(state, state.Players[i], enemy, false), "TeamBoundNative", $"P{i+1}");
        }
        if (first.PlayerCombatState.Hand.Cards.Count(c => c.Affliction is Bound) != entries.Length)
            throw new InvalidOperationException("Native Bound count differed from the simulated draw.");
        _completedChecks.Add($"TeamBound:entries={entries.Length}:parentSiblingIsolated:missingAndDetachedRejected:replay:twoNativeSeats");

        CombatPredictionCardAfflictedEntry[] CheckAttachments(TeamNativePotionBranch branch)
        {
            var applied = branch.Simulator.History.Entries.OfType<CombatPredictionCardAfflictedEntry>().ToArray();
            if (applied.Length != 3) throw new InvalidOperationException($"Expected three Bound entries, got {applied.Length}.");
            foreach (var e in applied)
            {
                var hand = branch.Simulator.State.GetPlayerCombatState(first).Hand.Cards;
                var held = hand.Single(c => ReferenceEquals(c.Original, e.Card.Original));
                if (e.Affliction is not Bound { HasCard: true } || !ReferenceEquals(e.Card.Owner, first)
                    || !ReferenceEquals(held.Preview.Affliction, e.Affliction)
                    || !ReferenceEquals(e.Affliction.Card, held.Preview) || ReferenceEquals(held.Preview, held.Original))
                    throw new InvalidOperationException("Bound history no longer references the selected branch's card.");
            }
            return applied;
        }
    }
}

using CombatSolver.Engine.Common;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertStratagemDrawBoundaryAsync(CombatState state, string mode)
    {
        var p2 = state.Players[1];
        var p3 = state.Players[2];
        bool chain = mode.EndsWith("CHAIN",StringComparison.Ordinal);
        bool implicitPair = mode.EndsWith("IMPLICIT",StringComparison.Ordinal);
        bool pair = implicitPair || chain || mode.Contains("PAIR",StringComparison.Ordinal);
        bool cap = mode.EndsWith("CAP",StringComparison.Ordinal);
        Player[] owners = pair ? [p2,p3] : [p2];
        Player[] order = chain ? [p2,p3,p2] : mode.EndsWith("BACK",StringComparison.Ordinal) ? [p3,p2] : owners;
        var saves = MegaCrit.Sts2.Core.Saves.SaveManager.Instance;
        if (!saves.SeenFtue("shuffle_ftue")) saves.MarkFtueAsComplete("shuffle_ftue");
        foreach (var player in state.Players)
        {
            await ClearPlayerPilesAsync(player);
            foreach (var id in new[] { "STRIKE_IRONCLAD", "DEFEND_IRONCLAD", "BASH", "POMMEL_STRIKE", "HEADBUTT", "SHRUG_IT_OFF", "STRIKE_SILENT" })
                await InjectCardAsync(state, player, new() { CardId=id, Pile="Discard" });
            if (!owners.Contains(player)) continue;
            await InjectPowerAsync(state, player, new() { Target="Player", PowerId="STRATAGEM_POWER", Amount=cap ? 8 : implicitPair ? 7 : 1 });
            await InjectCardAsync(state, player, new() { CardId="DEFEND_SILENT", Count=2, Pile="Draw" });
            if (cap)
                foreach (var id in new[] { "ANGER","BLOOD_WALL" }) await InjectCardAsync(state, player, new() { CardId=id, Pile="Discard" });
        }
        if (chain) await InjectPowerAsync(state, p2, new() { Target="Player", PowerId="TYRANNY_POWER" });
        await InjectRelicAsync(p2, new() { RelicId="THE_ABACUS" });
        var root = TeamDecisionRoot.Capture(state);
        var branch = root.NativeRoot!;
        MoveStateSnapshot[] Snapshot(TeamNativePotionBranch node) => state.Players.Select(p =>
            CaptureSimulated(node.Simulator,(SimulatedCombatState)node.Simulator.State.CombatState,p,state.Enemies.Single(),false)).ToArray();
        PredictionRngState[] SimulatedRng(CombatSolver.Engine.InCombat.Simulation.CombatPredictionRngSet r)
            => [r.ShuffleState,r.CombatCardGenerationState,r.CombatPotionGenerationState,r.CombatCardSelectionState,
                    r.CombatEnergyCostsState,r.CombatTargetsState,r.CombatOrbGenerationState,r.MonsterAiState,r.NicheState,
                    ..state.Players.Select(r.NonCombatGenerationState)];
        PredictionRngState[] Rng(TeamNativePotionBranch? node)
        {
            if (node != null) return SimulatedRng(node.Simulator.Rng);
            var live = state.RunState.Rng;
            return [live.Shuffle.CaptureState(),live.CombatCardGeneration.CaptureState(),live.CombatPotionGeneration.CaptureState(),
                live.CombatCardSelection.CaptureState(),live.CombatEnergyCosts.CaptureState(),live.CombatTargets.CaptureState(),
                live.CombatOrbGeneration.CaptureState(),live.MonsterAi.CaptureState(),live.Niche.CaptureState(),
                ..state.Players.Select(p=>p.PlayerRng.NonCombatGeneration.CaptureState())];
        }
        if (implicitPair)
        {
            if (branch.EndRoundSuccessors(default).Any() || branch.RoundBoundaryReason?.Contains("并发隐式选牌",StringComparison.Ordinal) != true)
                throw new InvalidOperationException($"Missing explicit boundary for concurrent forced pile choices: {branch.RoundBoundaryReason}");
            _completedChecks.Add("Stratagem:simultaneousImplicitPileChoices:explicitBoundary");
            return;
        }
        var parent = Snapshot(branch);
        var parentRng = Rng(branch);
        using var successors = branch.EndRoundSuccessors(default).GetEnumerator();
        if (!successors.MoveNext()) throw new InvalidOperationException($"Mid-draw Stratagem did not resume: {branch.RoundBoundaryReason}");
        var initialTokens = successors.Current.Choices ?? [];
        var sibling = successors.Current.Branch;
        var siblingBefore = Snapshot(sibling);
        var siblingRng = Rng(sibling);
        bool found = false;
        while (successors.MoveNext())
            if (successors.Current.Branch.LastRoundChoices.Select(c => c.Chooser).SequenceEqual(order.Select(p=>(ulong?)p.NetId)))
            { found=true; break; }
        if (!found) throw new InvalidOperationException($"Missing observed choice order {mode}: {branch.RoundBoundaryReason}");
        var candidate = successors.Current;
        var predicted = Snapshot(candidate.Branch);
        var parentAfter = Snapshot(branch);
        var siblingAfter = Snapshot(sibling);
        for (int i=0;i<parent.Length;i++)
        {
            AssertSnapshotEqual(parent[i],parentAfter[i],mode,$"parent P{i+1}");
            AssertSnapshotEqual(siblingBefore[i],siblingAfter[i],mode,$"sibling P{i+1}");
        }
        if (!Rng(branch).SequenceEqual(parentRng) || !Rng(sibling).SequenceEqual(siblingRng))
            throw new InvalidOperationException("A sibling mutated another branch's RNG state.");
        if (!pair && Serialize(predicted[1]) == Serialize(siblingBefore[1]))
            throw new InvalidOperationException("Different pile selections produced indistinguishable P2 states.");
        if ((candidate.Choices??[]).SequenceEqual(initialTokens))
            throw new InvalidOperationException("The second branch repeated the first selection.");
        var ends=branch.EndingPlayers().Select(id=>new TeamAction(id,"End","",null)).ToArray();
        ends[^1]=ends[^1] with { Choices=candidate.Choices };
        if (!TeamPotionSearch.TryReplay(root,ends,out _)) throw new InvalidOperationException("Stratagem replay failed.");
        PredictionRngState[] rngAtPause;
        int predictedAtPause;
        int[] handsAtPause;
        using (SimulationNotificationIsolation.Enter())
        {
            var sim=branch.Simulator.Fork();
            var shadow=(SimulatedCombatState)sim.State.CombatState;
            TeamRoundTransition.Advance(sim,shadow,new HashSet<uint>(),[],[],out _);
            if (shadow.PendingTurnStartChoice is not { SourceId:"STRATAGEM_POWER",Effect:PlanChoiceEffect.MoveToHand })
                throw new InvalidOperationException("The staged simulation lost the pending after-shuffle request.");
            predictedAtPause=sim.Rng.Shuffle.Counter();
            rngAtPause=SimulatedRng(sim.Rng);
            handsAtPause=state.Players.Select(p=>sim.State.GetPlayerCombatState(p).Hand.Cards.Count).ToArray();
        }
        var plans=candidate.Branch.LastRoundChoices;
        var selector=new PlannedCardSelector(plans);
        int index=0, turn=p2.PlayerCombatState!.TurnNumber;
        async Task<IReadOnlyList<CardModel>> Answer(Player player)
        {
            var settled=state.Players.Where(p=>!owners.Contains(p)).ToArray();
            while (settled.Any(p=>p.PlayerCombatState!.TurnNumber==turn || p.PlayerCombatState!.Phase!=PlayerTurnPhase.Play))
            { EnsureWithinDeadline(); await NextFrameAsync(); }
            if (index==0)
            {
                var hands=state.Players.Select(p=>p.PlayerCombatState!.Hand.Cards.Count).ToArray();
                if (!hands.SequenceEqual(handsAtPause) || !Rng(null).SequenceEqual(rngAtPause) || hands[1]!=2)
                    throw new InvalidOperationException("Native draw and shared Shuffle were not at the predicted suspension.");
                _completedChecks.Add($"AtReply:shuffle={predictedAtPause}:hands={string.Join("/",hands)}");
            }
            var choice=plans[index++];
            var cards=choice.SourcePile.GetPile(player).Cards;
            return (await selector.GetSelectedCards(cards,choice.Cards.Count,choice.Cards.Count)).ToArray();
        }
        await FinishWithRemoteTeamChoicesAsync(state,order,null,Answer);
        selector.AssertConsumed();
        for (int i=0;i<predicted.Length;i++)
            AssertSnapshotEqual(predicted[i],CaptureActual(state,state.Players[i],state.Enemies.Single(),false),mode,$"native P{i+1}");
        // Tyranny adds one to the opening draw, then exhausts one card.
        if (!Rng(null).SequenceEqual(Rng(candidate.Branch))) throw new InvalidOperationException("Native final RNG state differs.");
        int expectedHand=cap ? 10 : 6;
        if (p2.PlayerCombatState.Hand.Cards.Count!=expectedHand) throw new InvalidOperationException("Wrong number of post-choice draws.");
        _completedChecks.Add($"Stratagem:owners={string.Join("/",order.Select(p=>p.NetId))}:finalHands=" +
            string.Join("/",state.Players.Select(p=>p.PlayerCombatState!.Hand.Cards.Count))+
            $":P2block={p2.Creature.Block}:fullRngStreams={rngAtPause.Length}:parentSiblingReplayNative");
    }
}

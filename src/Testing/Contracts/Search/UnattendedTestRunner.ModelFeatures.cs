using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertModelFeaturesAsync(CombatState state)
    {
        var owner = state.Players[0];
        await ClearPlayerPilesAsync(owner);
        await InjectCardAsync(state, owner, new() { CardId = "STRIKE_IRONCLAD" });
        await InjectCardAsync(state, owner, new() { CardId = "DEADLY_POISON" });
        await InjectCardAsync(state, owner, new() { CardId = "SHIV" });
        await InjectCardAsync(state, owner, new() { CardId = "BASH", Pile = "Draw" });
        await InjectCardAsync(state, owner, new() { CardId = "DEADLY_POISON", Pile = "Draw" });
        SetEnergy(owner, 3);
        InjectPotionForTest(state.Players[1], "BLOCK_POTION");
        var names = SolverDisplayNames.Capture(state);
        var root = TeamDecisionRoot.Capture(state);
        using (SimulationNotificationIsolation.Enter())
            _completedChecks.Add(VerifyModelFeatures(root.NativeRoot!, names));
        if (TeamDecisionRoot.Capture(state).Fingerprint != root.Fingerprint)
            throw new InvalidOperationException("Feature projection changed the original team.");
        await AssertFirstDrawOrderAsync(state);
    }

    private static string VerifyModelFeatures(TeamNativePotionBranch branch, SolverDisplayNames names)
    {
        var sim = branch.Simulator;
        var owner = sim.State.Players[0];
        var ally = sim.State.Players[1];
        Span<float> original = stackalloc float[96];
        Span<float> value = stackalloc float[96];
        Span<float> parent = stackalloc float[64];
        Span<float> refreshed = stackalloc float[64];
        Span<float> action = stackalloc float[32];
        CombatValueFeatures.Write(sim, original);
        CombatPolicyFeatures.WriteState(sim, owner, parent);
        CombatPolicyFeatures.WriteState(sim, ally, refreshed);
        CombatPolicyFeatures.WriteSeat(sim, ally, parent);
        if (!parent.SequenceEqual(refreshed) || original[68] <= 0 || original[73] <= 0 || original[87] <= 0)
            throw new InvalidOperationException("Missing seat refresh or known next-hand features.");
        CombatPolicyFeatures.WriteAction(sim, owner, null, null, null, 0, 0, null, action);
        if (action[25] >= 0 || action[31] >= 0)
            throw new InvalidOperationException("Early pass lost its unspent energy or hand cost.");
        var fork = sim.Fork();
        var player = fork.State.GetPlayerCombatState(owner);
        var shadow = (SimulatedCombatState)fork.State.CombatState;
        var enemy = shadow.Enemies.Single();
        var shiv = player.Hand.Cards.Single(card => card.Preview is Shiv);
        CombatPolicyFeatures.WriteAction(fork, owner, shiv.Preview, null, null, 0, 0, null, action);
        if (action[24] != 0) throw new InvalidOperationException("Unspecified single target earned area coverage.");
        shadow.SetAmount<FanOfKnivesPower>(owner.Creature, 1);
        CombatPolicyFeatures.WriteAction(fork, owner, shiv.Preview, null, null, 0, 0, null, action);
        if (action[24] <= 0 || fork.GetTargetType(shiv) != TargetType.AllEnemies)
            throw new InvalidOperationException("Area coverage ignored the fork's target type.");
        var strike = player.Hand.Cards.Single(card => card.Preview is StrikeIronclad);
        CombatPolicyFeatures.WriteAction(fork, owner, strike.Preview, null, enemy, 1, 0, null, action);
        float before = action[24];
        shadow.SetAmount<PlowPower>(enemy, fork.State.GetCreature(enemy).CurrentHp - 1);
        CombatPolicyFeatures.WriteAction(fork, owner, strike.Preview, null, enemy, 1, 0, null, action);
        if (action[24] <= before || action[25] != -.25f)
            throw new InvalidOperationException("Break coverage or energy payment was lost.");
        shadow.SetAmount<FlexPotionPower>(owner.Creature, 5);
        shadow.SetAmount<SpeedPotionPower>(owner.Creature, 5);
        fork.State.GetCreature(owner.Creature).CurrentHp = 1;
        var potion = Enumerable.Range(0, shadow.PotionSlotCount(ally)).Select(i => shadow.GetPotionAtSlot(ally, i))
            .OfType<BlockPotion>().Single();
        CombatPolicyFeatures.WriteAction(fork, ally, null, potion, owner.Creature, 0, 0, null, action);
        CombatValueFeatures.Write(fork, value);
        if (value[83] <= 0 || value[84] <= 0 || value[92] <= 0 || value[94] <= 0 ||
            value[89] > 0 && (value[93] <= 0 || action[28] <= 0 || action[28] != action[27]))
            throw new InvalidOperationException("Temporary stats or aid to the exposed teammate was lost.");
        var top = player.DrawPile.TopCard!;
        player.DrawPile.Remove(top);
        player.DrawPile.Add(top);
        CombatValueFeatures.Write(fork, value);
        if (value[81] == original[81]) throw new InvalidOperationException("Known draw order was lost.");
        strike.MutablePreview.AddKeyword(CardKeyword.Retain);
        player.Phase = PlayerTurnPhase.Start;
        CombatValueFeatures.Write(fork, value);
        if (value[70] <= original[70] || value[65] <= original[65])
            throw new InvalidOperationException("Opening phase or retained slot is missing.");
        VerifyPromptFeatures(fork, names);
        CombatValueFeatures.Write(sim, value);
        if (!value.SequenceEqual(original)) throw new InvalidOperationException("Feature fork contaminated its parent.");
        return "ModelFeatures:96:64+32:48:seatRefresh:nextHand:pass:fork:dynamicTarget:break:rescue:promptBatch";
    }

    private static void VerifyPromptFeatures(CombatPredictionSimulator sim, SolverDisplayNames names)
    {
        var owner = sim.State.Players[0];
        var shadow = (SimulatedCombatState)sim.State.CombatState;
        var hand = sim.State.GetPlayerCombatState(owner).Hand.Cards;
        var options = hand.Select(card => card.CreateClone()).ToArray();
        var spec = new CardChoiceSpec(PlanChoiceEffect.GenerateToHand, PileType.None, 1, 1, options, options, 0);
        var pending = new TurnStartChoiceRequest("TOOLBOX", spec.Effect, spec.SourcePile, 1, spec,
            "BEFORE_HAND_DRAW", PlanChoiceTiming.PlayerTurnStart) { Chooser = owner.NetId };
        shadow.SetPendingTurnStartChoice(pending);
        Span<float> parent = stackalloc float[64];
        CombatPolicyFeatures.WriteState(sim, owner, parent);
        if (parent[42] != 1) throw new InvalidOperationException("Policy parent omitted a suspended prompt.");
        var routed = new Dictionary<IReadOnlyList<PlanCardToken>, float>(ReferenceEqualityComparer.Instance);
        var choices = CardChoiceSupport.BuildChoices(spec, names, 8, 8,
            new CardChoiceSupport.ChoiceWindow(sim, owner, 8, CombatChoiceGuidance.Bias, routed), out _);
        Span<float> raw = stackalloc float[choices.Count];
        Span<float> normalized = stackalloc float[choices.Count];
        Span<float> row = stackalloc float[48];
        CombatChoiceGuidance.ScorePrompt(sim, owner, spec, choices, raw, pending, raw: true);
        CombatChoiceGuidance.ScorePrompt(sim, owner, spec, choices, normalized);
        if (choices.Count != options.Length || routed.Count != choices.Count)
            throw new InvalidOperationException("Full prompt lost a physical choice.");
        for (int i = 0; i < choices.Count; i++)
        {
            CombatChoiceFeatures.Write(sim, owner, spec, choices[i], row);
            if (row[32] != 1 || row[33] != 0 || row[34] != 1 || row[37] != 1 ||
                Math.Abs(raw[i] - CombatChoiceNetwork.Score(row)) > .0001f ||
                Math.Abs(normalized[i] - CombatChoiceGuidance.Bias(row)) > .0001f ||
                Math.Abs(routed[choices[i].Cards] - normalized[i]) > .0001f)
                throw new InvalidOperationException("Prompt, token replay and routed batch disagree.");
        }
        shadow.ClearPendingTurnStartChoice();
        CombatChoiceFeatures.Write(sim, owner, spec, choices[0], row,
            pending with { SourceId = "CHOICES_PARADOX", ContextId = "AFTER_PLAYER_TURN_START" });
        if (row[33] != 1 || row[34] != 0) throw new InvalidOperationException("Parked opening source was lost.");
        var attack = hand.Single(card => card.Preview is StrikeIronclad);
        attack.MutablePreview.GiveSingleTurnSly();
        var discard = new CardChoiceSpec(PlanChoiceEffect.DiscardAndDraw, PileType.Hand, 0, 1, hand, hand, 0);
        var selection = CardChoiceSupport.BuildRequestedChoice(discard, [attack.Preview.Id.Entry]);
        CombatChoiceFeatures.Write(sim, owner, discard, selection, row);
        if (row[35] != 1 || row[42] <= 0 || row[33] != 0 || row[34] != 0)
            throw new InvalidOperationException("Discard trigger or prompt isolation failed.");
        var retain = discard with { Effect = PlanChoiceEffect.ApplyRetain };
        var poison = hand.Single(card => card.Preview is DeadlyPoison);
        CombatChoiceFeatures.Write(sim, owner, retain,
            CardChoiceSupport.BuildRequestedChoice(retain, [poison.Preview.Id.Entry]), row);
        if (row[39] != 1 || row[40] <= .2f || row[41] <= 0 || row[42] != 0)
            throw new InvalidOperationException("Retained core was omitted from the next hand.");
    }
}

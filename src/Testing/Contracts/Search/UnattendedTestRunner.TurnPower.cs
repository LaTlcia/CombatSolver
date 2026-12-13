using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;

namespace CombatSolver;

internal sealed partial class UnattendedTestRunner
{
    private async Task AssertTurnPowerContractAsync(CombatState combat)
    {
        var player = combat.Players.Single();
        await ClearOrderedEffectFixtureAsync(combat, player);
        foreach (var item in player.Potions.ToArray()) item.Discard();
        var flex = InjectPotionForTest(player, "FLEX_POTION");
        int amount = flex.DynamicVars.Strength.IntValue;
        InjectPotionForTest(player, "ASHWATER");
        foreach (var id in new[] { "TWIN_STRIKE", "STRIKE_IRONCLAD", "DEFEND_IRONCLAD" })
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Hand" });
        await InjectCardAsync(combat, player, new() { CardId = "ANGER", Pile = "Draw" });
        await PowerCmd.Apply<StrengthPower>(new BlockingPlayerChoiceContext(), player.Creature, 2, player.Creature, null);
        await Check(0, 0, exhaustDraws: 0);
        await PowerCmd.Apply<DarkEmbracePower>(new BlockingPlayerChoiceContext(), player.Creature, 1, player.Creature, null);
        await Check(0, 0, exhaustDraws: 1);
        await PowerCmd.Remove(player.Creature.GetPower<DarkEmbracePower>()!);
        await Check(1, 2 * amount);
        await PowerCmd.Apply<FreeAttackPower>(new BlockingPlayerChoiceContext(), player.Creature, 1, player.Creature, null);
        await Check(0, 2 * amount);
        await PowerCmd.Remove(player.Creature.GetPower<FreeAttackPower>()!);
        await PowerCmd.Apply<VoidFormPower>(new BlockingPlayerChoiceContext(), player.Creature, 1, player.Creature, null);
        var form = player.Creature.GetPower<VoidFormPower>()!;
        // Native application disables the slot until the player's next turn.
        await Check(0, 0);
        await form.BeforeSideTurnStart(new BlockingPlayerChoiceContext(), CombatSide.Player, [player.Creature], combat);
        await Check(0, 2 * amount);
        await PowerCmd.Remove(form);
        await InjectCardAsync(combat, player, new() { CardId = "FLASH_OF_STEEL", Pile = "Hand" });
        await Check(0, amount + amount / 2);
        await PowerCmd.Apply<NoDrawPower>(new BlockingPlayerChoiceContext(), player.Creature, 1, player.Creature, null);
        await Check(0, amount);

        await ClearOrderedEffectFixtureAsync(combat, player);
        foreach (var item in player.Potions.ToArray()) item.Discard();
        var speed = InjectPotionForTest(player, "SPEED_POTION");
        foreach (var id in new[] { "STRIKE_IRONCLAD", "STRIKE_IRONCLAD", "DEFEND_IRONCLAD" })
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Hand" });
        await PowerCmd.Apply<DoubleDamagePower>(new BlockingPlayerChoiceContext(), player.Creature, 1, player.Creature, null);
        await Check(0, 0, speedBonus: 0);
        await Check(1, 6, speedBonus: 0);
        await PowerCmd.Apply<FreeSkillPower>(new BlockingPlayerChoiceContext(), player.Creature, 1, player.Creature, null);
        await Check(0, 0, speedBonus: speed.DynamicVars.Dexterity.IntValue);
        foreach (var item in player.Potions.ToArray()) item.Discard();
        StrategicEffectModel.TurnCard[] drawThenAttack = [new(1, 0, 1, 0, 0), new(1, 1, 0, 10, 0)];
        if (StrategicEffectModel.TurnPayoff(drawThenAttack, 1, 1, 1, 100, 0) != default
            || StrategicEffectModel.TurnPayoff(drawThenAttack, 1, 2, 0, 100, 0) != default
            || StrategicEffectModel.TurnPayoff(drawThenAttack, 1, 2, 1, 100, 0).DamagePotential != 5)
            throw new InvalidOperationException("A projected draw spent the same energy twice or ignored its star cost.");
        _completedChecks.Add("Joint:TurnPower:PermanentPlusTemporary:AffordableHits:LimitedWaivers:FreeDraw:PaidDraw:NoDraw:DoubleDamage:Dexterity:12Repairs:NetExhaust:DrawOnExhaust");
        await AssertTrioFeaturesAsync(combat, player);

        async Task Check(int energy, int expected, int? exhaustDraws = null, int? speedBonus = null)
        {
            SetEnergy(player, energy);
            var root = CombatRootSnapshot.Capture(combat);
            var names = SolverDisplayNames.Capture(combat);
            var damage = BattleDamageTracker.Observe(combat);
            var policy = SolverController.CaptureSearchPolicy(SolverSettings.Capture(), combat, false, null) with
            {
                PotionPolicy = SolverPotionPolicy.Smart,
                PotionStrategy = new(SolverPotionPolicy.Smart, []),
                VerifyIncrementalSearch = true,
            };
            await Task.Run(() => new CombatBeamSolver(root, names, damage, policy)
                .VerifyTurnPowerForTesting(expected, exhaustDraws, speedBonus));
            if (ContinuationStamp.CaptureLive(combat) != root.ContinuationStamp)
                throw new InvalidOperationException("Turn payoff changed the live root.");
        }
    }

    // Exercise the feature producers directly. No network parameters or
    // classification cutoffs are involved in these paired counterfactuals.
    private async Task AssertTrioFeaturesAsync(CombatState combat, Player player)
    {
        await ClearOrderedEffectFixtureAsync(combat, player);
        foreach (var id in new[] { "TWIN_STRIKE", "EVIL_EYE", "INFLAME", "WOUND", "BASH", "DEFY" })
            await InjectCardAsync(combat, player, new() { CardId = id, Pile = "Hand" });
        await InjectCardAsync(combat, player, new() { CardId = "STRIKE_IRONCLAD", Pile = "Draw" });
        await InjectRelicAsync(player, new() { RelicId = "JOSS_PAPER", AddWithoutObtainedEffects = true });
        InjectPotionForTest(player, "FLEX_POTION");
        InjectPotionForTest(player, "ASHWATER");
        SetEnergy(player, 1);
        var root = CombatRootSnapshot.Capture(combat);
        using (SimulationNotificationIsolation.Enter())
            VerifyTrioFeatures(root.ForkSimulator(), player);
        if (ContinuationStamp.CaptureLive(combat) != root.ContinuationStamp)
            throw new InvalidOperationException("Trio feature probes changed the live fixture.");
        _completedChecks.Add("Features:PlowShriek:RemainingHp:PaidHits:NextHand:Lethal:FlexAsh:Counter:NoDraw:Shuffle:ConditionalBlock:KeepCore:Weak:Vulnerable:Growth:Fork");
    }

    private static void VerifyTrioFeatures(CombatPredictionSimulator sim, Player player)
    {
        var c = (SimulatedCombatState)sim.State.CombatState;
        var enemy = c.Enemies.Single();
        var victim = sim.State.GetCreature(enemy);
        var pc = sim.State.GetPlayerCombatState(player);
        var seat = player.Creature;
        sim.State.GetCreature(seat).CurrentHp = 1;
        victim.SetMaxHp(200);
        victim.CurrentHp = 180;
        c.SetAmount<StrengthPower>(seat, 5);
        c.SetAmount<PlowPower>(enemy, 160);
        float[] Value()
        {
            var v = new float[CombatValueFeatures.Width];
            CombatValueFeatures.Write(sim, v);
            var s = new float[CombatPolicyFeatures.StateWidth];
            CombatPolicyFeatures.WriteState(sim, player, s);
            if (s[1] != v[6] || s[11] != v[13] || s[15] != v[38] || s[17] != v[41] ||
                s[18] != v[58] || s[30] != v[60] || v[59] != 0 || v.Any(f => !float.IsFinite(f)))
                throw new InvalidOperationException("Policy parent lost a value feature or charged a speculative potion.");
            return v;
        }

        var easy = Value();
        var guarded = sim.Fork();
        guarded.State.GetCreature(seat).GainBlock(100);
        var safe = new float[CombatValueFeatures.Width];
        CombatValueFeatures.Write(guarded, safe);
        if (safe[13] != 1 || safe[41] != 0)
            throw new InvalidOperationException("A nonlethal attack received a survival bonus.");
        c.SetAmount<PlowPower>(enemy, 100);
        var hard = Value();
        c.SetAmount<PlowPower>(enemy, 0);
        c.SetAmount<ShriekPower>(enemy, 100);
        var other = Value();
        if (easy[6] != .1f || easy[13] != 1 || easy[38] != 1 || easy[41] != 1 ||
            hard[6] != .4f || hard[13] != .25f || hard[38] != 31f / 80 || hard[41] != 0 ||
            !hard.SequenceEqual(other))
            throw new InvalidOperationException($"HP lines, budget or lethal direction drifted: {easy[6]}/{easy[13]}/{easy[41]}, {hard[6]}/{hard[13]}/{hard[38]}.");
        victim.GainBlock(4);
        c.SetAmount<ShriekPower>(enemy, victim.CurrentHp);
        if (Value()[6] != .025f) throw new InvalidOperationException("A blocked hit would trigger a stun.");
        c.SetAmount<ShriekPower>(enemy, 0);
        var gone = Value();
        if (gone[6] != 0 || gone[13] != 0 || gone[38] != 0 || gone[41] != 0)
            throw new InvalidOperationException("A consumed threshold remained active.");

        var paper = c.RelicsOf(player).OfType<JossPaper>().Single();
        int period = paper.DynamicVars[JossPaper._exhaustAmountKey].IntValue;
        RelicPredictionStateSupport.SetJossPaperCardsExhausted(sim, paper, period - 2);
        RelicPredictionStateSupport.SetJossPaperEtherealCount(sim, paper, 1);
        var ash = (Ashwater)c.GetPotionAtSlot(player, 1)!;
        var flex = (FlexPotion)c.GetPotionAtSlot(player, 0)!;
        var spec = PotionChoiceSupport.GetSpec(sim, ash);
        var junk = CardChoiceSupport.BuildRequestedChoice(spec, ["WOUND"]);
        var core = CardChoiceSupport.BuildRequestedChoice(spec, ["INFLAME"]);
        var block = CardChoiceSupport.BuildRequestedChoice(spec, ["EVIL_EYE"]);
        var skip = new PlanCardChoice(PlanChoiceEffect.Exhaust, PileType.Hand, []);

        float[] Choice(PlanCardChoice selection)
        {
            var row = new float[CombatChoiceFeatures.Width];
            float linear = CombatChoiceFeatures.Write(sim, player, spec, selection, row);
            Span<CombatChoiceFeatures.Option> options = stackalloc CombatChoiceFeatures.Option[spec.Options.Count];
            Span<float> online = stackalloc float[CombatChoiceFeatures.Width];
            var prompt = new CombatChoiceFeatures(sim, player, spec, options, online);
            PredictedCard[] cards = selection.Cards.Select(token =>
                spec.Options.Single(o => CardChoiceSupport.MatchesToken(o, token))).ToArray();
            if (linear != row[23] || prompt.Read(cards, out _, out _) != linear || !online.SequenceEqual(row))
                throw new InvalidOperationException("Pre-Fork choice tokens and online options diverged.");
            return row;
        }

        float[] Action(PlanCardChoice? choice = null, bool boost = false, string? id = null)
        {
            var row = new float[CombatPolicyFeatures.ActionWidth];
            var card = id == null ? null : pc.Hand.Cards.Single(o => o.Preview.Id.Entry == id).Preview;
            CombatPolicyFeatures.WriteAction(sim, player, card, card != null ? null : boost ? flex : ash,
                id is "BASH" or "DEFY" or "TWIN_STRIKE" ? enemy : null, card?.EnergyCost.GetWithModifiers(CostModifiers.Local) ?? 0,
                0, choice, row);
            return row;
        }

        if (Value()[58] != .5f || Choice(junk)[13] != 0 || Action(junk)[17] != .5f || Action(junk)[8] != 0)
            throw new InvalidOperationException("A deferred ethereal exhaust advanced an immediate draw.");
        RelicPredictionStateSupport.SetJossPaperCardsExhausted(sim, paper, period - 1);
        var take = Choice(junk);
        var lose = Choice(block);
        var pass = Choice(skip);
        var ashRow = Action(junk);
        var strength = Action(boost: true);
        if (Value()[58] != 1 || Value()[60] != 0 || take[13] != .25f || take[26] != .4f ||
            lose[26] != 0 || pass[26] != 0 || pass[13] != 0 || take[30] <= 0 || Choice(core)[30] >= 0 ||
            !take.AsSpan(0, 12).SequenceEqual(pass.AsSpan(0, 12)) ||
            ashRow[5] != .2f || ashRow[8] != .25f || ashRow[13] != .4f || ashRow[17] != 1 ||
            ashRow[20] != 0 || Action(skip)[5] != 0 || Action(block)[13] != 0 || Action()[5] <= 0 ||
            strength[4] != .5f || strength[5] != 0 || strength[12] != 0 || strength[22] != 1 ||
            Action(id: "INFLAME")[12] != .5f || Action(id: "BASH")[14] != 2f / 3 ||
            Action(id: "EVIL_EYE")[7] != .4f || Action(id: "DEFY")[16] != 1f / 3 ||
            Action(id: "TWIN_STRIKE")[6] != 20f / 30)
            throw new InvalidOperationException($"Exhaust or temporary payoff drift: choice={take[13]}/{take[26]}/{take[30]}, ash={ashRow[5]}/{ashRow[8]}/{ashRow[13]}, flex={strength[4]}.");
        var resolved = sim.Fork();
        var child = resolved.State.GetPlayerCombatState(player);
        resolved.Exhaust(child.Hand.Cards.Single(o => o.Preview.Id.Entry == "WOUND"));
        var activated = new float[CombatValueFeatures.Width];
        CombatValueFeatures.Write(resolved, activated);
        if (!child.DrawPile.IsEmpty || child.Hand.Cards.Count != pc.Hand.Cards.Count ||
            activated[58] != 1f / period || activated[60] != take[26] || Value()[58] != 1 || Value()[60] != 0)
            throw new InvalidOperationException("The simulated exhaust disagrees with the choice projection or changed its parent.");
        var top = pc.DrawPile.TopCard!;
        pc.DrawPile.Remove(top);
        pc.DiscardPile.Add(top);
        if (Action(junk)[20] != 1) throw new InvalidOperationException("Counter draw lost its shuffle.");
        c.SetAmount<NoDrawPower>(seat, 1);
        if (Action(junk)[8] != 0 || Action(junk)[20] != 0 || Choice(junk)[13] != 0)
            throw new InvalidOperationException("An unavailable draw was credited.");
        c.RecordCardExhausted(seat);
        if (Value()[60] != .4f || Action(id: "EVIL_EYE")[7] != .8f || Action(junk)[13] != 0 || Choice(junk)[26] != 0)
            throw new InvalidOperationException("Conditional block failed to activate once.");
        pc.LoseEnergy(1);
        if (Value()[60] != 0 || Action(boost: true)[4] != 0 || Action(boost: true).SequenceEqual(Action()))
            throw new InvalidOperationException("Zero-energy temporary buff or exhausted block received free credit.");
    }
}

internal sealed partial class CombatBeamSolver
{
    internal void VerifyTurnPowerForTesting(int expected, int? exhaustDraws, int? speedBonus)
    {
        var seed = CreateOpeningSearchSeed(Replay([]));
        var children = BuildTrajectoryChildren(seed);
        try
        {
            var before = seed.Snapshot;
            Span<float> action = stackalloc float[CombatPolicyFeatures.ActionWidth];
            var sim = before.Simulator;
            var c = (SimulatedCombatState)sim.State.CombatState;
            CombatPolicyFeatures.WriteAction(sim, _player, null, c.GetPotionAtSlot(_player, 0), null, 0, 0, null, action);
            if (speedBonus is { } bonus)
            {
                var speed = children.Single(c => c.Action?.PotionId == "SPEED_POTION").Snapshot;
                if (action[22] != -1 || action[12] != 0 || before.Energy == 0 &&
                    action[4] != Math.Min(bonus, Math.Max(0, before.PlayerHp - before.ProjectedPlayerHp)) / 20f)
                    throw new InvalidOperationException($"Temporary block policy projection {action[4] * 20}, expected up to {bonus}.");
                if (before.TurnPowerValue != expected || before.StrategicEffects.DamagePotential != expected
                    || before.Energy == 0 && speed.StrategicEffects.PreventionPotential
                        != Math.Min(bonus, Math.Max(0, before.PlayerHp - before.ProjectedPlayerHp)))
                    throw new InvalidOperationException($"Turn multiplier or dexterity escaped its budget: {before.Energy}, {before.TurnPowerValue}, {speed.StrategicEffects}.");
                return;
            }

            var flex = children.Single(c => c.Action?.PotionId == "FLEX_POTION");
            if (action[4] != expected / 20f || action[22] != 1 || action[12] != 0)
                throw new InvalidOperationException($"Temporary policy projection {action[4] * 20}, expected {expected}.");
            int gain = flex.Snapshot.StrategicEffects.DamagePotential - before.StrategicEffects.DamagePotential;
            if (gain != expected || flex.Snapshot.TurnPowerValue != expected || before.StrategicEffects.DamagePotential <= 0)
                throw new InvalidOperationException($"Temporary strength gain {gain}, expected {expected}. Permanent value {before.StrategicEffects.DamagePotential}.");
            if (exhaustDraws is not { } drawn) return;
            var pass = children.Single(c => c.Action?.Kind == PlanActionKind.EndTurn);
            foreach (var role in Enum.GetValues<IlsRole>())
            for (int style = 0; style < 3; style++)
                if (IlsRepairScore(seed, flex, style, true) >= 0
                    || ChooseIlsChild([flex, pass], seed, new Random(7), style, false, null, null, true, role: role) != pass)
                    throw new InvalidOperationException($"Empty potion won {role}/{style}.");

            var exhaust = children.First(c => c.Action?.PotionId == "ASHWATER" && c.Action.Choice?.Cards.Count == 1);
            var empty = children.First(c => c.Action?.PotionId == "ASHWATER" && c.Action.Choice?.Cards.Count == 0);
            ReleaseDroppedSnapshots(children, []);
            before.ReleaseSimulator();
            if (exhaust.Snapshot.HandCount != before.HandCount - 1 + drawn || IlsActionFlow(seed, exhaust) != (drawn, 1)
                || !exhaust.Snapshot.PotionEnablesFollowUp || !IsIlsPotionLink(seed, exhaust) || IsIlsPotionLink(seed, empty))
                throw new InvalidOperationException("A draw or exhaust was missed, or an empty selection was promoted.");
        }
        finally
        {
            ReleaseDroppedSnapshots(children, []);
            seed.Snapshot.ReleaseSimulator();
        }
    }
}

using CombatSolver.Engine.InCombat.Mirrors.Hooks.Damage;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;

namespace CombatSolver;

internal static partial class CardChoiceSupport
{
    internal static bool HasDamageDraw(CombatPredictionSimulator sim, SimulatedCombatState combat, Player player)
    {
        var relics = combat.RelicsOf(player);
        for (int i = 0; i < relics.Count; i++)
            if (relics[i] is CentennialPuzzle { IsMelted: false } item &&
                !sim.StateStore.Peek(item, static relic => new CentennialPuzzlePredictionState(relic)).UsedThisCombat)
                return true;
        return false;
    }

    // Use the already simulated pass sibling to discover restrictions at next turn's
    // hand draw. During the enemy side a damage-triggered draw can precede them.
    // Cache the hint while the simulator is still owned by this expansion.
    internal static void CaptureTacticalPriors(List<SearchNode> children, Player player)
    {
        bool? restricted = null;
        foreach (var child in children)
        {
            if (child.Action is not { } action || child.IsTerminal || child.HasPredictionRisk
                || !IsTopdeck(action) || !child.Snapshot.HasSimulator || child.Turn != action.Turn) continue;
            var simulator = child.Snapshot.Simulator;
            if (simulator.State.GetPlayerCombatState(player).DrawPile.TopCard is not { } top
                || !IsTopdeck(action, top.Preview.Id.Entry)) continue;

            restricted ??= NextDrawRestricted();
            var combat = (SimulatedCombatState)simulator.State.CombatState;
            bool drawBeforeHand = child.Snapshot.ProjectedPlayerHp < child.Snapshot.PlayerHp &&
                child.Snapshot.ProjectedPlayerHp > 0 && combat.GetAmount<NoDrawPower>(player.Creature) <= 0 &&
                HasDamageDraw(simulator, combat, player);

            var card = top.Preview;
            double value = CardValue(card) + (card.Type == CardType.Power ? 7 : 0)
                + 3 * DynamicVarBaseValue(card.DynamicVars, "Cards")
                + 4 * DynamicVarBaseValue(card.DynamicVars, "Energy");
            child.Snapshot.TacticalChoicePrior = TopdeckPrior(value, restricted.Value, drawBeforeHand);
        }

        bool NextDrawRestricted()
        {
            foreach (var next in children)
            {
                if (next.Action is not { Kind: PlanActionKind.EndTurn } pass || next.Turn <= pass.Turn
                    || next.IsTerminal || next.HasPredictionRisk || !next.Snapshot.HasSimulator) continue;
                var combat = (SimulatedCombatState)next.Snapshot.Simulator.State.CombatState;
                if (combat.GetAmount<ChainsOfBindingPower>(player.Creature) > 0
                    || combat.GetAmount<NoDrawPower>(player.Creature) > 0
                    || next.Snapshot.HandCount is > 0 and < 5) return true;
            }
            return false;
        }

        static bool IsTopdeck(PlanAction action, string? id = null)
        {
            if (Matches(action.Choice, id)) return true;
            if (action.NestedChoices != null)
                foreach (var nested in action.NestedChoices)
                    if (Matches(nested, id)) return true;
            return false;

            static bool Matches(PlanCardChoice? choice, string? id)
            {
                if (choice?.Effect != PlanChoiceEffect.MoveToDrawTop) return false;
                foreach (var card in choice.Cards)
                    if (id == null || id == card.CardId) return true;
                return false;
            }
        }
    }

    internal static float TopdeckPrior(double value, bool restricted, bool drawBeforeHand) =>
        (float)(Math.Clamp(value, 0, 20) * (.15 + (restricted ? .3 : 0) + (drawBeforeHand ? .55 : 0)));
}

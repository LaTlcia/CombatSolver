using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Powers;
using CombatSolver.Engine.Common;
using CombatSolver.Engine.Common.Mirrors;
using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver.Engine.InCombat.Mirrors.Hooks.TurnEnd;

using Registry = MethodMirrorRegistry<AbstractModel, AfterAutoPostPlayMirrorContext>;

// Mirrors the prediction-relevant parts of Hook.AfterAutoPostPlayPhaseEntered.
internal static class AfterAutoPostPlayPhaseEnteredMirrors
{
    private static readonly MirrorMethodSpec AfterAutoPostPlayPhaseEntered = MirrorMethodSpec.Hook(
        nameof(AbstractModel.AfterAutoPostPlayPhaseEntered),
        [typeof(PlayerChoiceContext), typeof(Player)]);

    private static readonly Registry Registry = CreateRegistry();

    public static void Invoke(
        AbstractModel listener,
        AfterAutoPostPlayMirrorContext context)
    {
        Registry.Invoke(listener, context);
    }

    private static Registry CreateRegistry()
    {
        var registry = new Registry(AfterAutoPostPlayPhaseEntered);

        registry.Register<HowlFromBeyond>(HandleHowlFromBeyond);
        registry.Register<IAmInvincible>(HandleIAmInvincible);
        registry.Register<StampedePower>(HandleStampedePower);
        registry.Register<SimpletonPower>((power, c) => ContinueAutoPlays(power, c, 0));

        return registry;
    }

    private static void HandleHowlFromBeyond(HowlFromBeyond card, AfterAutoPostPlayMirrorContext context)
    {
        if (context.Player != card.Owner ||
            context.State.GetPlayerCombatState(card.Owner).ExhaustPile.Find(card) is not { } predictedCard)
        {
            return;
        }

        context.Simulator.AcknowledgeExecutionDispatch();
        context.Simulator.AutoPlay(predictedCard, nestedChoiceSourceId: card.Id.Entry);
    }

    private static void HandleIAmInvincible(IAmInvincible card, AfterAutoPostPlayMirrorContext context)
    {
        if (context.Player != card.Owner ||
            context.State.GetPlayerCombatState(card.Owner).DrawPile.TopCard?.References(card) is not true)
        {
            return;
        }

        context.Simulator.AcknowledgeExecutionDispatch();
        context.Simulator.AutoPlayFromDrawPile(card.Owner, 1, CardPilePosition.Top);
    }

    private static void HandleStampedePower(StampedePower power, AfterAutoPostPlayMirrorContext context)
        => ContinueAutoPlays(power, context, 0);

    private static bool ContinueAutoPlays(PowerModel power, AfterAutoPostPlayMirrorContext context, int next)
    {
        if (context.Player.Creature != power.Owner) return true;
        context.Simulator.AcknowledgeExecutionDispatch();
        var state = context.State.GetPlayerCombatState(context.Player);
        for (var i = next; i < power.Amount; i++)
        {
            PredictedCard? card;
            if (power is SimpletonPower)
            {
                var cheapest = state.Hand.Cards.Where(c => !c.HasKeyword(context.State, CardKeyword.Unplayable))
                    .GroupBy(c => c.Preview.EnergyCost.CostsX ? 999999999 : c.GetEnergyCostWithModifiers(context.Simulator, state))
                    .OrderBy(group => group.Key).FirstOrDefault();
                if (cheapest is null) continue;
                card = context.Rng.CombatCardSelection.NextItem(cheapest);
            }
            else if (power is StampedePower)
                card = context.Rng.CombatCardSelection.NextItem(state.Hand.Cards.Where(c =>
                    c.Preview.Type == CardType.Attack && !c.HasKeyword(context.State, CardKeyword.Unplayable)).ToList());
            else throw new InvalidOperationException($"Unknown post-play source {power.Id.Entry}.");
            if (card == null) continue;
            context.Simulator.AutoPlay(card, nestedChoiceSourceId: power.Id.Entry);
            if (!context.Simulator.HasPendingChoice) continue;
            if (i + 1 < power.Amount)
                context.Simulator.AppendExecutionContinuation(new RepeatFrame(context.Player, power, i + 1));
            return false;
        }
        return true;
    }

    private sealed record RepeatFrame(Player Player, PowerModel Power, int Next) : ICombatPredictionExecutionFrame
    {
        public ICombatPredictionExecutionFrame Fork(PredictionForkContext context)
            => this with { Power = context.RequireRemap(Power) };
        public bool Resume(CombatPredictionSimulator simulator)
            => ContinueAutoPlays(Power, new() { Simulator = simulator, Player = Player }, Next);
    }
}

internal sealed class AfterAutoPostPlayMirrorContext : CombatMirrorContext
{
    public required Player Player { get; init; }
}

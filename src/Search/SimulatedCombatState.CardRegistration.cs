using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;

namespace CombatSolver;

internal sealed partial class SimulatedCombatState
{
    private void CaptureRegisteredCombatCards(CombatPredictionSimulator simulator)
    {
        PredictedCard[] cards = simulator.State.Players
            .SelectMany(player => simulator.State.GetPlayerCombatState(player).AllCards)
            .ToArray();
        CaptureReturningCardEligibility(simulator);
        CapturePowerAfflictionRootCards(simulator);
        if (_modHookSubscribers.HasBaseLibCardModifiers)
            foreach (PredictedCard card in cards)
                card.EnableAttachedModelForkIsolation();
        _registeredCombatCards = new(cards, InvalidateCardAndOrbHookListenersObserver,
            _modHookSubscribers.HasBaseLibCardModifiers);
    }

    private void ForkRegisteredCombatCards(SimulatedCombatState fork, PredictionForkContext context)
        => fork._registeredCombatCards = _registeredCombatCards?.Fork(context,
            fork.InvalidateCardAndOrbHookListenersObserver, _modHookSubscribers.HasBaseLibCardModifiers);

    public void RegisterGeneratedCombatCard(PredictedCard card)
    {
        bool hasModifiers = _modHookSubscribers.HasBaseLibCardModifiers;
        if (hasModifiers)
            card.EnableAttachedModelForkIsolation();
        _registeredCombatCards ??= new([], InvalidateCardAndOrbHookListenersObserver, hasModifiers);
        _registeredCombatCards.Register(card, hasModifiers);
        if (_rootHookListeners.Any(card.References) || _generatedCombatCards?.Contains(card) == true)
            return;
        (_generatedCombatCards ??= []).Add(card);
        InvalidateCardAndOrbHookListeners();
    }

    public void UnregisterGeneratedCombatCard(PredictedCard card)
    {
        _registeredCombatCards?.Remove(card, _modHookSubscribers.HasBaseLibCardModifiers);
        _returnToHandNextTurn?.Remove(card);
        if (_generatedCombatCards?.Remove(card) == true)
            InvalidateCardAndOrbHookListeners();
    }
}

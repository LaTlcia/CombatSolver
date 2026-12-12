using CombatSolver.Engine.InCombat.Mirrors.Hooks.Card;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal sealed partial class SimulatedCombatState
{
    // Observe counters on the branch receivers. Enumerating EffectivePowers just
    // for a score could materialize every deferred Power in a fresh Fork.
    internal struct ValueEngine
    {
        internal float Triggers, Progress, Generation, Draw, Scaling, Defense;
        internal bool BoundSpent;

        internal void Read(CombatPredictionSimulator sim, SimulatedCombatState owner, PowerModel power)
        {
            int n = power.Amount;
            if (n <= 0) return;
            switch (power)
            {
                case OrbitPower orbit:
                    Progress += n / (4f - owner.GetOrbitEnergyRemainder(orbit));
                    Triggers += .5f * n;
                    break;
                case PanachePower panache:
                    int left = sim.StateStore.TryGetReadOnly<PanachePredictionState>(panache, out var counter)
                        ? counter!.CardsLeft : panache.DynamicVars["CardsLeft"].IntValue;
                    Progress += n / (5f * Math.Max(1, left));
                    Triggers += n * .2f;
                    break;
                case PaleBlueDotPower dot:
                    // Once paid, the draw is already present in DrawCardsNextTurn.
                    if (!owner.IsPaleBlueDotActivated(dot))
                        Progress += n / (float)Math.Max(1, PaleBlueDotPower.cardPlayThresholdValue
                            - owner.GetCardsPlayedThisTurn(power.Owner));
                    Triggers += n;
                    break;
                case ArsenalPower or AutomationPower or AfterimagePower or DarkEmbracePower:
                    Triggers += n;
                    break;
                case SpectrumShiftPower or CreativeAiPower or CallOfTheVoidPower or HelloWorldPower:
                    Generation += n;
                    break;
                case ToolsOfTheTradePower or MachineLearningPower:
                    Draw += n;
                    break;
                case DemonFormPower or RitualPower or NoxiousFumesPower or FurnacePower:
                    Scaling += n;
                    break;
                case PlatingPower or ThornsPower or BlockNextTurnPower:
                    Defense += n;
                    break;
                case BufferPower or IntangiblePower:
                    Defense += 12 * (float)n;
                    break;
                case ChainsOfBindingPower chains:
                    BoundSpent = sim.StateStore.TryGetReadOnly<ChainsOfBindingPredictionState>(chains, out var state)
                        && state!.BoundCardPlayed;
                    break;
            }
        }
    }

    internal ValueEngine ReadValueEngine(CombatPredictionSimulator sim, Creature seat)
    {
        ValueEngine engine = default;
        if (_powers != null)
            foreach (var (key, power) in _powers)
                if (key.Owner == seat) engine.Read(sim, this, power);
        if (_addedPowerInstances != null)
            foreach (var power in _addedPowerInstances)
                if (power.Owner == seat) engine.Read(sim, this, power);
        for (int i = 0; i < _compactPowerCount; i++)
        {
            ref readonly var slot = ref _compactPowers![i];
            if (slot.Owner != seat || slot.Amount <= 0) continue;
            switch (slot.Template)
            {
                case RitualPower:
                    engine.Scaling += slot.Amount;
                    break;
                case PlatingPower or ThornsPower or BlockNextTurnPower:
                    engine.Defense += slot.Amount;
                    break;
                case BufferPower or IntangiblePower:
                    engine.Defense += 12f * slot.Amount;
                    break;
            }
        }
        return engine;
    }
}

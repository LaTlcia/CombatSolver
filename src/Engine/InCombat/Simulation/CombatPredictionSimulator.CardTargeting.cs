using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Powers;
using CombatSolver.Engine.Common;

namespace CombatSolver.Engine.InCombat.Simulation;

internal sealed partial class CombatPredictionSimulator
{
    public TargetType GetTargetType(PredictedCard card)
        => State.CombatState is SimulatedCombatState combat ? GetTargetType(combat, card.Preview) : card.Preview.TargetType;

    // Priors can also describe an offered model that has not entered a pile.
    // Dynamic targets always depend on the branch, including absent powers.
    internal static TargetType GetTargetType(SimulatedCombatState combat, CardModel card)
        => card switch
        {
            Shiv => combat.GetAmount<FanOfKnivesPower>(card.Owner.Creature) > 0
                ? TargetType.AllEnemies : TargetType.AnyEnemy,
            SovereignBlade => combat.GetAmount<SeekingEdgePower>(card.Owner.Creature) > 0
                ? TargetType.AllEnemies : TargetType.AnyEnemy,
            _ => card.TargetType,
        };
}

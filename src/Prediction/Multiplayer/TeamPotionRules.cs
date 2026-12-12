using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Potions;

namespace CombatSolver;

// A detached description. The type, target and usability come from the actual mutable bottle
// on the game thread; the search only reads these scalars and its current branch HP.
internal sealed record TeamPotionRule(string Id, PotionUsage Usage, TargetType Target, bool Available);

internal static class TeamPotionRules
{
    internal static bool IsPlayableNative(PotionModel potion)
        => potion.GetType().Assembly == typeof(PotionModel).Assembly && !potion.IsMock && potion is not DeprecatedPotion;

    internal static TeamPotionRule? Capture(PotionModel potion)
        => IsPlayableNative(potion)
            ? new(potion.Id.Entry, potion.Usage, potion.TargetType, !potion.IsQueued && potion.PassesCustomUsabilityCheck)
            : null;

    internal static bool CanUse(TeamPotionRule rule, int ownerHp, uint ownerCreatureId,
        uint? targetCreatureId, int targetHp, bool targetIsPlayer, bool targetIsEnemy, bool combat = true)
    {
        if (!rule.Available || ownerHp <= 0 || rule.Usage == PotionUsage.Automatic ||
            (!combat && rule.Usage == PotionUsage.CombatOnly))
            return false;
        if (targetCreatureId == null)
            return rule.Target is TargetType.AllEnemies or TargetType.TargetedNoCreature;
        if (targetHp <= 0) return false;
        return rule.Target switch
        {
            TargetType.AnyPlayer => targetIsPlayer,
            TargetType.AnyEnemy => targetIsEnemy,
            TargetType.Self => targetCreatureId == ownerCreatureId,
            _ => false,
        };
    }
}

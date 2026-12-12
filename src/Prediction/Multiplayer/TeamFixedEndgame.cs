using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Badges;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Relics;

namespace CombatSolver;

// A public-in-game decision root is read only on the main thread. The solver below receives numbers.
internal sealed record TeamFixedAttack(ulong Actor, int Slot, string Id, int Damage);
internal sealed record TeamFixedEndgame(uint[] Targets, int[] Hp, TeamFixedAttack[] Attacks, bool MustWinNow)
{
    internal static bool IsReviewedRoot(CombatState state, TeamSeat[] seats)
    {
        if (typeof(CombatState).Module.ModuleVersionId != ExactEndgameHost.Game ||
            state.RunState.GameMode != GameMode.Standard || state.Dominion != null || state.RunState.Modifiers.Count != 0 ||
            CombatManager.Instance.PlayersTakingExtraTurn.Count != 0 || seats.Any(s => s.Ready) ||
            state.Enemies.Count is < 1 or > 4 || state.Enemies.Any(e => !e.IsAlive || e.CombatId == null || e.Powers.Count != 0) ||
            state.Players.Any(p => p.Character is not Ironclad || p.Potions.Any() || p.Creature.Pets.Count != 0 ||
                p.Creature.Powers.Count != 0 || p.PlayerCombatState!.OrbQueue.Orbs.Count != 0) ||
            state.IterateHookListeners().Any(m => !InertBeforeEnd(m))) return false;
        var cards = state.Players.SelectMany(p => p.PlayerCombatState!.AllCards).ToArray();
        return cards.Length <= 128 && cards.All(c => c is StrikeIronclad or Burn or DefendIronclad &&
            c.Affliction == null && c.Enchantment is null or Sharp && c.GetEnchantedReplayCount() == 0) &&
            ExactEndgameHost.IsReviewed(state, cards);
    }

    // Caller has admitted the reviewed root and sealed all pending effects.
    internal static TeamFixedEndgame? Capture(CombatState state)
    {
        if (state.Enemies.Any(e => e.Block != 0)) return null;
        var attacks = new List<TeamFixedAttack>();
        bool doomed = true;
        foreach (var actor in state.Players)
        {
            var pcs = actor.PlayerCombatState!;
            var hand = pcs.Hand.Cards;
            if (pcs.PlayPile.Cards.Count != 0 || hand.Count > 12 || actor.Creature.Pets.Count != 0 ||
                hand.Any(c => !SimpleStrike(c) && c is not Burn)) return null;
            var strikes = new List<TeamFixedAttack>();
            int burn = 0;
            for (int i = 0; i < hand.Count; i++)
            {
                var c = hand[i];
                if (c.Affliction != null || c.Enchantment is not (null or Sharp) || c.GetEnchantedReplayCount() != 0) return null;
                if (c is Burn)
                {
                    if (c.Enchantment != null || !c.GetKeywordsWithSources(KeywordSources.Local).SetEquals([CardKeyword.Unplayable]) || c.DynamicVars.Damage.BaseValue != 2) return null;
                    burn += 2;
                    continue;
                }
                if (c.CurrentStarCost > 0 || c.HasStarCostX || c.GetKeywordsWithSources(KeywordSources.Local).Count != 0 ||
                    c.EnergyCost.GetWithModifiers(CostModifiers.All) != 1 ||
                    pcs.Energy > 0 && !state.Enemies.All(e => c.CanPlayTargeting(e))) return null;
                decimal amount = c.DynamicVars.Damage.BaseValue + (c.Enchantment?.Amount ?? 0);
                if (amount <= 0 || amount > 100_000 || decimal.Truncate(amount) != amount) return null;
                strikes.Add(new(actor.NetId, i, c.Id.Entry, (int)amount));
            }
            // With interchangeable unit cost and unrestricted targets a larger strike always dominates a smaller one.
            attacks.AddRange(strikes.OrderByDescending(c => c.Damage).Take(pcs.Energy));
            doomed &= burn >= (long)actor.Creature.CurrentHp + actor.Creature.Block;
        }
        return new(state.Enemies.Select(e => e.CombatId!.Value).ToArray(), state.Enemies.Select(e => e.CurrentHp).ToArray(), attacks.ToArray(), doomed);
    }

    private static bool SimpleStrike(CardModel c) => c is StrikeIronclad or StrikeSilent or StrikeDefect or StrikeRegent or StrikeNecrobinder;
    private static bool InertBeforeEnd(AbstractModel m) => m is Burn or Sharp or BurningBlood or CccComboModel or DebufferModel or MultiplayerScalingModel or
        FuzzyWurmCrawler or BigDummy or TenHpMonster or SingleAttackMoveMonster or SneakyGremlin or SlitheringStrangler or CrossbowRubyRaider ||
        m is CardModel card && (SimpleStrike(card) || card is DefendIronclad or DefendSilent or DefendDefect or DefendRegent or DefendNecrobinder);
}

using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Enchantments;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Relics;

namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    private bool _exhaustiveNoVictory;
    private delegate (List<SearchNode> Children, bool Complete)? ExactExpansion(SearchNode node);
    private sealed record FixedFight(int[] Damage, string[] Cards, uint?[] Enemies, int LeftHp, int RightHp);

    private bool CanCheckExactRoot(SearchNode node)
        => root.PlayerCount == 1 && !_includeTurnSetup && _fixedPrefixActions.Count == 0
            && VerificationRoute == null && node.Parent == null && node.ActionCount == 0
            && !node.HasPredictionRisk && !node.Snapshot.HasRisk && !node.IsTerminal
            && root.Enemies.Count is 1 or 2 && root.CapturedCardCount is > 0 and <= 128
            && root.SearchablePotionCount == 0 && root.CapturedRunModSubscriberCount == 0
            && root.CapturedCombatModSubscriberCount == 0 && !root.CapturedBaseLibCardModifiers
            && _minimumPotionUses == 0 && !_potionStrategy.HasForcedDirectives && !_theftPolicy.HasValue;

    // Read only captured data. These native models have no optional player choices,
    // reactive enemy deaths, asynchronous rewards or nonstandard combat termination.
    private bool IsReviewedEndgame(CombatPredictionSimulator sim)
    {
        var combat = (SimulatedCombatState)sim.State.CombatState;
        var player = sim.State.GetPlayerCombatState(_player);
        return _player.Character is Ironclad && !combat.HasPendingChoice
            && ((ICombatPredictionExecutionContinuationState)combat).CanSealExecutionPrefix
            && !combat.Rules.IsBlitz && !combat.Rules.IsDread && combat.Rules.DominionId == null
            && combat.Modifiers.Count == 0 && combat.Allies.Count == 1
            && combat.AdaptedOnPlay == null && root.ExactEndgameCallbacksReviewed
            && combat.EffectivePowers().Count == 0 && player.OrbQueue.Orbs.Count == 0
            && HasNoIlsProofPotions(combat)
            && combat.RelicsOf(_player).All(r => r is BurningBlood or BlackBlood)
            && combat.KnownEnemies.All(e => e.Monster is FuzzyWurmCrawler or LeafSlimeS
                or BowlbugNectar or ShrinkerBeetle or SingleAttackMoveMonster or BigDummy)
            && player.AllCards.All(c => c.Preview is Burn or StrikeIronclad or DefendIronclad or PommelStrike
                && c.Preview.Affliction == null && c.Preview.Enchantment is null or Sharp
                && c.Preview.GetEnchantedReplayCount() == 0);
    }

    // No transpositions: each child belongs to its exact ordered action prefix.
    // A cycle, depth/work limit, omitted choice or failed transition leaves Unknown.
    private bool ProveSmallDefeat(SearchNode rootNode, ExactExpansion expand, Func<bool> stop)
    {
        int remaining = 64;
        bool proved = Visit(rootNode, 0);
        if (!proved && remaining < 0)
            policy.Diagnostics.Info("[CombatSolver/Test] EXACT_EXHAUSTED outcome=unknown reason=work_limit expanded=64");
        return proved;

        bool Visit(SearchNode node, int depth)
        {
            if (stop() || node.HasPredictionRisk || node.Snapshot.HasRisk
                || node.BoundaryReason != SearchBoundaryReason.None) return false;
            if (node.IsTerminal) return node.Snapshot.PlayerDead && !node.Snapshot.AllEnemiesDead;
            if (depth >= 20 || remaining-- <= 0
                || !IsReviewedEndgame((CombatPredictionSimulator)node.Snapshot.Simulator)
                || expand(node) is not { } expansion) return false;
            try
            {
                if (!expansion.Complete || expansion.Children.Count == 0) return false;
                foreach (var child in expansion.Children)
                    if (!Visit(child, depth + 1)) return false;
                return true;
            }
            finally { ReleaseDroppedSnapshots(expansion.Children, []); }
        }
    }

    private bool TryGetFixedDamageFight(SearchNode node, out FixedFight fight)
    {
        fight = null!;
        if (root.Enemies.Count != 2) return false;
        var sim = (CombatPredictionSimulator)node.Snapshot.Simulator;
        if (!IsReviewedEndgame(sim)) return false;
        var state = sim.State.GetPlayerCombatState(_player);
        var combat = (SimulatedCombatState)sim.State.CombatState;
        var hero = sim.State.GetCreature(_player.Creature);
        var enemies = sim.State.Enemies.ToArray();
        if (enemies.Length != 2 || enemies.Any(e => !sim.State.IsHittable(e))
            || !state.PlayPile.IsEmpty || !state.DiscardPile.IsEmpty) return false;

        // Burn stays in hand. Every other usable action is a single fixed attack.
        // No mitigation or resurrection can change the lethal end-turn damage.
        var burns = state.Hand.Cards.Where(c => c.Preview is Burn).ToArray();
        if (burns.Length == 0 || burns.Any(c => c.Preview.Enchantment != null
                || !c.Preview.GetKeywordsWithSources(KeywordSources.Local).SetEquals([CardKeyword.Unplayable])
                || c.Preview.DynamicVars.Damage.BaseValue != 2m)
            || (long)hero.CurrentHp + hero.Block > 2L * burns.Length) return false;
        var attacks = state.Hand.Cards.Where(c => c.Preview is not Burn).ToList();
        bool chain = attacks.Count == 1 && attacks[0].Preview is PommelStrike;
        if (chain) attacks.AddRange(state.DrawPile.Cards);
        else if (attacks.Any(c => c.Preview is not StrikeIronclad)) return false;
        int count = attacks.Count;
        if (count == 0 || chain && (state.Energy != count || combat.GetMaxHandSize(_player) <= burns.Length)
            || !chain && state.Energy < count) return false;

        int[] damage = new int[count];
        for (int i = 0; i < count; i++)
        {
            var card = attacks[i];
            if (chain && (card.Preview is not PommelStrike || card.Preview.DynamicVars.Cards.BaseValue != 1m)
                || card.Preview.GetKeywordsWithSources(KeywordSources.Local).Count != 0
                || card.GetEnergyCostWithModifiers(sim, state) != 1 || card.GetStarCostWithModifiers(sim, state) > 0)
                return false;
            decimal value = card.Preview.DynamicVars.Damage.BaseValue + (card.Preview.Enchantment?.Amount ?? 0);
            if (value <= 0 || value > 131072 || decimal.Truncate(value) != value) return false;
            damage[i] = (int)value;
        }
        var left = sim.State.GetCreature(enemies[0]);
        var right = sim.State.GetCreature(enemies[1]);
        if (left.Block != 0 || right.Block != 0) return false;
        fight = new(damage, attacks.Select(c => c.Preview.Id.Entry).ToArray(),
            enemies.Select(e => e.CombatId).ToArray(), left.CurrentHp, right.CurrentHp);
        return true;
    }

    private static void FollowFixedTargets(SearchNode rootNode, FixedFight fight, int[] targets,
        ExactExpansion expand, Func<bool> stop)
    {
        var node = rootNode;
        try
        {
            for (int i = 0; i < targets.Length && !node.IsTerminal && !stop(); i++)
            {
                if (expand(node) is not { } expansion) break;
                var chosen = expansion.Children.FirstOrDefault(c => c.Action is { Kind: PlanActionKind.PlayCard } a
                    && a.CardId == fight.Cards[i] && a.CardOccurrence == 0 && a.TargetCombatId == fight.Enemies[targets[i]]);
                ReleaseDroppedSnapshots(expansion.Children, chosen == null ? [] : [chosen]);
                if (chosen == null) break;
                if (!ReferenceEquals(node, rootNode)) node.Snapshot.ReleaseSimulator();
                node = chosen;
            }
        }
        finally { if (!ReferenceEquals(node, rootNode)) node.Snapshot.ReleaseSimulator(); }
    }
}

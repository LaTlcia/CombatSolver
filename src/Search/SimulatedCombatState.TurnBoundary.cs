using CombatSolver.Engine.Common;
using CombatSolver.Engine.InCombat.Simulation;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CombatSolver;

internal sealed partial class SimulatedCombatState
{
    // Supplement the full continuation text with branch-only state. In particular,
    // the native continuation intentionally cannot encode combat-card references,
    // retired listeners, historical counters, or the search resource ledgers.
    internal static string? TurnBoundaryDifference(CombatPredictionSimulator x, CombatPredictionSimulator y, Player player)
    {
        var a = (SimulatedCombatState)x.State.CombatState;
        var b = (SimulatedCombatState)y.State.CombatState;
        var left = x.State.GetPlayerCombatState(player);
        var right = y.State.GetPlayerCombatState(player);
        if (left.Phase != PlayerTurnPhase.Play || right.Phase != PlayerTurnPhase.Play
            || !left.HooksActive || !right.HooksActive || a.HasPendingChoice || b.HasPendingChoice
            || left.PlayPile.Cards.Count != 0 || right.PlayPile.Cards.Count != 0
            || a._nextCreatureId != b._nextCreatureId || a._roundNumber != b._roundNumber
            || a._currentSide != b._currentSide || a._battlewornDummyTimedOut != b._battlewornDummyTimedOut
            || !Order(a._allies, b._allies) || !Order(a._enemies, b._enemies)
            || !Order(a._knownEnemies, b._knownEnemies) || !Order(a._escapedCreatures, b._escapedCreatures)
            || !Order(a._monsterIntStates, b._monsterIntStates)) return "phase_or_roster";
        if (!a.SameTurnAi(b)) return "ai";
        if (a.LifecycleDifference(b) is { } mismatch) return mismatch;
        if (!a.SameResources(b)) return "ledger";
        if (!SameGenerationHistory(x.History, y.History)) return "generated";
        if (!a.CardsMatch(b, left.Hand.Cards, right.Hand.Cards) || !a.CardsMatch(b, left.DrawPile.Cards, right.DrawPile.Cards)
            || !a.CardsMatch(b, left.DiscardPile.Cards, right.DiscardPile.Cards)
            || !a.CardsMatch(b, left.ExhaustPile.Cards, right.ExhaustPile.Cards)) return "piles";
        if (!a.CardsMatch(b, a._registeredCombatCards, b._registeredCombatCards)
            || !a.CardsMatch(b, a._generatedCombatCards, b._generatedCombatCards)
            || !a.CardMatches(b, a._lastAttackPreviousTurn?.GetValueOrDefault(player), b._lastAttackPreviousTurn?.GetValueOrDefault(player))
            || !a.CardMatches(b, a._lastAttackThisTurn?.GetValueOrDefault(player), b._lastAttackThisTurn?.GetValueOrDefault(player)))
            return "registered_cards";
        if (!CreaturesMatch(a._knownEnemies) || !CreaturesMatch(a._allies)) return "roster_stats";

        var powers = a.EffectivePowers();
        var other = b.EffectivePowers();
        if (powers.Count != other.Count) return "power_count";
        for (int i = 0; i < powers.Count; i++)
        {
            var p = powers[i];
            var q = other[i];
            if (p.GetType() != q.GetType() || p.Amount == 0 || q.Amount == 0
                || !ReferenceEquals(p.Owner, q.Owner) || !ReferenceEquals(p.Applier, q.Applier)
                || !ReferenceEquals(p.Target, q.Target)) return "power_binding";
            if (p is PaleBlueDotPower dot && q is PaleBlueDotPower peer
                && a.IsPaleBlueDotActivated(dot) != b.IsPaleBlueDotActivated(peer))
                return "power_trigger";
        }
        return x.StateStore.SameBoundaryValues(y.StateStore, powers, other) ? null : "store";

        bool CreaturesMatch(IReadOnlyList<Creature> creatures)
        {
            foreach (var creature in creatures)
            {
                var first = x.State.GetCreature(creature);
                var second = y.State.GetCreature(creature);
                if (first.CurrentHp != second.CurrentHp || first.MaxHp != second.MaxHp
                    || first.Block != second.Block || first.DefersDeathCleanup || second.DefersDeathCleanup) return false;
            }
            return true;
        }
    }

    private bool SameTurnAi(SimulatedCombatState b)
    {
        if ((_monsterAiStates?.Count ?? 0) != (b._monsterAiStates?.Count ?? 0)) return false;
        if (_monsterAiStates == null) return true;
        foreach (var (owner, ai) in _monsterAiStates)
        {
            if (!b._monsterAiStates!.TryGetValue(owner, out var peer)
                || !ReferenceEquals(ai.Monster, peer.Monster) || !ReferenceEquals(ai.Machine, peer.Machine)
                || !ReferenceEquals(ai.Static, peer.Static) || ai.NeedsInitialRoll != peer.NeedsInitialRoll
                || ai.KnowledgeDemonCurseCounter != peer.KnowledgeDemonCurseCounter
                || ai.Current.Id != peer.Current.Id || ai.Current.FollowUpStateId != peer.Current.FollowUpStateId
                || ai.Current.MustPerformOnceBeforeTransitioning != peer.Current.MustPerformOnceBeforeTransitioning
                || !Order(ai.StateLog, peer.StateLog)) return false;
        }
        return true;
    }

    private string? LifecycleDifference(SimulatedCombatState b)
    {
        if (!Map(_drawNextTurn, b._drawNextTurn)) return nameof(_drawNextTurn);
        if (!Set(_retiredRootPowerSlots, b._retiredRootPowerSlots)) return nameof(_retiredRootPowerSlots);
        if (!Set(_skipNextDurationTick, b._skipNextDurationTick)) return nameof(_skipNextDurationTick);
        if (!Set(_skipNextMove, b._skipNextMove)) return nameof(_skipNextMove);
        if (!Map(_pressureGunBonus, b._pressureGunBonus)) return nameof(_pressureGunBonus);
        if (!Map(_steamEruptionDamage, b._steamEruptionDamage)) return nameof(_steamEruptionDamage);
        if (!Map(_steamEruptionPhases, b._steamEruptionPhases)) return nameof(_steamEruptionPhases);
        if (!Map(_aeonglassAdditionalStrength, b._aeonglassAdditionalStrength)) return nameof(_aeonglassAdditionalStrength);
        if (!Map(_aeonglassWitherUpgradeCount, b._aeonglassWitherUpgradeCount)) return nameof(_aeonglassWitherUpgradeCount);
        if (!Map(_nemesisShouldApplyIntangible, b._nemesisShouldApplyIntangible)) return nameof(_nemesisShouldApplyIntangible);
        if (!Map(_tenderCardsPlayed, b._tenderCardsPlayed)) return nameof(_tenderCardsPlayed);
        if (!Map(_attacksPlayedThisTurn, b._attacksPlayedThisTurn)) return nameof(_attacksPlayedThisTurn);
        if (!Map(_shivsPlayedThisTurn, b._shivsPlayedThisTurn)) return nameof(_shivsPlayedThisTurn);
        if (!Map(_blockCardsPlayedThisTurn, b._blockCardsPlayedThisTurn)) return nameof(_blockCardsPlayedThisTurn);
        if (!Map(_skillCardsPlayedThisTurn, b._skillCardsPlayedThisTurn)) return nameof(_skillCardsPlayedThisTurn);
        if (!Map(_cardsExhaustedThisTurn, b._cardsExhaustedThisTurn)) return nameof(_cardsExhaustedThisTurn);
        if (!Set(_doomAppliersThisTurn, b._doomAppliersThisTurn)) return nameof(_doomAppliersThisTurn);
        if (!Set(_unblockedDamageThisTurn, b._unblockedDamageThisTurn)) return nameof(_unblockedDamageThisTurn);
        if (!Map(_incomingAttack, b._incomingAttack)) return nameof(_incomingAttack);
        if (!HitCounts(_poweredAttackHitsThisTurn, b._poweredAttackHitsThisTurn)) return nameof(_poweredAttackHitsThisTurn);
        if (!Map(_cardsDiscardedThisTurn, b._cardsDiscardedThisTurn)) return nameof(_cardsDiscardedThisTurn);
        if (!Map(_creatureAttacksThisTurn, b._creatureAttacksThisTurn)) return nameof(_creatureAttacksThisTurn);
        if (!Map(_energySpentThisTurn, b._energySpentThisTurn)) return nameof(_energySpentThisTurn);
        if (!Map(_starsGainedThisTurn, b._starsGainedThisTurn)) return nameof(_starsGainedThisTurn);
        if (!Map(_nonHandDrawsThisTurn, b._nonHandDrawsThisTurn)) return nameof(_nonHandDrawsThisTurn);
        if (!Map(_statusCardsDrawnThisTurn, b._statusCardsDrawnThisTurn)) return nameof(_statusCardsDrawnThisTurn);
        if (!Map(_cardPlaySeriesStartedThisTurn, b._cardPlaySeriesStartedThisTurn)) return nameof(_cardPlaySeriesStartedThisTurn);
        if (!Map(_zeroCostAttackStartsThisTurn, b._zeroCostAttackStartsThisTurn)) return nameof(_zeroCostAttackStartsThisTurn);
        if (!Map(_attackPlayStartsThisTurn, b._attackPlayStartsThisTurn)) return nameof(_attackPlayStartsThisTurn);
        if (!Map(_cardPlayStartsThisTurn, b._cardPlayStartsThisTurn)) return nameof(_cardPlayStartsThisTurn);
        if (!Map(_attackSkillStartsThisTurn, b._attackSkillStartsThisTurn)) return nameof(_attackSkillStartsThisTurn);
        if (!Map(_playerTurnNumbers, b._playerTurnNumbers)) return nameof(_playerTurnNumbers);
        if (!Map(_knowledgeDemonCurseCounters, b._knowledgeDemonCurseCounters)) return nameof(_knowledgeDemonCurseCounters);
        if (!Set(_dampenCasters, b._dampenCasters)) return nameof(_dampenCasters);
        if (!Map(_deathPhases, b._deathPhases)) return nameof(_deathPhases);
        if (!Map(_stolenStrength, b._stolenStrength)) return nameof(_stolenStrength);
        if (!Map(_stolenDexterity, b._stolenDexterity)) return nameof(_stolenDexterity);
        if (!Map(_simulatedOsties, b._simulatedOsties)) return nameof(_simulatedOsties);
        if (!Map(_simulatedOstyMaxHp, b._simulatedOstyMaxHp)) return nameof(_simulatedOstyMaxHp);
        if (!Map(_cardsPlayedThisTurn, b._cardsPlayedThisTurn)) return nameof(_cardsPlayedThisTurn);
        if (!Map(_manualCardsPlayedThisTurn, b._manualCardsPlayedThisTurn)) return nameof(_manualCardsPlayedThisTurn);
        if (!Set(_fetchCardsPlayedThisTurn, b._fetchCardsPlayedThisTurn)) return nameof(_fetchCardsPlayedThisTurn);
        if (!Set(_skillsPlayedThisTurn, b._skillsPlayedThisTurn)) return nameof(_skillsPlayedThisTurn);
        if (_swordSageCardsInitialized != b._swordSageCardsInitialized) return nameof(_swordSageCardsInitialized);
        if (_lastNormalizedVitalSparkAmount != b._lastNormalizedVitalSparkAmount) return nameof(_lastNormalizedVitalSparkAmount);
        if (!SamePowerOrder(b)) return nameof(_powerListenerOrder);
        if (!PowerCards(b, _nightmareSelections, b._nightmareSelections)) return nameof(_nightmareSelections);
        if (!PowerCards(b, _showOffSources, b._showOffSources)) return nameof(_showOffSources);
        if (!CardSet(b, _returnToHandNextTurn, b._returnToHandNextTurn)) return nameof(_returnToHandNextTurn);
        if (!CardMap(b, _swordSageReplayBonuses, b._swordSageReplayBonuses)) return nameof(_swordSageReplayBonuses);
        if (!CardMap(b, _dampenOriginalUpgrades, b._dampenOriginalUpgrades)) return nameof(_dampenOriginalUpgrades);
        return null;
    }

    // Fork remaps card and listener wrappers. Match their slots in the two
    // ordered registrations, then check physical identity and lifecycle data.
    private bool SamePowerOrder(SimulatedCombatState peer)
    {
        var a = _powerListenerOrder;
        var b = peer._powerListenerOrder;
        if (ReferenceEquals(a, b)) return true;
        if ((a?.Count ?? 0) != (b?.Count ?? 0)) return false;
        if (a == null || b == null) return true;
        var left = EffectivePowers();
        var right = peer.EffectivePowers();
        if (left.Count != right.Count) return false;
        for (int i = 0; i < a.Count; ++i)
        {
            // Fixed instances are cloned on Fork. Scalar slot numbers are local
            // to a branch. Their identities are positions in the active ordering.
            var first = a[i];
            var second = b[i];
            if ((first.Fixed == null) != (second.Fixed == null) || (first.Slot >= 0) != (second.Slot >= 0))
                return false;
            var source = BindListener(first);
            int at = 0;
            while (at < left.Count && !ReferenceEquals(left[at], source)) ++at;
            if (at == left.Count || !ReferenceEquals(right[at], peer.BindListener(second))) return false;
        }
        return true;
    }

    private PredictedCard? PeerCard(SimulatedCombatState peer, PredictedCard card)
    {
        int slot = _registeredCombatCards?.IndexOf(card) ?? -1;
        if (slot < 0 || peer._registeredCombatCards == null || slot >= peer._registeredCombatCards.Count) return null;
        var mapped = peer._registeredCombatCards[slot];
        return CardMatches(peer, card, mapped) ? mapped : null;
    }

    private bool CardMap(SimulatedCombatState peer, Dictionary<PredictedCard, int>? a, Dictionary<PredictedCard, int>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Count != b.Count) return false;
        foreach (var (card, value) in a)
            if (PeerCard(peer, card) is not { } other || !b.TryGetValue(other, out int n) || n != value) return false;
        return true;
    }

    private bool CardSet(SimulatedCombatState peer, HashSet<PredictedCard>? a, HashSet<PredictedCard>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Count != b.Count) return false;
        foreach (var card in a)
            if (PeerCard(peer, card) is not { } other || !b.Contains(other)) return false;
        return true;
    }

    private bool PowerCards<T>(SimulatedCombatState peer, Dictionary<T, PredictedCard>? a, Dictionary<T, PredictedCard>? b)
        where T : PowerModel
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Count != b.Count) return false;
        var left = EffectivePowers();
        var right = peer.EffectivePowers();
        if (left.Count != right.Count) return false;
        int matched = 0;
        for (int i = 0; i < left.Count; i++)
        {
            if (left[i] is not T source || !a.TryGetValue(source, out var card)) continue;
            if (right[i] is not T target || !b.TryGetValue(target, out var mapped)
                || !CardMatches(peer, card, mapped)) return false;
            matched++;
        }
        return matched == a.Count;
    }

    private bool SameResources(SimulatedCombatState b)
        => Map(_simulatedPlayerGold, b._simulatedPlayerGold) && Map(_statefulRelicStates, b._statefulRelicStates)
        && Map(_cumulativeHpLost, b._cumulativeHpLost) && Map(_directKillHpLost, b._directKillHpLost)
        && Map(_recoveredHp, b._recoveredHp) && Map(_potionSlots, b._potionSlots)
        && Map(_freeEntropicPotions, b._freeEntropicPotions) && Order(_potionUses, b._potionUses)
        && Map(_madScienceUsedByPlayer, b._madScienceUsedByPlayer)
        && _outstandingStolenGold == b._outstandingStolenGold && _outstandingStolenCards == b._outstandingStolenCards
        && (HopperForecast == null ? b.HopperForecast == null : b.HopperForecast != null && HopperForecast.SameAs(b.HopperForecast))
        && _longTermResourceValue == b._longTermResourceValue
        && _growthRewards == b._growthRewards && _brightestFlameMaxHpSpent == b._brightestFlameMaxHpSpent
        && _angerCopiesGenerated == b._angerCopiesGenerated && _deathSaveUseCount == b._deathSaveUseCount
        && _deathSaveRelicHpRestored == b._deathSaveRelicHpRestored && _deathSavePotionHpRestored == b._deathSavePotionHpRestored;

    private static bool HitCounts(PoweredAttackHits? a, PoweredAttackHits? b)
        => ReferenceEquals(a, b) || a != null && b != null && ReferenceEquals(a.Root, b.Root)
            && a.Counts.AsSpan().SequenceEqual(b.Counts) && Map(a.Summons, b.Summons);

    private static bool Map<K, V>(IReadOnlyDictionary<K, V>? a, IReadOnlyDictionary<K, V>? b) where K : notnull
    {
        if (ReferenceEquals(a, b)) return true;
        if (a?.Count != b?.Count || a == null || b == null) return false;
        foreach (var (key, value) in a)
            if (!b.TryGetValue(key, out var other) || !EqualityComparer<V>.Default.Equals(value, other)) return false;
        return true;
    }

    private static bool Set<T>(IReadOnlySet<T>? a, IReadOnlySet<T>? b)
        => ReferenceEquals(a, b) || a != null && b != null && a.SetEquals(b);

    private static bool Order<T>(IReadOnlyList<T>? a, IReadOnlyList<T>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a?.Count != b?.Count || a == null || b == null) return false;
        for (int i = 0; i < a.Count; ++i)
            if (!EqualityComparer<T>.Default.Equals(a[i], b[i])) return false;
        return true;
    }

    // The aggregate generated-card counter alone is insufficient: a future
    // predicate may count copies of a particular generated card.
    private static bool SameGenerationHistory(CombatPredictionHistory x, CombatPredictionHistory y)
    {
        using var other = y.GetEnumerator();
        foreach (var entry in x)
        {
            if (entry is not CombatPredictionCardGeneratedEntry a) continue;
            if (NextGenerated() is not { } b || a.Creator != b.Creator || a.ResultKind != b.ResultKind
                || a.Card.Id != b.Card.Id || a.Card.Owner != b.Card.Owner || a.Card.Type != b.Card.Type
                || a.Card.UpgradeLevel != b.Card.UpgradeLevel) return false;
        }
        return NextGenerated() == null;

        CombatPredictionCardGeneratedEntry? NextGenerated()
        {
            while (other.MoveNext())
                if (other.Current is CombatPredictionCardGeneratedEntry generated) return generated;
            return null;
        }
    }

    private bool CardsMatch(SimulatedCombatState peer, IReadOnlyList<PredictedCard>? a, IReadOnlyList<PredictedCard>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a?.Count != b?.Count || a == null || b == null) return false;
        for (int i = 0; i < a.Count; ++i)
            if (!CardMatches(peer, a[i], b[i])) return false;
        return true;
    }

    private bool CardMatches(SimulatedCombatState peer, PredictedCard? a, PredictedCard? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.HasCheckedPowerAfflictionEntry != b.HasCheckedPowerAfflictionEntry
            || !ReferenceEquals(a.DupeSource?.Original, b.DupeSource?.Original)) return false;
        if (!ReferenceEquals(a.Original, b.Original))
        {
            // A replay allocates fresh generated models. Their ordered generation
            // and registration slots, not their names, establish the bijection.
            int slot = _generatedCombatCards?.IndexOf(a) ?? -1;
            if (slot < 0 || slot != peer._generatedCombatCards?.IndexOf(b)
                || _registeredCombatCards?.IndexOf(a) is not (>= 0)
                || _registeredCombatCards.IndexOf(a) != peer._registeredCombatCards?.IndexOf(b)) return false;
        }
        return ReferenceEquals(a.Preview, b.Preview)
            || CardChoiceSupport.ChoiceCardKey(a) == CardChoiceSupport.ChoiceCardKey(b);
    }
}

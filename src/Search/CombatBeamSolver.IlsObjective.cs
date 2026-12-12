namespace CombatSolver;

// The loss and kill turn are absolute from the request's root. Passing a child's
// witness to its parent must not charge the loss on the connecting edge again.
internal readonly record struct WinCost(int Loss, int KillTurn, int Potions = 0) : IComparable<WinCost>
{
    // null means no permanent card loss. Zero is a priced loss and must lose an equal-HP tie.
    public int? LostCardPenalty { get; init; }

    public VictoryResources? Resources { get; init; }

    public int CompareTo(WinCost other) => Compare(other, out _);

    public int Compare(WinCost other, out string field)
    {
        var left = Resources;
        var right = other.Resources;
        field = "death_saves";
        int order = (left?.DeathSaves ?? 0).CompareTo(right?.DeathSaves ?? 0);
        if (order != 0) return order;
        field = "theft";
        order = (left?.TheftPriority ?? 0).CompareTo(right?.TheftPriority ?? 0);
        if (order != 0) return order;
        long deficit = (left?.StrategicDeficit ?? Loss) + (long)LostCardPenalty.GetValueOrDefault();
        long otherDeficit = (right?.StrategicDeficit ?? other.Loss) + (long)other.LostCardPenalty.GetValueOrDefault();
        field = "net_strategic_hp";
        order = (deficit + (left?.PotionPrice ?? 0)).CompareTo(otherDeficit + (right?.PotionPrice ?? 0));
        // At identical strategic outcomes an extra bottle never buys tempo.
        if (order != 0 && (deficit != otherDeficit || left?.GrowthCount != right?.GrowthCount ||
            LostCardPenalty != other.LostCardPenalty)) return order;
        field = "lost_card";
        order = LostCardPenalty.HasValue.CompareTo(other.LostCardPenalty.HasValue);
        if (order != 0) return order;
        field = "growth";
        order = (right?.GrowthCount ?? 0).CompareTo(left?.GrowthCount ?? 0);
        if (order != 0) return order;
        field = "strategic_hp";
        order = deficit.CompareTo(otherDeficit);
        if (order != 0) return order;
        field = "optional_potions";
        order = (left?.OptionalPotions ?? Potions).CompareTo(right?.OptionalPotions ?? other.Potions);
        if (order != 0) return order;
        field = "potion_price";
        order = (left?.PotionPrice ?? 0).CompareTo(right?.PotionPrice ?? 0);
        if (order != 0) return order;
        field = "policy_bounds";
        order = PolicyOptimal(other).CompareTo(PolicyOptimal(this));
        if (order != 0) return order;
        order = KillTurn.CompareTo(other.KillTurn);
        field = order == 0 ? "equal" : "kill_turn";
        return order;
    }

    internal static bool PolicyOptimal(WinCost? win)
        => win is { LostCardPenalty: null, Resources: {
            OptionalPotions: 0, DeathSaves: 0, RecoveredTheft: true, HpAtBound: true, GrowthAtBound: true } };

}

internal readonly record struct VictoryResources(int StrategicDeficit, int DeathSaves, int TheftPriority,
    bool RecoveredTheft, int GrowthCount, int OptionalPotions, int PotionPrice, bool HpAtBound, bool GrowthAtBound);

internal sealed partial class CombatBeamSolver
{
    // The terminal archive survives rollout and beam pruning.
    private SearchNode? _lossFirstBest;

    private SearchNode? _hopperRecovery, _hopperEscape;

    private bool ObserveHopperOutcome(SearchNode node)
    {
        if (!policy.HopperRecoveryHpAllowance.HasValue) return false;
        ref SearchNode? previous = ref (node.Snapshot.UnrecoveredCards > 0 ? ref _hopperEscape : ref _hopperRecovery);
        if (previous != null && LossWinCost(node).CompareTo(LossWinCost(previous)) >= 0) return false;
        previous = node;
        return true;
    }

    private int? AbsoluteHopperLoss(SearchNode? node) =>
        node == null ? null : battleDamage.HpLostSoFar + node.Snapshot.CumulativePlayerHpLost;

    private bool PermittedLossRoute(SearchNode node)
    {
        int uses = ExplicitPotionUseCount(node);
        if (uses < _minimumPotionUses || _potionPolicy == SolverPotionPolicy.RequireAtLeastOne && uses == 0)
            return false;
        if (!_enforcePotionDirectives) return _potionPolicy != SolverPotionPolicy.Disabled || uses == 0;
        var forced = _potionStrategy.EvaluateForcedUses(node);
        return forced.AllForcedUsesSatisfied
            && (_potionPolicy != SolverPotionPolicy.Disabled || uses <= forced.ForcedUseCount);
    }

    private bool EligibleLossWin(SearchNode node) => IsSimulatedVictory(node)
        && node.ActionCount > 0 && node.Snapshot.CombatEndedTurn.HasValue && node.Snapshot.ProjectedPlayerHp > 0 && PermittedLossRoute(node);

    private VictoryResources VictoryValue(SearchNode node)
    {
        var snapshot = node.Snapshot;
        var forced = _potionStrategy.EvaluateForcedUses(node);
        int optional = ExplicitPotionUseCount(node) - forced.ForcedUseCount;
        int price = 0;
        if (optional > 0 && (_potionPolicy == SolverPotionPolicy.Smart || forced.ForcedUseCount > 0))
        {
            int ambergris = -forced.ForcedAmbergrisCount;
            for (var step = node; step.Action != null; step = step.Parent!)
                if (PotionUsePolicy.IsExplicitAmbergris(step.Action)) ambergris++;
            price = PotionUsePolicy.SmartRoutePrice(snapshot.ExplicitPotionStrategicCost - forced.ForcedStrategicHpCost,
                optional, root.PotionRewardOutlook.ReplacementHpCredit, ambergris, root.InitialPlayerMaxHp, _strategicBossHpRelief);
        }
        int hp = ActEndingBossPolicy.StrategicHpDeficit(snapshot.CumulativePlayerHpLost,
            Math.Max(0, root.InitialPlayerMaxHp - snapshot.PlayerMaxHp),
            snapshot.RecoveredPlayerHp + root.PostCombatRelicHeal.MonotoneHealFor(snapshot.PlayerHp, snapshot.PlayerMaxHp),
            _strategicBossHpRelief, snapshot.DeathSaveHpRestored);
        int headroom = root.RootMaxHpIsCeiling || root.HasOnlyPostCombatHealing
            ? root.InitialPlayerMaxHp - root.InitialPlayerHp : int.MaxValue;
        long healing = root.HasOnlyPostCombatHealing ? 0 : root.CanCertifyRemainingHealing
            ? root.InitialRemainingHealingUpperBound : int.MaxValue;
        bool thresholdHeal = policy.RelicTargets.Any(t => t.Id == RelicCounterId.MeatOnTheBone);
        int cap = (int)Math.Min(headroom, healing + root.PostCombatRelicHeal.UnconditionalHeal
            + (thresholdHeal ? root.PostCombatRelicHeal.WoundedHeal : 0));
        bool growthCapped = !policy.EffectiveHasGrowthTargets || root.ExhaustingGrowthUpperBound is { } bound
            && snapshot.GrowthRewards.Satisfies(bound);
        bool recovered = snapshot.OutstandingStolenResource == 0 && !snapshot.ForfeitsEncounterGold && snapshot.UnrecoveredCards == 0;
        return new(hp - snapshot.StrategicHpCredit, snapshot.ProjectedDeathSaveUseCount,
            _theftPolicy == SolverTheftPolicy.PreserveResources && !policy.HopperRecoveryHpAllowance.HasValue
                ? checked(snapshot.OutstandingStolenResource * 2 + (snapshot.ForfeitsEncounterGold ? 1 : 0)) : 0,
            recovered, snapshot.StrategyGoalCount, optional, price,
            cap != int.MaxValue && hp - snapshot.RelicCounters.HealingHpCredit
                <= -ActEndingBossPolicy.PersistentValueOfRecoveredHp(cap, _strategicBossHpRelief),
            growthCapped && policy.RelicTargetsSatisfied(snapshot.RelicCounters));
    }

    private WinCost LossWinCost(SearchNode node)
        => new(node.Snapshot.CumulativePlayerHpLost, node.Snapshot.CombatEndedTurn!.Value, node.PotionCount)
            { LostCardPenalty = node.Snapshot.UnrecoveredCards > 0 ? policy.HopperRecoveryHpAllowance : null,
              Resources = VictoryValue(node) };

    private FinalPlanSelection MaterializeLossSelection(SearchNode node)
    {
        var value = VictoryValue(node);
        int saved = _zeroPotionWin == null ? 0 : Math.Max(0, VictoryValue(_zeroPotionWin).StrategicDeficit - value.StrategicDeficit);
        return new(new(node, node.Snapshot, SearchFeatures.Capture(node), node.FutureSoldHp,
            battleDamage.SoldHpCommitted + node.FutureSoldHp, node.PotionCount, node.Score), 0, saved, value.PotionPrice);
    }

    private SearchNode? _zeroPotionWin;
}

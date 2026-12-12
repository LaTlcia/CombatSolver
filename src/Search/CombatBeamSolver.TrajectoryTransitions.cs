namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    private static bool IsSimulatedVictory(SearchNode node)
        => node.Snapshot.AllEnemiesDead && !node.Snapshot.PlayerDead
            && !node.Snapshot.HasRisk && node.BoundaryReason == SearchBoundaryReason.None;

    private double TrajectoryCost(SearchNode node)
    {
        SimulationSnapshot s = node.Snapshot;
        bool won = IsSimulatedVictory(node);
        int hp = ActEndingBossPolicy.StrategicHpDeficit(s.CumulativePlayerHpLost,
            Math.Max(0, root.InitialPlayerMaxHp - s.PlayerMaxHp),
            s.RecoveredPlayerHp + ActEndingBossPolicy.RankedPostCombatRelicHeal(root.PostCombatRelicHeal,
                won, s.PlayerHp, s.PlayerMaxHp), _strategicBossHpRelief, s.DeathSaveHpRestored) - s.StrategicHpCredit;
        return won ? hp : hp + s.EnemyHp;
    }

    // Trajectory searches revisit prefixes. Simulate the legal successors of this exact position without
    // charging Beam's shared transposition, dominance or cycle-admission tables.
    private List<SearchNode> BuildTrajectoryChildren(SearchNode parent, bool enumeratePhysicalCards = false, bool allowOptionalPotions = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (parent.IsTerminal || parent.Snapshot.PlayerDead || parent.Snapshot.AllEnemiesDead
            || parent.Snapshot.BoundaryReason != SearchBoundaryReason.None)
            throw new InvalidOperationException("ILS 不能展开终结节点。");

        _run.ReusedNodeSnapshots++;
        _run.Expanded++;
        using ExpansionBatch batch = RentExpansionBatch();
        var plan = new ExpansionPlan(parent, CardNameFirst: true);
        foreach (PreparedCardAction action in EnumeratePlannedCardActions(plan, enumeratePhysicalCards))
        {
            GeneratePreparedCardAction(parent, action, seed: null, replayForkGate: null,
                batch: batch, allowPendingChoiceDeferral: false);
        }
        if (allowOptionalPotions || _potionStrategy.HasForcedDirectives)
            GenerateRawPotionCandidates(parent, batch, allowOptionalPotions);
        GenerateRawEndTurnCandidates(parent, batch, publishBaselines: false);

        List<SearchNode> children = new(batch.Cards.Count + batch.Potions.Count + batch.EndTurns.Count);
        foreach (RawCardCandidate card in batch.Cards)
            children.Add(card.Node);
        children.AddRange(batch.Potions);
        children.AddRange(batch.EndTurns);

        int transferred = 0;
        try
        {
            while (transferred < children.Count)
            {
                SearchNode child = children[transferred];
                // A potion can autoplay a card which requests a new player turn.
                // The next action must use the turn that the simulator actually reached.
                if (enumeratePhysicalCards && child.Turn != child.Snapshot.Turn)
                    child = child with
                    {
                        Turn = child.Snapshot.Turn,
                        Action = child.Action! with { EndsPlayerTurn = child.Snapshot.Turn > parent.Snapshot.Turn },
                        CombatProgress = parent.CombatProgress.Advance(child.Snapshot),
                    };
                // A single walk has no turn-wide comparison set for opportunity-cost estimates.
                if (child.IsTerminal || child.Turn > parent.Turn)
                    child = child with { Outcome = CreateUncomparedTurnOutcome(child) };
                children[transferred] = child;
                batch.Transfer(child.Snapshot);
                transferred++;
            }
            return children;
        }
        catch
        {
            for (int index = 0; index < transferred; index++)
                children[index].Snapshot.ReleaseSimulator();
            throw;
        }
    }
}

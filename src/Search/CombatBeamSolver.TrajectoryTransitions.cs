namespace CombatSolver;

internal sealed partial class CombatBeamSolver
{
    private static bool IsSimulatedVictory(SearchNode node)
        => node.Snapshot.AllEnemiesDead && !node.Snapshot.PlayerDead
            && !node.Snapshot.HasRisk && node.BoundaryReason == SearchBoundaryReason.None;

    // BuildTrajectoryChildren emits the complete choice subtree of one descriptor
    // contiguously, in play/potion/pass order. Each level samples only distinct
    // eligible groups, even after an earlier draw removed a sibling from the bag.
    private struct IlsActionDraw
    {
        private int families, descriptors;
        private PlanAction? previous;
        private bool takeFamily, takeDescriptor;
        internal int SelectedChoices { get; private set; }

        internal bool Consider(PlanAction move, Random random)
        {
            if (previous == null || move.Kind != previous.Kind)
            {
                takeFamily = ++families == 1 || random.Next(families) == 0;
                descriptors = 0;
            }
            if (takeFamily && (descriptors == 0 || !SameIlsDescriptor(move, previous!)))
            {
                takeDescriptor = ++descriptors == 1 || random.Next(descriptors) == 0;
                if (takeDescriptor) SelectedChoices = 0;
            }
            previous = move;
            return takeFamily && takeDescriptor && (++SelectedChoices == 1 || random.Next(SelectedChoices) == 0);
        }
    }

    private static SearchNode? SampleIlsAlternative(List<SearchNode> children, PlanAction? excluded, Random random)
    {
        IlsActionDraw draw = default;
        SearchNode? selected = null;
        foreach (var child in children)
            if (!SameIlsMove(child.Action, excluded) && draw.Consider(child.Action!, random))
                selected = child;
        return selected;
    }

    private void CaptureDiscardRegrets(List<SearchNode> children)
    {
        for (int start = 0; start < children.Count; start++)
        {
            var descriptor = children[start].Action!;
            if (!CardChoiceSupport.SelectsDiscard(descriptor)) continue;
            int end = start + 1;
            while (end < children.Count && SameIlsDescriptor(descriptor, children[end].Action!)) end++;
            if (end == start + 1) continue;
            float best = float.NegativeInfinity;
            for (int i = start; i < end; i++)
            {
                var node = children[i];
                if (node.IsTerminal || node.HasPredictionRisk || node.Turn != descriptor.Turn) continue;
                var retained = CardChoiceSupport.RetainedAfterDiscard(node.Snapshot.Simulator, _player);
                node.Snapshot.TacticalChoicePrior = retained;
                best = Math.Max(best, retained);
            }
            for (int i = start; i < end; i++)
            {
                var node = children[i];
                if (node.IsTerminal || node.HasPredictionRisk || node.Turn != descriptor.Turn) continue;
                node.Snapshot.TacticalChoicePrior = Math.Max(-20f, .5f * (node.Snapshot.TacticalChoicePrior - best));
            }
            start = end - 1;
        }
    }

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
    private List<SearchNode> BuildTrajectoryChildren(SearchNode parent, bool enumeratePhysicalCards = false,
        bool allowOptionalPotions = true, PolicyExpansion? prior = null, List<SearchNode>? scratch = null, bool sampleSelections = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (parent.IsTerminal || parent.Snapshot.PlayerDead || parent.Snapshot.AllEnemiesDead
            || parent.Snapshot.BoundaryReason != SearchBoundaryReason.None)
            throw new InvalidOperationException("ILS 不能展开终结节点。");

        _run.ReusedNodeSnapshots++;
        _run.Expanded++;
        using ExpansionBatch batch = RentExpansionBatch();
        if (prior != null)
        {
            prior.Partial = false;
            // The scope ends before scoring, strict verification or a proof can
            // revisit this parent. Setup choices never enter this path.
            var previous = _choiceExpansion;
            _choiceExpansion = prior.SampleChoices(parent, allowOptionalPotions || sampleSelections) ? prior : null;
            try
            {
                float endTurn = prior.Expand(this, parent, batch, allowOptionalPotions);
                GenerateRawEndTurnCandidates(parent, batch, publishBaselines: false);
                foreach (var pass in batch.EndTurns) pass.Snapshot.ActionPrior = endTurn;
            }
            finally { _choiceExpansion = previous; }
        }
        else
        {
            var plan = new ExpansionPlan(parent, CardNameFirst: true);
            foreach (PreparedCardAction action in EnumeratePlannedCardActions(plan, enumeratePhysicalCards))
                GeneratePreparedCardAction(parent, action, seed: null, replayForkGate: null,
                    batch: batch, allowPendingChoiceDeferral: false);
            if (allowOptionalPotions || _potionStrategy.HasForcedDirectives)
                GenerateRawPotionCandidates(parent, batch, allowOptionalPotions);
            GenerateRawEndTurnCandidates(parent, batch, publishBaselines: false);
        }

        var children = scratch ?? new List<SearchNode>(batch.Cards.Count + batch.Potions.Count + batch.EndTurns.Count);
        if (children.Count != 0) throw new InvalidOperationException("Unreleased ILS expansion buffer.");
        foreach (RawCardCandidate card in batch.Cards)
            children.Add(card.Node);
        children.AddRange(batch.Potions);
        children.AddRange(batch.EndTurns);

        int transferred = 0;
        try
        {
            CaptureDiscardRegrets(children);
            while (transferred < children.Count)
            {
                SearchNode child = children[transferred];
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

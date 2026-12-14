namespace CombatSolver;

// A secondary ordering hint only. Never used for legality, pruning, the
// incumbent comparison, replay validation, or the deterministic primary lane.
internal static class CombatValueGuidance
{
    [ThreadStatic] private static float[]? scratch;
    [field: ThreadStatic] internal static bool DisableForEvaluation { get; set; }

    internal static bool Enabled(IlsRole role)
        => (role is IlsRole.Rescue or IlsRole.Conserve) && !DisableForEvaluation;

    private static Span<float> Rent(int n)
    {
        int size = checked(n * (CombatValueFeatures.Width + 2));
        if (scratch == null || scratch.Length < size)
            scratch = new float[Math.Max(64 * (CombatValueFeatures.Width + 2), size)];
        return scratch.AsSpan(0, size);
    }

    // The loss head predicts total winning cost (HP and optional potion price)
    // in 40-HP units. Smooth tails preserve differences on large encounters
    // even after the win probability or a clipped forecast would have saturated.
    internal static double Score(float winLogit, float normalizedLoss, IlsRole role)
    {
        if (!float.IsFinite(winLogit) || !float.IsFinite(normalizedLoss))
            throw new InvalidOperationException("战斗价值网络输出非有限数。");
        double win = winLogit, cost = normalizedLoss - 1d;
        int priority = role switch { IlsRole.Rescue => 6, IlsRole.Conserve => 3, _ => 4 };
        return priority * win / Math.Sqrt(6.25 + win * win)
            - (8 - priority) * cost / Math.Sqrt(1 + cost * cost);
    }

    internal static double RankOpening(SearchNode node)
    {
        if (DisableForEvaluation || node.HasPredictionRisk || node.IsTerminal) return 0;
        var snapshot = node.Snapshot;
        if (snapshot.ValueHeads is not { } heads)
        {
            if (!snapshot.HasSimulator) return 0;
            Span<float> input = stackalloc float[CombatValueFeatures.Width];
            Span<float> output = stackalloc float[2];
            CombatValueFeatures.WriteForValue(snapshot.Simulator, input);
            CombatValueNetwork.Evaluate(input, output);
            heads = (output[0], output[1]);
            snapshot.ValueHeads = heads;
        }
        return Score(heads.WinLogit, heads.Loss, IlsRole.Explore);
    }

    internal static void RankTeam(TeamNativePotionBranch parent,
        ReadOnlySpan<(TeamNativePotionBranch Child, TeamAction[] Actions)> candidates, Span<double> result, int lane)
    {
        var role = (IlsRole)lane;
        if (!Enabled(role) || candidates.IsEmpty) { result.Clear(); return; }
        // EndTurn is deliberately not packed. Anchor the prior at the current
        // position so a high absolute loss forecast cannot force a free pass.
        const int width = CombatValueFeatures.Width;
        var batch = Rent(candidates.Length + 1);
        for (int i = 0; i < candidates.Length; i++)
            CombatValueFeatures.WriteForValue(candidates[i].Child.Simulator, batch.Slice(i * width, width));
        CombatValueFeatures.WriteForValue(parent.Simulator, batch.Slice(candidates.Length * width, width));
        var output = batch[((candidates.Length + 1) * width)..];
        CombatValueNetwork.Evaluate(batch[..^output.Length], output);
        double anchor = Score(output[^2], output[^1], role);
        for (int i = 0; i < result.Length; i++)
            result[i] = Math.Clamp(Score(output[i * 2], output[i * 2 + 1], role) - anchor, -2, 2);
    }

    internal static bool HasSoloValue(SearchNode node)
        => !node.HasPredictionRisk && !node.Snapshot.PlayerDead && node.Snapshot.ValueHeads.HasValue;

    internal static void RankSolo(IReadOnlyList<SearchNode> nodes, Span<double> result, IlsRole role)
    {
        result.Clear();
        if (!Enabled(role)) return;
        const int width = CombatValueFeatures.Width;
        Span<int> missing = nodes.Count <= 256 ? stackalloc int[nodes.Count] : new int[nodes.Count];
        int count = 0;
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.HasPredictionRisk || node.Snapshot.PlayerDead) continue;
            if (node.Snapshot.ValueHeads is { } heads)
                result[i] = Score(heads.WinLogit, heads.Loss, role);
            else if (node.Snapshot.HasSimulator)
                missing[count++] = i;
        }
        if (count == 0) return;
        var batch = Rent(count);
        for (int row = 0; row < count; row++)
            CombatValueFeatures.WriteForValue(nodes[missing[row]].Snapshot.Simulator, batch.Slice(row * width, width));
        var output = batch[(count * width)..];
        CombatValueNetwork.Evaluate(batch[..^output.Length], output);
        for (int row = 0; row < count; row++)
        {
            int i = missing[row];
            float win = output[row * 2], loss = output[row * 2 + 1];
            result[i] = Score(win, loss, role);
            nodes[i].Snapshot.ValueHeads = (win, loss);
        }
    }
}

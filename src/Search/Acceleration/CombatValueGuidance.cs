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

    private static void Score(Span<float> buffer, Span<double> result, IlsRole role)
    {
        var output = buffer[(result.Length * CombatValueFeatures.Width)..];
        CombatValueNetwork.Evaluate(buffer[..^output.Length], output);
        for (int i = 0; i < result.Length; i++)
        {
            double win = 1 / (1 + Math.Exp(-output[i * 2]));
            double loss = Math.Clamp(output[i * 2 + 1] * 40, 0, 100);
            result[i] = role == IlsRole.Rescue ? (win - .5) * 10 - loss * .08 : (win - .5) * 5 - loss * .16;
        }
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
            CombatValueFeatures.Write(candidates[i].Child.Simulator, batch.Slice(i * width, width));
        CombatValueFeatures.Write(parent.Simulator, batch.Slice(candidates.Length * width, width));
        Span<double> values = stackalloc double[candidates.Length + 1];
        Score(batch, values, role);
        for (int i = 0; i < result.Length; i++)
            result[i] = Math.Clamp(values[i] - values[^1], -2, 2);
    }

    internal static void RankSolo(IReadOnlyList<SearchNode> nodes, Span<double> result, IlsRole role)
    {
        var batch = Rent(nodes.Count);
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            var row = batch.Slice(i * CombatValueFeatures.Width, CombatValueFeatures.Width);
            if (node.Snapshot.HasSimulator && !node.Snapshot.PlayerDead && !node.HasPredictionRisk)
                CombatValueFeatures.Write(node.Snapshot.Simulator, row);
            else row.Clear();
        }
        Score(batch, result, role);
        for (int i = 0; i < nodes.Count; i++)
            if (!nodes[i].Snapshot.HasSimulator || nodes[i].Snapshot.PlayerDead || nodes[i].HasPredictionRisk)
                result[i] = 0;
    }
}

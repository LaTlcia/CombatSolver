namespace CombatSolver;

internal sealed record PreviewMapStep(int Col, int Row);
internal sealed record MapPreviewRequest(Guid RequestId, Guid GameModuleId, Guid SolverModuleId, string RootToken,
    byte[] RunSave, PreviewMapStep[] Path, byte[] Settings, int Seed, int Nodes, int TimeMs)
{
    public SolverPotionPolicy PotionPolicy { get; init; } = SolverPotionPolicy.Smart;
    public WorkerRequest? CombatOrigin { get; init; }
    public byte[]? WinningRoute { get; init; }
    public bool RestAtRoot { get; init; }
    public VictoryExitCandidate? VerifyExit { get; init; }
}
internal sealed record MapPreviewResult(string RootToken, string Status, string? EncounterId = null,
    int? Loss = null, int? KillTurn = null, string? Condition = null, PreviewMapStep[][]? Continuations = null)
{
    public string? Diagnostic { get; init; }
    public byte[]? VictoryRoute { get; init; }
    public int Potions { get; init; }
    public int? LostCardPenalty { get; init; }
    public int? HopperRecoveryLoss { get; init; }
    public int? HopperEscapeLoss { get; init; }
    public string? CombatRoot { get; init; }
    public string? VictoryScope { get; init; }
}
internal sealed record NextBattleRow(string Path, string Status, string? EncounterId, int? Loss, int? KillTurn, string? Condition)
{
    internal int Potions { get; init; }
    internal int? LostCardPenalty { get; init; }
    internal int? HopperRecoveryLoss { get; init; }
    internal int? HopperEscapeLoss { get; init; }
}
internal sealed record NextBattleView(long Version, NextBattleRow[] Rows);

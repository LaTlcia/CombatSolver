namespace CombatSolver.Api;

public enum CombatVerdict { Unknown, Winnable, ProvenUnwinnable }

/// <summary>A native victory after combat hooks, before a reward selection. Payload arrays are caller-owned.</summary>
public sealed record CombatExit(string Id, int KillHp, int SettledHp, byte[] Replay)
{
    public int ProtocolVersion => 1;
    public required string RootToken { get; init; }
    public required Guid GameModuleId { get; init; }
    public required Guid SolverModuleId { get; init; }
    public required int KillTurn { get; init; }
    public required int SettledMaxHp { get; init; }
    public required string?[] PotionSlots { get; init; }
    public required byte[] SettledRun { get; init; }

    internal CombatExit Copy() => this with
    {
        Replay = (byte[])Replay.Clone(), SettledRun = (byte[])SettledRun.Clone(), PotionSlots = (string?[])PotionSlots.Clone(),
    };
}

public sealed record CombatAnalysis(string RootToken, CombatVerdict Verdict, string? Boundary,
    IReadOnlyList<CombatExit> Exits)
{
    public int ProtocolVersion => 1;
    public required string PotionPolicy { get; init; }
    public required IReadOnlyList<string> PotionDirectives { get; init; }
    public int CandidateLimit => VictoryExitCandidates.Limit;
    public int CandidatesSubmitted { get; init; }
    public bool CandidateLimitReached { get; init; }
}

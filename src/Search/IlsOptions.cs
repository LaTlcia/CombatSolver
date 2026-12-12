namespace CombatSolver;

internal enum IlsRole { Primary, Rescue, Conserve, Explore }

internal sealed record IlsOptions(int Seed, int StallLimit = 48, int MaxActions = 128, int MaxTurns = 24)
{
    internal IlsRole Role { get; init; }
    public bool LossFirst { get; init; }
    public bool ExtendStallAfterDeath { get; init; }
    public bool RestartAfterDeath { get; init; }
#if OFFLINE_SEARCH_EXPERIMENTS
    public bool Anneal { get; init; }
    public bool SearchTurns { get; init; }
    public bool TurnFeedback { get; init; } = true;
    public int TurnWidth { get; init; } = 6;
#endif
    public int? ActionBudget { get; init; }
    public bool StopAtLossTurnFloor { get; init; }
}

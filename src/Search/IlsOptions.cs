namespace CombatSolver;

internal enum IlsRole { Primary, Rescue, Conserve, Explore }

[Flags]
internal enum IlsFeatures
{
    None = 0,
    Joint = 1,
    Opening = 2,
    Boundary = 4,
    Checkpoints = 8,
    Policy = 16,
    Widen = 32,
    All = Joint | Opening | Boundary | Checkpoints | Policy | Widen
}

internal sealed record IlsOptions(int Seed, int StallLimit = 48, int MaxActions = 128, int MaxTurns = 24)
{
    // Immutable, request-local switches let the offline host isolate each optimization.
    internal IlsFeatures Features { get; init; } = IlsFeatures.All;
    internal bool Enabled(IlsFeatures flag) => (Features & flag) == flag;
    // Optional offline observation. Only immutable, already verified decisions leave a lane.
    internal Action<IlsRole, IlsOpeningPool.Seed>? OpeningObserver { get; init; }
    // Imported prefixes are evidence to replay, never an admission to the proof tree.
    internal IlsOpeningPool.Seed? TacticalSeed { get; init; }
    internal IlsOpeningPool.Seed? RestartPrefix { get; init; }
    internal OpeningFamily? TacticalPreference { get; init; }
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

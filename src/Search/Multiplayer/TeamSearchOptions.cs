namespace CombatSolver;

internal sealed record TeamSearchOptions(int MaxPhases = 24, int MaxActionsPerSeat = 128,
    int ChoiceWidth = 3, int MaxPileChoices = 18, int MaxHandChoices = 24)
{
    internal const int PhaseLimit = 96;
    internal const int ActionsPerSeatLimit = 512;
    internal const int ChoiceWidthLimit = 32;
    internal static TeamSearchOptions Default { get; } = new();
    public TeamPotionDirective[] PotionDirectives { get; init; } = [];
    public int? HopperRecoveryHpAllowance { get; init; }
    public IlsRole OpeningRole { get; init; }
    public bool UseActionCache { get; init; }
}

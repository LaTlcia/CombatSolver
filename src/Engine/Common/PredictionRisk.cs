namespace CombatSolver.Engine.Common;

internal enum PredictionRiskReason
{
    MethodNotMirrored,
    MethodMirrorIncomplete,
    UnresolvedPlayerChoice,
    CardDrawLimitExceeded,
    OrbChannelLimitExceeded,
    CardDrawCycle,
    UnresolvedCardDrawCycle,
}

internal class PredictionRisk(bool hasRisk)
{
    public static PredictionRisk None { get; } = new(false);

    public virtual bool HasRisk { get; } = hasRisk;
}

namespace CombatSolver;

internal static class HopperCostText
{
    internal static string? Format(int? recovery, int? escape)
    {
        if (recovery == null && escape == null) return null;
        string Amount(int? loss) => loss is int hp ? hp + " HP" : SolverText.Get("代价未知");
        return SolverText.Format($"保牌 {Amount(recovery)} · 放跑 {Amount(escape)}");
    }
}

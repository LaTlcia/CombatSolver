using System.Diagnostics;

namespace CombatSolver;

// One clock per decision. Only the merge owner records verified improvements.
// Completion of later slices, display refreshes and toggling auto never rebase it.
internal sealed class ThinkingWindow(int budgetMs, bool quick, bool team = false)
{
    internal readonly long Started = Stopwatch.GetTimestamp();
    internal TimeSpan Elapsed => Stopwatch.GetElapsedTime(Started);
    internal long ElapsedMs => (long)Elapsed.TotalMilliseconds;
    internal volatile bool Quick = quick;
    internal volatile bool Automatic;
    private long _primaryEnd = -1, _lastImprovement = -1;

    internal static int PatienceMs(int totalMs, bool quick, bool team = false)
        => totalMs <= 40_000 || quick && team ? 0
            : quick ? Math.Clamp(totalMs / 10, 6_000, 15_000)
            : Math.Clamp(totalMs / 4, 15_000, 45_000);

    internal int Patience => PatienceMs(budgetMs, Quick, team);
    internal long LastImprovement => Volatile.Read(ref _lastImprovement);
    internal long PrimaryEnd => Volatile.Read(ref _primaryEnd);
    internal void FinishPrimary(long now) => Interlocked.CompareExchange(ref _primaryEnd, now, -1);
    internal void Improved(long now) => Volatile.Write(ref _lastImprovement, now);

    internal int RemainingBudget(long now) => (int)Math.Clamp(budgetMs - now, 0, budgetMs);

    // A stalled rescue (no verified victory) or a still-running primary gets the entire budget.
    internal int Remaining(long now)
    {
        int patience = Patience;
        long primary = PrimaryEnd, improved = LastImprovement;
        long limit = patience == 0 || primary < 0 || improved < 0
            ? budgetMs : Math.Min(budgetMs, Math.Max(primary, improved) + patience);
        return (int)Math.Clamp(limit - now, 0, budgetMs);
    }

    internal int AutomaticWaitMs(long now, bool available, bool optimal)
        => Automatic && !Quick && available && !optimal ? Remaining(now) : 0;
}

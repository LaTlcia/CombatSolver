namespace CombatSolver;

// Bias one in three perturbations toward a decision preceding observed damage.
// Both solo and team paths describe their own turn number and cumulative loss.
internal static class AdaptiveIlsSchedule
{
    internal static int ChooseCut<T>(IReadOnlyList<T> path, Random random, int attempt,
        Func<T, int> cumulativeLoss, Func<T, int> turnNumber)
    {
        if (attempt % 3 != 0) return random.Next(path.Count - 1);
        int loss = -1;
        int losses = 0;
        for (int i = 1; i < path.Count; i++)
            if (cumulativeLoss(path[i]) > cumulativeLoss(path[i - 1]) && random.Next(++losses) == 0)
                loss = i - 1;
        if (loss < 0) return random.Next(path.Count - 1);
        int earliest = loss;
        int turn = turnNumber(path[loss]) - random.Next(2);
        while (earliest > 0 && turnNumber(path[earliest - 1]) >= turn) earliest--;
        return random.Next(earliest, loss + 1);
    }
}

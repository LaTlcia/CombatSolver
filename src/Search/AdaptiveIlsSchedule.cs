namespace CombatSolver;

// Bias one in three perturbations toward a decision preceding observed damage.
// Both solo and team paths describe their own turn number and cumulative loss.
internal static class AdaptiveIlsSchedule
{
    // Do not steal the initial independent repairs or Smart's protected and
    // step-down visits (multiples of four and the immediately preceding slot).
    internal static bool JointSlot(int attempt, bool expensiveWin) =>
        attempt >= 5 && ((attempt & 7) is 5 or 6 || expensiveWin && (attempt & 7) == 1);

    // Keep independent draws without replacement for each style. A wide opening
    // must not spend the entire stall budget on the first repair style.
    internal sealed class RepairOrder(int alternatives, bool interleave, Func<Random, int, int>? draw = null)
    {
        private readonly int[][] bags = new int[3][];
        private int emitted;

        internal (int Alternative, int Style)? Next(Random random)
        {
            if (emitted == alternatives * bags.Length) return null;
            int style = interleave ? emitted % bags.Length : emitted / alternatives;
            int taken = interleave ? emitted / bags.Length : emitted % alternatives;
            emitted++;
            if (draw != null) return (draw(random, style), style);
            int[] bag = bags[style] ??= Enumerable.Range(0, alternatives).ToArray();
            int remaining = alternatives - taken;
            int index = random.Next(remaining);
            int choice = bag[index];
            bag[index] = bag[remaining - 1];
            return (choice, style);
        }
    }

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

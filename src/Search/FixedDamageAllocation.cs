using System.Numerics;

namespace CombatSolver;

internal static class FixedDamageAllocation
{
    // Offsets represent actual damage, including overkill. The interval of valid
    // left totals is [leftHp,total-rightHp]. A step is a single-target attack.
    internal static bool TrySolve(IReadOnlyList<int> damage, int leftHp, int rightHp,
        Func<bool> shouldStop, out int[]? targets)
    {
        targets = null;
        if (leftHp <= 0 || rightHp <= 0 || damage.Count > 2048 || shouldStop()) return false;
        long total = 0;
        int maximum = 0;
        foreach (int value in damage)
        {
            if (value <= 0) return false;
            total += value;
            maximum = Math.Max(maximum, value);
        }
        if (total < (long)leftHp + rightHp) return true;

        // From any winning partition, move redundant hits to the right until
        // removing one more left hit drops below leftHp.
        long limit = Math.Min(total - rightHp, (long)leftHp + maximum - 1);
        if (limit > 131072) return false;
        int upper = (int)limit;
        ulong[] reached = new ulong[upper / 64 + 1];
        int[] last = new int[upper + 1];
        reached[0] = 1;
        for (int index = 0; index < damage.Count; index++)
        {
            int hit = damage[index];
            if (shouldStop()) return false;
            if (hit > upper) continue;
            int offset = hit / 64, shift = hit % 64;
            for (int word = reached.Length - 1; word >= offset; word--)
            {
                if ((word & 255) == 0 && shouldStop()) return false;
                ulong moved = reached[word - offset] << shift;
                if (shift != 0 && word > offset)
                    moved |= reached[word - offset - 1] >> (64 - shift);
                ulong added = moved & ~reached[word];
                reached[word] |= moved;
                while (added != 0)
                {
                    int amount = word * 64 + BitOperations.TrailingZeroCount(added);
                    added &= added - 1;
                    if (amount > upper) continue;
                    last[amount] = index;
                    if (amount < leftHp) continue;
                    targets = Enumerable.Repeat(1, damage.Count).ToArray();
                    for (int sum = amount; sum > 0; sum -= damage[last[sum]])
                        targets[last[sum]] = 0;
                    // If an assigned pile had overkill, redirect leftover hits to
                    // its surviving opponent. Entries after both deaths are unused.
                    long left = leftHp, right = rightHp;
                    for (int i = 0; i < targets.Length && (left > 0 || right > 0); i++)
                    {
                        if (left <= 0) targets[i] = 1;
                        if (right <= 0) targets[i] = 0;
                        if (targets[i] == 0) left -= damage[i];
                        else right -= damage[i];
                    }
                    return true;
                }
            }
        }
        return true;
    }
}

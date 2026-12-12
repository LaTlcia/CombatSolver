namespace CombatSolver;

// Each process owns an interval of the same permutation of nonnegative Random seeds.
// A very long lane yields at the end of its interval instead of entering a sibling's range.
internal sealed class SearchSeedSequence(int firstSeed)
{
    internal const int BlockSize = 2048;
    private long _next;

    internal int Reserve()
    {
        long offset = Interlocked.Add(ref _next, BlockSize) - BlockSize;
        if (offset >= 1L << 31) throw new InvalidOperationException("Search seed space exhausted.");
        int origin = firstSeed == int.MinValue ? int.MaxValue : Math.Abs(firstSeed);
        return Advance(origin, (int)offset);
    }

    internal static int Advance(int origin, int index)
        => (int)(unchecked((uint)origin + (uint)index * 0x9e3779b9u) & int.MaxValue);
}

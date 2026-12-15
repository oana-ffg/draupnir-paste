namespace Draupnir;

// Admits work while the bytes in flight stay within a limit. One item is always admitted when
// nothing is in flight, so a single large item is never refused. Thread-safe.
internal sealed class ByteBudget(long limit)
{
    private readonly object gate = new();
    private long used;

    internal bool TryTake(long size)
    {
        lock (gate)
        {
            if (used > 0 && used + size > limit) return false;
            used += size;
            return true;
        }
    }

    internal void Return(long size)
    {
        lock (gate) used -= size;
    }
}

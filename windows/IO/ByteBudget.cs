using System;

namespace Draupnir;

// Claim the actual HGLOBAL size before allocating a managed copy. A successful read transfers
// that claim to the queue until persistence finishes.
internal sealed class ByteBudget(long limit)
{
    private readonly object gate = new();
    private long used;

    internal bool TryTake(long size)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        lock (gate)
        {
            if (size > limit - used) return false;
            used += size;
            return true;
        }
    }

    internal FormatRead Read(int size, Func<byte[]?> copy)
    {
        if (!TryTake(size)) return new(ReadStatus.TooLarge);
        byte[]? data = null;
        try
        {
            data = copy();
            return data == null ? new(ReadStatus.Unreadable) : new(ReadStatus.Data, data);
        }
        finally { if (data == null) Return(size); }
    }

    internal void Return(long size)
    {
        lock (gate)
        {
            if (size < 0 || size > used) throw new ArgumentOutOfRangeException(nameof(size));
            used -= size;
        }
    }
}

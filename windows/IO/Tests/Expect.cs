using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace Draupnir.Tests;

internal static class Expect
{
    internal static void Check(bool success, string reason)
    {
        if (!success) throw new Exception(reason);
    }

    internal static async Task<T> Reject<T>(Func<Task> operation, [CallerMemberName] string caller = "") where T : Exception
    {
        try { await operation().Bounded(caller); }
        catch (T error) { return error; }
        throw new Exception($"Expected {typeof(T).Name}.");
    }

    internal static void Throws<T>(Action operation, string reason) where T : Exception
    {
        try { operation(); }
        catch (T) { return; }
        throw new Exception(reason);
    }
}

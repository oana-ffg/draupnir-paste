using System;
using System.Threading.Tasks;
using Draupnir;

namespace Draupnir.Bridge;

internal static class Checks
{
    internal static void Require(bool predicate, string reason)
    {
        if (!predicate) throw new InvalidOperationException(reason);
    }

    internal static async Task<string> FailureCode(Func<Task> operation)
    {
        try { await operation(); }
        catch (CoreException ex) { return ex.Code; }
        throw new InvalidOperationException("Expected a core failure.");
    }
}

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir.Tests;

// Distinguish a stalled test from a timeout or cancellation expected from the product.
internal sealed class TestTimeoutException(string operation, TimeSpan limit)
    : Exception($"Timed out after {limit.TotalSeconds}s in {operation}.")
{
    internal string Operation => operation;
}

internal static class TestRun
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan GroupLimit = TimeSpan.FromMinutes(1);

    internal static Task Portable(string name, Action run) =>
        Portable(name, () => { run(); return Task.CompletedTask; });

    internal static Task Portable(string name, Func<Task> run) => Group("portable", name, run);

    internal static Task Group(string suite, string name, Func<Task> run)
    {
        Console.WriteLine($"[{suite}] Starting {name}");
        Console.Out.Flush();
        return Worker(name, run);
    }

    internal static Task Worker(string name, Func<Task> run)
    {
        // Start on a worker so the deadline also covers blocking code before the
        // first await, synchronous disposal and any waits inside library calls.
        return Watch(Task.Run(run), name, GroupLimit, TimeProvider.System);
    }

    internal static Task Bounded(this Task task, [CallerMemberName] string operation = "", TimeProvider? clock = null) =>
        Watch(task, operation, Limit, clock ?? TimeProvider.System);

    internal static async Task<T> Bounded<T>(this Task<T> task, [CallerMemberName] string operation = "", TimeProvider? clock = null)
    {
        await Watch(task, operation, Limit, clock ?? TimeProvider.System);
        return await task;
    }

    private static async Task Watch(Task task, string operation, TimeSpan limit, TimeProvider time)
    {
        if (task.IsCompleted) { await task; return; }
        using var deadline = new CancellationTokenSource(limit, time);
        try { await task.WaitAsync(deadline.Token); }
        catch (OperationCanceledException ex) when (ex.CancellationToken == deadline.Token)
        {
            var failure = new TestTimeoutException(operation, limit);
            // Cleanup may itself fail, e.g. when closing a peer after a timed-out write.
            if (time == TimeProvider.System) Console.Error.WriteLine(failure.Message);
            throw failure;
        }
    }
}

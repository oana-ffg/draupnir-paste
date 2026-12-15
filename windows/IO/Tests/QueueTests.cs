using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

internal static class QueueTests
{
    internal static async Task RunAsync()
    {
        bool posting = false;
        int writes = 0;
        var queue = new ClipboardQueue(() => posting);
        await Reject<Win32Exception>(() => queue.InvokeAsync(() => ++writes, default));
        posting = true;
        using var cancel = new CancellationTokenSource();
        var cancelled = queue.InvokeAsync(() => ++writes, cancel.Token);
        cancel.Cancel();
        var live = queue.InvokeAsync(() => ++writes, default);
        queue.Drain();
        Check(await live == 1, "failed posts and cancelled actions cannot run on the next message");
        await Reject<OperationCanceledException>(() => cancelled);

        using var running = new CancellationTokenSource();
        var started = queue.InvokeAsync(() => { running.Cancel(); return ++writes; }, running.Token);
        queue.Drain();
        Check(await started == 2, "cancellation cannot release buffers once a job owns them");

        var abandoned = queue.InvokeAsync(() => ++writes, default);
        queue.Stop(new ClipboardStoppedException("loop ended"));
        queue.Drain();
        await Reject<ClipboardStoppedException>(() => abandoned);
        await Reject<ClipboardStoppedException>(() => queue.InvokeAsync(() => ++writes, default));
        Check(writes == 2, "shutdown fails all queued and future jobs without running them");
    }
}

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

internal sealed class ClipboardStoppedException(string message) : InvalidOperationException(message);

// PostMessage never calls the window synchronously. Hold the queue lock across post and enqueue,
// so neither an older message nor a dying pump can take ownership of an unposted action.
internal sealed class ClipboardQueue(Func<bool> post)
{
    private readonly Queue<Action<Exception?>> pending = new();
    private Exception? stopped;

    internal async Task<T> InvokeAsync<T>(Func<T> body, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        int claimed = 0;
        using var cancel = token.Register(() =>
        {
            if (Interlocked.Exchange(ref claimed, 1) == 0) result.SetCanceled(token);
        });
        lock (pending)
        {
            if (stopped != null) throw stopped;
            if (!post()) throw new Win32Exception(Marshal.GetLastPInvokeError());
            pending.Enqueue(reason =>
            {
                if (Interlocked.Exchange(ref claimed, 1) != 0) return;
                if (reason != null) result.SetException(reason);
                else
                {
                    try { result.SetResult(body()); }
                    catch (Exception ex) { result.SetException(ex); }
                }
            });
        }
        // Once started, only the action may release the caller's buffers.
        return await result.Task.ConfigureAwait(false);
    }

    internal void Drain()
    {
        while (true)
        {
            Action<Exception?>? run;
            lock (pending)
            {
                if (!pending.TryDequeue(out run)) return;
            }
            run(null);
        }
    }

    internal void Stop(Exception reason)
    {
        lock (pending)
        {
            stopped ??= reason;
            while (pending.TryDequeue(out var complete)) complete(stopped);
        }
    }
}

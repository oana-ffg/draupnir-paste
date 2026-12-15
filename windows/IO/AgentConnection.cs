using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// Keep the read non-faulting on peer shutdown. The pipe must always join it, including
// after an unrelated failure, before accepting another connection on the same handle.
internal enum PeerEnd { Closed, ExtraInput, Broken, Cancelled }

internal static class AgentConnection
{
    internal static async Task<PeerEnd> ObserveAsync(Task<int> read)
    {
        try { return await read == 0 ? PeerEnd.Closed : PeerEnd.ExtraInput; }
        catch (IOException) { return PeerEnd.Broken; }
        catch (OperationCanceledException) { return PeerEnd.Cancelled; }
    }

    internal static void CheckClose(PeerEnd end)
    {
        if (end == PeerEnd.Cancelled) throw new OperationCanceledException();
        if (end == PeerEnd.Broken) throw new IOException("The agent connection broke.");
        if (end == PeerEnd.ExtraInput) throw new InvalidDataException("An agent sent more than one request on a connection.");
    }

    internal static async Task<string> RespondAsync(Task<PeerEnd> peer, Func<CancellationToken, Task<string>> respond,
        CancellationToken stop)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        lifetime.CancelAfter(TimeSpan.FromSeconds(67));
        lifetime.Token.ThrowIfCancellationRequested();
        if (peer.IsCompleted) throw Disconnected(await peer);
        var response = respond(lifetime.Token);
        try
        {
            if (await Task.WhenAny(peer, response).WaitAsync(lifetime.Token) == peer)
                throw Disconnected(await peer);
        }
        catch
        {
            // Cancellation withdraws permission to type. Approval, clipboard cleanup and
            // the final audit can outlive that permission, and still belong to this listener.
            lifetime.Cancel();
            try { await response; }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                // The broker acknowledged cancellation. Preserve the original pipe failure.
            }
            throw;
        }
        return await response;
    }

    private static Exception Disconnected(PeerEnd end)
    {
        CheckClose(end);
        return new EndOfStreamException("The agent disconnected before the reply.");
    }
}

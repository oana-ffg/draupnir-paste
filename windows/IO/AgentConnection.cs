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

    // Give even an expired refusal a fresh budget. DisconnectNamedPipe discards unread
    // data, so keep the connection until the client closes or the write budget runs out.
    internal static async Task ReplyAsync(Stream pipe, string reply, Task<PeerEnd> peer, TimeProvider time, CancellationToken stop)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1), time);
        using var writing = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, stop);
        await Framing.WriteLineAsync(pipe, reply, writing.Token);
        CheckClose(await peer.WaitAsync(writing.Token));
    }

    internal static void Drain(Task listener, Problems problems, TimeSpan timeout)
    {
        // The next successful listener clears agent-pipe, but cannot resolve a missing audit.
        const string key = "agent-shutdown";
        if (!listener.Wait(timeout))
            problems.Report(key, CoreCode.Error,
                "The agent endpoint did not stop in time. A paste outcome may be missing from Activity. Check the destination before retrying.",
                problems.Dismiss(key));
    }

    private static Exception Disconnected(PeerEnd end)
    {
        CheckClose(end);
        return new EndOfStreamException("The agent disconnected before the reply.");
    }
}

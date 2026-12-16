using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// Keep the read non-faulting on peer shutdown. The pipe must always join it, including
// after an unrelated failure, before accepting another connection on the same handle.
internal enum PeerEnd { Closed, ExtraInput, Broken, Cancelled }

internal readonly record struct AgentRequest(string Line, CancellationToken Session);

internal sealed class AgentConnection(NamedPipeServerStream pipe, CancellationToken session, CancellationToken stop)
{
    internal const int BufferSize = 8192;

    internal static async Task<AgentConnection> AcceptAsync(NamedPipeServerStream pipe,
        Func<CancellationToken> currentSession, CancellationToken stop)
    {
        while (true)
        {
            // Bind before the overlapped accept. Its continuation can run after a lock,
            // even if the client connected and wrote its request before the lock.
            var session = currentSession();
            using var accepting = CancellationTokenSource.CreateLinkedTokenSource(stop, session);
            try
            {
                await pipe.WaitForConnectionAsync(accepting.Token);
                return new AgentConnection(pipe, session, stop);
            }
            catch (OperationCanceledException) when (session.IsCancellationRequested && !stop.IsCancellationRequested)
            {
                // An idle listener has no client to refuse. Re-arm it for the new session.
                continue;
            }
        }
    }

    internal async Task ServeAsync(Func<AgentRequest, CancellationToken, Task<string>> answer)
    {
        string request;
        using (var reading = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            // Let an accepted client finish its frame and receive a definite refusal
            // during shutdown, without waiting the full read budget for a stalled writer.
            using var closing = stop.Register(() => reading.CancelAfter(TimeSpan.FromSeconds(1)));
            request = await Framing.ReadLineAsync(pipe, reading.Token);
        }
        using var watching = new CancellationTokenSource();
        var peer = ObserveAsync(pipe.ReadAsync(new byte[1].AsMemory(), watching.Token).AsTask());
        try
        {
            string reply = session.IsCancellationRequested ? AgentBroker.SessionEnded() :
                await RespondAsync(peer, token => answer(new AgentRequest(request, session), token), stop);
            if (Content.Utf8.GetByteCount(reply) >= Framing.Limit)
                reply = AgentBroker.Failure(CoreCode.TooLarge, "The reply exceeds the agent message limit.");
            await ReplyAsync(pipe, reply, peer, TimeProvider.System);
        }
        finally
        {
            // A read from this connection must never consume the next client's request.
            watching.Cancel();
            await peer;
        }
    }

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
        if (stop.IsCancellationRequested) return AgentBroker.SessionEnded();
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
    internal static async Task ReplyAsync(Stream pipe, string reply, Task<PeerEnd> peer, TimeProvider time)
    {
        using var writing = new CancellationTokenSource(TimeSpan.FromSeconds(1), time);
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

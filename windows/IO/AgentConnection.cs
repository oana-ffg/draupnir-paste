using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// One outstanding read spans dispatch, reply and client close. A hang-up before the keystroke
// cancels the request. After input, the paste owns settlement even if the pipe has moved on.
internal static class AgentConnection
{
    internal static async Task<string> RespondAsync(Task<int> peer, Func<CancellationToken, Task<string>> respond,
        CancellationToken stop)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop);
        // Longest valid deadline plus the clipboard settlement budget.
        lifetime.CancelAfter(TimeSpan.FromSeconds(67));
        try
        {
            if (peer.IsCompleted) throw await DisconnectAsync(peer);
            var response = respond(lifetime.Token);
            if (await Task.WhenAny(peer, response).WaitAsync(lifetime.Token) == peer)
                throw await DisconnectAsync(peer);
            return await response;
        }
        finally { lifetime.Cancel(); }
    }

    private static async Task<Exception> DisconnectAsync(Task<int> peer) => await peer == 0
        ? new EndOfStreamException("The agent disconnected before the reply.")
        : new InvalidDataException("An agent sent more than one request on a connection.");
}

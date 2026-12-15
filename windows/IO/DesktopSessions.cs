using System.Threading;

namespace Draupnir;

// Agents may connect on either side of a transition, but a request cannot span it.
// A return notification can lag behind input at the drawer or be delivered twice.
internal sealed class DesktopSessions
{
    private CancellationTokenSource agent = new(), human = new();
    internal CancellationToken Agent => Volatile.Read(ref agent).Token;
    internal CancellationToken Human => Volatile.Read(ref human).Token;

    internal void Change(bool leaving)
    {
        Interlocked.Exchange(ref agent, new()).Cancel();
        if (leaving) Interlocked.Exchange(ref human, new()).Cancel();
    }
}

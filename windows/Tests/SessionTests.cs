using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Draupnir.Bridge.Checks;

namespace Draupnir.Bridge;

internal static class SessionTests
{
    private sealed class Clock : TimeProvider
    {
        internal long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    internal static async Task RunAsync()
    {
        foreach (var check in new Func<bool>[] { () => false, () => throw new System.Security.Cryptography.CryptographicException(unchecked((int)0x80090022)) })
        {
            Require((await VaultAccess.CheckHelloAsync(check, null)).State == VaultState.Unverified,
                "A silent provider refusal cannot authorize a reset");
            Require((await VaultAccess.CheckHelloAsync(check, () => Task.FromResult(new VaultKey()))).State == VaultState.Ready,
                "An interactive retry works when silent probes always fail");
            Require((await VaultAccess.CheckHelloAsync(check, () => throw new OperationCanceledException())).State == VaultState.Unverified,
                "Declining a retry does not lose the Vault");
            Require((await VaultAccess.CheckHelloAsync(check, () => throw new VaultKeyLostException("gone"))).State == VaultState.Lost,
                "Interactive confirmation distinguishes a removed key");
        }
        Require(VaultAccess.PromptOwner(0, _ => throw new Exception()) == 0 &&
            VaultAccess.PromptOwner(42, _ => false) == 0 && VaultAccess.PromptOwner(42, _ => true) == 42,
            "A Windows Security prompt never belongs to a hidden HWND");
        var clock = new Clock();
        var session = new SessionBoundary(clock);
        var auth = session.Token;
        session.Invalidate();
        Require(auth.IsCancellationRequested && !session.Token.IsCancellationRequested, "Late Hello, QR and grant results are obsolete");
        bool disabled = false;
        using var request = new CancellationTokenSource();
        Task<VaultKey> Lost()
        {
            request.Cancel();
            throw new VaultKeyLostException("Synthetic lost key");
        }
        try { using var unused = await VaultAccess.UnlockAsync(Lost, _ => { disabled = true; return Task.CompletedTask; }, request.Token); }
        catch (VaultKeyLostException) { Require(request.IsCancellationRequested, "Loss raced the lock"); }
        using var late = new VaultKey();
        late.Bytes[0] = 1;
        try { await VaultAccess.UnlockAsync(() => Task.FromResult(late), _ => throw new Exception("False loss"), auth); }
        catch (OperationCanceledException) { Require(late.Bytes[0] == 0, "Expired credentials are wiped"); }
        Require(disabled, "A session lock must not suppress a confirmed key loss");
        session.Unlock();
        session.Generated = "first";
        clock.Seconds = 59;
        Require(session.UseVault() && session.Generated == "first", "Intentional activity retains selection");
        for (int i = 1; i < 6; i++)
        {
            clock.Seconds = 59 * i;
            Require(session.UseVault(), "Idle renewal");
        }
        clock.Seconds = 300;
        Require(!session.UseVault(), "Absolute expiry wins");
        session.Invalidate();
        session.Unlock();
        clock.Seconds += 60;
        Require(!session.UseVault() && session.Generated == null, "Ordinary browsing never renews the Vault");
        int listeners = 0;
        var observer = new Observer(() => listeners++, () => listeners--);
        observer.Start();
        observer.Stop();
        try { throw new InvalidOperationException(); }
        catch (InvalidOperationException) { observer.Start(); observer.Start(); }
        Require(listeners == 1, "Exactly one lock observer after apply failure");
        observer.Stop();
        observer.Stop();
        Require(listeners == 0, "Shutdown is idempotent");

        using var key = VaultKey.Take(Enumerable.Repeat((byte)1, 32).ToArray());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = Task.Run(() => key.Use(bytes =>
        {
            entered.SetResult();
            finish.Task.GetAwaiter().GetResult();
            return bytes[0];
        }));
        await entered.Task;
        key.Dispose();
        try { key.Use(bytes => bytes[0]); throw new Exception("Disposed key used"); }
        catch (OperationCanceledException) { Require(key.Bytes[0] == 1, "Native lease is still valid"); }
        finish.SetResult();
        Require(await work == 1 && key.Bytes.All(b => b == 0), "Last lease wipes the key");
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        using var obsolete = new VaultKey();
        try { await Core.VaultAsync("rescue", "stale", obsolete, stop.Token); throw new Exception("Stale rescue executed"); }
        catch (OperationCanceledException) { Require(stop.IsCancellationRequested, "Cancelled before using the vault key"); }
        try { await Core.CallAsync(new { op = "generate" }, stop.Token); throw new Exception("Queued generation executed"); }
        catch (OperationCanceledException) { Require(stop.IsCancellationRequested, "Stale work refused before native dispatch"); }
    }
}

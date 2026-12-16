using System;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// The Sensitive Vault as the shell knows it after opening the history.
internal enum VaultState
{
    // The history has no vault binding and this device has no vault key: setting one up deletes nothing.
    NotSetUp,
    Ready,
    Unverified,
    RestartRequired,
    // The history is bound to a vault whose private key this device does not have (a missing or
    // different key copy, or a removed Windows Hello key). Its entries cannot be read; new
    // possible secrets stay masked in history. Only an explicit, counted reset replaces it.
    Lost
}

// The private key of the vault is gone for good (for example its Windows Hello key was removed),
// as opposed to a cancelled prompt or a provider that is temporarily unavailable.
internal sealed class VaultKeyLostException(string message, Exception? inner = null) : Exception(message, inner);

internal static class VaultAccess
{
    internal static nint PromptOwner(nint handle, Func<nint, bool> visible) =>
        handle != 0 && visible(handle) ? handle : 0;

    // Silent Passport checks are advisory. Only an interactive open can establish
    // that the provider key is actually gone.
    internal static async Task<(VaultState State, string? Reason)> CheckHelloAsync(Func<bool> exists,
        Func<Task<VaultKey>>? retry)
    {
        string reason = "Windows Hello could not confirm the saved key silently.";
        try { if (exists()) return (VaultState.Ready, null); }
        catch (Exception ex) { reason = "The Windows Hello check failed. " + ex.Message; }
        if (retry == null) return (VaultState.Unverified, reason);
        try
        {
            using var key = await retry();
            return (VaultState.Ready, null);
        }
        catch (VaultKeyLostException ex) { return (VaultState.Lost, ex.Message); }
        catch (OperationCanceledException) { return (VaultState.Unverified, "The Windows Hello check was cancelled."); }
        catch (Exception ex) { return (VaultState.Unverified, "The Windows Hello check failed. " + ex.Message); }
    }

    internal static async Task<VaultKey> UnlockAsync(Func<Task<VaultKey>> prompt,
        Func<string, Task> lost, CancellationToken token)
    {
        VaultKey key;
        try { key = await prompt(); }
        catch (VaultKeyLostException ex)
        {
            // The session owns the prompt result, never the device-wide key state.
            await lost(ex.Message);
            throw;
        }
        if (!token.IsCancellationRequested) return key;
        key.Dispose();
        throw new OperationCanceledException(token);
    }
}

// The vault changed between the user's consent and the commit: entries were added or expired.
internal sealed class VaultChangedException(long entries)
    : Exception($"The Sensitive Vault changed while you confirmed: it now holds {entries} {(entries == 1 ? "entry" : "entries")}. Nothing was reset; try again.")
{
    internal long Entries { get; } = entries;
}

// This failure requires a binding read on restart. A pre-commit staging
// failure, by contrast, must leave the existing vault usable.
internal sealed class VaultCommitUncertainException(Exception inner)
    : System.IO.IOException("The vault key change may be incomplete. Restart Draupnir to check the saved generations. " + inner.Message, inner);

// What a setup or reset would replace. Destructive: an existing binding or any entry is lost.
internal sealed record VaultPlan(VaultState State, long Entries)
{
    internal bool Destructive => State != VaultState.NotSetUp || Entries > 0;
}

// The steps a vault setup or reset takes outside this class, so the order can be tested.
internal interface IVaultSetup
{
    // vaultSummary: the number of entries, without any key.
    Task<long> CountAsync();
    // Ask the user. Only called for a destructive plan, and must name plan.Entries.
    bool Confirm(VaultPlan plan);
    Task<(VaultKey Private, byte[] Public)> KeypairAsync();
    // Protect the new private key behind Windows Hello or the Windows password; authenticates the user.
    Task<WrappedKey> WrapAsync(VaultKey key);
    // With nothing else reaching the core in between (no deposits): check that the vault still
    // holds expectedEntries, then delete the vault and bind the new key. Throws
    // VaultChangedException when the count differs and CoreException when the core refuses; in
    // both cases nothing changed.
    Task CommitAsync(long expectedEntries, byte[] publicKey, VaultKey key);
    // Remove a Windows Hello key that no key file uses any more. Reports its own failures.
    void DeleteProviderKey(Guid id);
}

// Set up or reset the Sensitive Vault (AR-W1, AR-W11). One at a time. A reset of an existing
// binding or of a vault with entries needs consent that names the entries lost; the count is
// checked again at the commit, under the core's gate so nothing is deposited in between. The new
// key file is staged before the core changes anything and becomes current only after the core
// acknowledged; a crash in between is settled at the next start by the database binding
// (KeyStore.SelectAsync). The old Windows Hello key goes only after the new one is current.
internal sealed class VaultTransition(KeyStore store)
{
    private bool running;
    internal Exception? BackupFailure { get; private set; }

    // The new keys, or null when the user declined.
    internal async Task<Keys?> RunAsync(Keys current, VaultState state, IVaultSetup setup)
    {
        if (running) throw new InvalidOperationException("A Sensitive Vault change is already running. Finish that one first.");
        if (state is VaultState.RestartRequired or VaultState.Unverified)
            throw new InvalidOperationException("Verify the current key before changing the Sensitive Vault.");
        running = true;
        BackupFailure = null;
        try
        {
            long entries = await setup.CountAsync();
            var plan = new VaultPlan(state, entries);
            if (plan.Destructive && !setup.Confirm(plan)) return null;
            var (secret, publicKey) = await setup.KeypairAsync();
            using (secret)
            {
                var wrapped = await setup.WrapAsync(secret);
                Keys next;
                string staged;
                try { (next, staged) = store.Stage(current with { PublicKey = publicKey, Vault = wrapped }); }
                catch
                {
                    if (wrapped.HelloId is Guid unused) setup.DeleteProviderKey(unused);
                    throw;
                }
                try { await setup.CommitAsync(entries, publicKey, secret); }
                catch (Exception ex) when (ex is CoreException or VaultChangedException or OperationCanceledException)
                {
                    // The core changed nothing: the staged key file and its new Windows Hello key never applied.
                    try { KeyStore.Discard(staged); }
                    catch (Exception cleanup)
                    {
                        throw new AggregateException("Vault change refused. Its unused staged file could not be removed.", ex, cleanup);
                    }
                    finally { if (wrapped.HelloId is Guid unused) setup.DeleteProviderKey(unused); }
                    throw;
                }
                catch (Exception ex) { throw new VaultCommitUncertainException(ex); }
                try { store.Promote(staged, next); }
                catch (Exception ex) { throw new VaultCommitUncertainException(ex); }
                // The core and the verified primary now agree. A redundant
                // copy failing must not leave the app using the previous keys.
                try { store.Backup(next); }
                catch (Exception ex) { BackupFailure = ex; }
                if (current.Vault?.HelloId is Guid old) setup.DeleteProviderKey(old);
                return next;
            }
        }
        finally { running = false; }
    }
}

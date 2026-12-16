using System;
using System.Threading.Tasks;

namespace Draupnir;

// How a copy of the keys fits the history database, from the core's read-only
// vaultBinding and checkVaultEnrollment: the core opens the database with the history key and compares the vault
// binding without changing anything, so every key copy can be tried before one is chosen.
internal static class HistoryCheck
{
    internal static Func<Keys, Task<KeyFit>> For(string database) => keys => FitAsync(database, keys);

    internal static async Task<KeyFit> FitAsync(string database, Keys keys)
    {
        string binding;
        try { binding = (await Core.CallAsync(new { op = "vaultBinding", db = database, key = keys.Key })).Text("binding"); }
        catch (CoreException ex) when (ex.Code == CoreCode.Unauthorized) { return KeyFit.WrongHistory; }
        if (binding == "none") return keys.PublicKey == null ? KeyFit.Fits : KeyFit.Unbound;
        if (binding is not ("classical" or "hybrid")) throw new CoreException(CoreCode.Error, "Unknown vault binding.");
        if (keys.PublicKey == null) return KeyFit.VaultMissing;
        try
        {
            await Core.CallAsync(new { op = "checkVaultEnrollment", db = database, key = keys.Key, publicKey = keys.PublicKey });
            return KeyFit.Fits;
        }
        catch (CoreException ex) when (ex.Code == CoreCode.VaultUnavailable) { return KeyFit.VaultMismatch; }
    }
}

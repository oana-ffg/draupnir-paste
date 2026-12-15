using System;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace Draupnir;

// How a copy of the keys fits the history database, from the core's read-only
// checkVaultEnrollment: it opens the database with the history key and compares the vault
// binding without changing anything, so every key copy can be tried before one is chosen.
internal static class HistoryCheck
{
    internal static Func<Keys, Task<KeyFit>> For(string database) => keys => FitAsync(database, keys);

    internal static async Task<KeyFit> FitAsync(string database, Keys keys)
    {
        // A fresh random public key the database cannot be bound to: refused exactly when the
        // database has a vault binding.
        bool bound;
        try
        {
            await Core.CallAsync(new { op = "checkVaultEnrollment", db = database, key = keys.Key, publicKey = RandomNumberGenerator.GetBytes(32) });
            bound = false;
        }
        catch (CoreException ex) when (ex.Code == CoreCode.Unauthorized) { return KeyFit.WrongHistory; }
        catch (CoreException ex) when (ex.Code == CoreCode.VaultUnavailable) { bound = true; }
        if (keys.PublicKey == null) return bound ? KeyFit.VaultMissing : KeyFit.Fits;
        if (!bound) return KeyFit.Unbound;
        try
        {
            await Core.CallAsync(new { op = "checkVaultEnrollment", db = database, key = keys.Key, publicKey = keys.PublicKey });
            return KeyFit.Fits;
        }
        catch (CoreException ex) when (ex.Code == CoreCode.VaultUnavailable) { return KeyFit.VaultMismatch; }
    }
}

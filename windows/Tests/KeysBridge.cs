using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using static Draupnir.Bridge.Checks;

namespace Draupnir.Bridge;

// AR-W1 and AR-W10 against the core: how each copy of the keys fits a real database
// (HistoryCheck, read-only), before and after the database is bound to a vault key.
internal static class KeysBridge
{
    private static WrappedKey Hello() => new([], [], RandomNumberGenerator.GetBytes(256), [], Guid.NewGuid());

    internal static async Task RunAsync(string folder)
    {
        string db = Path.Combine(folder, "keys.sqlite");
        var history = new Keys(RandomNumberGenerator.GetBytes(32), null, null) { Generation = 1 };
        await Core.CallAsync(new { op = "open", db, blobs = folder, device = "Synthetic", key = history.Key });

        var (secret, publicKey) = await Core.KeypairAsync();
        using (secret) Require(secret.Bytes.Any(value => value != 0) && publicKey.Length == 32, "Core key pair through the pinned parser");
        var vault = history with { PublicKey = publicKey, Vault = Hello(), Generation = 2 };
        var other = history with { PublicKey = RandomNumberGenerator.GetBytes(32), Vault = Hello(), Generation = 3 };
        var stranger = new Keys(RandomNumberGenerator.GetBytes(32), null, null);

        Require(await HistoryCheck.FitAsync(db, history) == KeyFit.Fits, "Unbound history fits its history key");
        Require(await HistoryCheck.FitAsync(db, vault) == KeyFit.Unbound, "Vault keys the history is not bound to yet");
        Require(await HistoryCheck.FitAsync(db, stranger) == KeyFit.WrongHistory, "Another history key");

        await Core.CallAsync(new { op = "vaultReset", publicKey });
        Require(await HistoryCheck.FitAsync(db, vault) == KeyFit.Fits, "The bound vault key fits");
        Require(await HistoryCheck.FitAsync(db, history) == KeyFit.VaultMissing, "A bound history with no vault key is not first-time setup");
        Require(await HistoryCheck.FitAsync(db, other) == KeyFit.VaultMismatch, "A different vault key");
        Require(await HistoryCheck.FitAsync(db, stranger) == KeyFit.WrongHistory, "Another history key, bound");

        // A newer generation whose reset never reached the core loses to the bound one, and an
        // older backup without a vault never replaces it.
        string profile = Directory.CreateDirectory(Path.Combine(folder, "profile")).FullName;
        var protector = new PlainProtector();
        var file = new DurableFile(Path.Combine(profile, "keys.dat"), protector);
        foreach (var (keys, suffix) in new[] { (history, "bak"), (vault, "new"), (other, "staged-3-synthetic") })
            file.WriteNew(KeyStore.Serialize(keys), suffix);
        var store = new KeyStore(file.Current, protector, [], _ => throw new InvalidDataException("No legacy copies."));
        var selection = await store.SelectAsync(HistoryCheck.For(db));
        Require(selection.Fit == KeyFit.Fits && KeyStore.Same(selection.Keys!, vault), "The binding chooses the key copy");
        Require(selection.Superseded.Single().Vault!.HelloId == other.Vault!.HelloId, "The unapplied reset is superseded");
    }

    // DPAPI is Windows-only; the bridge checks the core, not the encryption.
    private sealed class PlainProtector : IDataProtector
    {
        public byte[] Protect(byte[] data) => [.. data];
        public byte[] Unprotect(byte[] data) => [.. data];
    }
}

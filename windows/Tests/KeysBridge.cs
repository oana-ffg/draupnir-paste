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

    private sealed class Setup(Action commit) : IVaultSetup
    {
        internal readonly WrappedKey Created = Hello();
        internal Guid? Deleted;
        public Task<long> CountAsync() => Task.FromResult(0L);
        public bool Confirm(VaultPlan plan) => true;
        public Task<(VaultKey Private, byte[] Public)> KeypairAsync() => Core.KeypairAsync();
        public Task<WrappedKey> WrapAsync(VaultKey key) => Task.FromResult(Created);
        public Task CommitAsync(long expectedEntries, byte[] publicKey, VaultKey key)
        {
            commit();
            return Task.CompletedTask;
        }
        public void DeleteProviderKey(Guid id) => Deleted = id;
    }

    internal static async Task RunAsync(string folder)
    {
        string db = Path.Combine(folder, "keys.sqlite");
        var history = new Keys(RandomNumberGenerator.GetBytes(32), null, null) { Generation = 1 };
        await Core.CallAsync(new { op = "open", db, blobs = folder, device = "Synthetic", key = history.Key });

        var (secret, publicKey) = await Core.KeypairAsync();
        using var lease = secret;
        Require(secret.Bytes.Any(value => value != 0) && publicKey.Length == 32, "Core key pair through the pinned parser");
        var vault = history with { PublicKey = publicKey, Vault = Hello(), Generation = 2 };
        var other = history with { PublicKey = RandomNumberGenerator.GetBytes(32), Vault = Hello(), Generation = 3 };
        var stranger = new Keys(RandomNumberGenerator.GetBytes(32), null, null);

        Require(await HistoryCheck.FitAsync(db, history) == KeyFit.Fits, "Unbound history fits its history key");
        Require(await HistoryCheck.FitAsync(db, vault) == KeyFit.Unbound, "Vault keys the history is not bound to yet");
        Require(await HistoryCheck.FitAsync(db, stranger) == KeyFit.WrongHistory, "Another history key");

        await Core.ResetVaultAsync(0, secret);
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
        var password = new WrappedKey(new byte[16], new byte[12], new byte[32], new byte[16]);
        var protectedKeys = vault with { Vault = password };
        Require(!KeyStore.Same(protectedKeys, protectedKeys with { Vault = password with { Tag = RandomNumberGenerator.GetBytes(16) } }),
            "Distinct wrapping tags cannot be discarded as identical keys");
        var bad = vault with { Vault = password with { Nonce = null! } };
        Require(KeyStore.Parse(KeyStore.Serialize(bad)).VaultDamaged, "Damaged wrap loses no history key");
        byte[] malformed = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { history.Key, PublicKey = "%", Vault = 1 });
        Require(KeyStore.Parse(malformed).VaultDamaged, "An invalid Vault field cannot destroy a history key");
        var store = new KeyStore(file.Current, protector, []);
        var selection = await store.SelectAsync(HistoryCheck.For(db));
        Require(selection.Fit == KeyFit.Fits && KeyStore.Same(selection.Keys!, vault), "The binding chooses the key copy");
        Require(selection.Superseded.Single().Vault!.HelloId == other.Vault!.HelloId, "The unapplied reset is superseded");
        var unbound = await store.SelectAsync(keys => Task.FromResult(keys.Vault == null ? KeyFit.Fits : KeyFit.Unbound));
        Require(unbound.Source == file.Backup, "Uncommitted setup never binds on its own after cancellation");
        Require(unbound.Superseded.SingleOrDefault()?.Vault?.HelloId == other.Vault!.HelloId,
            "An interrupted first enrollment retires only its proven unused staged provider");
        file.WriteNew(KeyStore.Serialize(other with { Vault = Hello(), Generation = 4 }), "newer-backup");
        var restored = await store.SelectAsync(HistoryCheck.For(db));
        Require(restored.Superseded.Count == 1, "A restored older database must not retire an ordinary newer backup provider");
        var interrupted = new ProfileStore(Directory.CreateDirectory(Path.Combine(folder, "interrupted")).FullName, protector);
        var stage = interrupted.Keys.Stage(vault);
        var only = await interrupted.Keys.SelectAsync(_ => Task.FromResult(KeyFit.Unbound));
        Require(only.Keys is { Vault: null, PublicKey: null } && only.Source == stage.Staged, "An uncommitted key alone can recover history but never enroll a Vault");
        var parked = interrupted.Keys.Commit(only);
        Require(parked.Count == 1 && File.Exists(parked.Single()), "An unbound key survives for recovery");
        var legacy = new ProfileStore(Directory.CreateDirectory(Path.Combine(folder, "legacy")).FullName, protector);
        File.WriteAllBytes(Path.Combine(legacy.Root, "profile.dat"), System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { history.Key, PublicKey = "%", Vault = false, Settings = new Preferences() }));
        Require(legacy.MigrateLegacy() && (await legacy.Keys.SelectAsync(null)).Keys!.Key.SequenceEqual(history.Key),
            "Malformed optional legacy wrapper preserves independently readable history");
        Require(legacy.Keys.Scan().Intact.Single(c => c.Path.EndsWith(".migrated", StringComparison.Ordinal)).VaultDamaged,
            "Malformed optional legacy wrapper stays marked as damaged in the candidate scan");
        var refused = new ProfileStore(Directory.CreateDirectory(Path.Combine(folder, "discard")).FullName, protector);
        var original = refused.Keys.Create(vault);
        var setup = new Setup(() =>
        {
            string pending = Directory.GetFiles(refused.Root, "keys.dat.staged-*").Single();
            File.Move(pending, pending + ".saved");
            Directory.CreateDirectory(pending);
            throw new CoreException(CoreCode.Refused, "Synthetic refusal.");
        });
        try { await new VaultTransition(refused.Keys).RunAsync(original, VaultState.Ready, setup); throw new Exception("Reset accepted"); }
        catch (AggregateException ex)
        {
            Require(ex.InnerExceptions[0] is CoreException && setup.Deleted == setup.Created.HelloId,
                "Failed discard preserves the original error and retires the unused provider");
        }
        var flaky = new PlainProtector();
        var partial = new ProfileStore(Directory.CreateDirectory(Path.Combine(folder, "partial")).FullName, flaky);
        var prior = partial.Keys.Create(vault);
        var success = new Setup(() => flaky.FailBackup = true);
        var transition = new VaultTransition(partial.Keys);
        var applied = await transition.RunAsync(prior, VaultState.Ready, success);
        Require(transition.BackupFailure is IOException && applied?.Vault?.HelloId == success.Created.HelloId && success.Deleted == prior.Vault!.HelloId &&
            KeyStore.Same(applied!, partial.Keys.Scan().Intact.Single(c => c.Path == partial.Keys.Path).Keys),
            "An acknowledged reset with verified current keys survives failure to write its backup");
        var upgrade = new ProfileStore(Directory.CreateDirectory(Path.Combine(folder, "upgrade")).FullName, protector);
        File.WriteAllBytes(Path.Combine(upgrade.Root, "profile.dat"), System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { vault.Key, vault.PublicKey, vault.Vault, Settings = new Preferences() }));
        File.WriteAllBytes(upgrade.Keys.Path + ".tmp-" + Guid.NewGuid().ToString("N"), []);
        Require(upgrade.MigrateLegacy() && !upgrade.MigrateLegacy(), "A truncated write must not block an intact legacy profile");
        var recovered = await upgrade.Keys.SelectAsync(HistoryCheck.For(db));
        Require(recovered.Fit == KeyFit.Fits && recovered.Keys?.Vault?.HelloId == vault.Vault!.HelloId &&
            File.Exists(upgrade.Keys.Path + ".bak") && File.Exists(Path.Combine(upgrade.Root, "profile.dat.migrated")) &&
            Directory.GetFiles(upgrade.Root, "keys.dat.kept-damaged-*").Length == 1, "Recover two verified copies and quarantine the truncation");
        Require(recovered.Damaged.Count == 0, "A quarantined migration remnant must not restart the same incident every launch");
        var restore = new ProfileStore(Directory.CreateDirectory(Path.Combine(folder, "restore")).FullName, protector);
        File.WriteAllBytes(restore.Keys.Path, KeyStore.Serialize(bad));
        var impaired = await restore.Keys.SelectAsync(HistoryCheck.For(db));
        Require(impaired.VaultDamaged && impaired.Fit == KeyFit.VaultMissing, "Initially the wrapper is unreadable");
        restore.Keys.Commit(impaired);
        File.WriteAllBytes(restore.Keys.Path + ".kept-unused-synthetic", KeyStore.Serialize(vault));
        var repaired = await restore.Keys.SelectAsync(HistoryCheck.For(db));
        Require(!repaired.VaultDamaged && repaired.Fit == KeyFit.Fits && KeyStore.Same(repaired.Keys!, vault),
            "A repaired wrapper still wins against a prior damaged assessment");
        restore.Keys.Commit(repaired);
        Require((await restore.Keys.SelectAsync(HistoryCheck.For(db))).Source == restore.Keys.Path,
            "The restored bound generation becomes current after a restart");
        await Core.CallAsync(new { op = "generate" });
        await Core.CallAsync(new { op = "vaultDisable" });
        Require(await FailureCode(() => Core.CallAsync(new { op = "generate" })) == CoreCode.VaultUnavailable &&
            (await Core.CallAsync(new { op = "vaultSummary" })).Number("count") == 1 &&
            await HistoryCheck.FitAsync(db, vault) == KeyFit.Fits, "Key loss blocks further deposits without erasing entries or binding");
    }

    // DPAPI is Windows-only; the bridge checks the core, not the encryption.
    private sealed class PlainProtector : IDataProtector
    {
        internal bool FailBackup;
        public byte[] Protect(byte[] data) => FailBackup ? throw new IOException("Synthetic backup fault") : [.. data];
        public byte[] Unprotect(byte[] data) => [.. data];
    }
}

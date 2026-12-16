using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

// Stands in for DPAPI: a tagged envelope whose damage is detected like a failed decryption.
internal sealed class FakeProtector : IDataProtector
{
    private static readonly byte[] Tag = "SYNTHETIC-DPAPI:"u8.ToArray();

    public byte[] Protect(byte[] data) => [.. Tag, .. data.Select(value => (byte)(value ^ 0x5A))];

    public byte[] Unprotect(byte[] data)
    {
        if (data.Length < Tag.Length || !data.AsSpan(0, Tag.Length).SequenceEqual(Tag)) throw new CryptographicException("Damaged.");
        return data.Skip(Tag.Length).Select(value => (byte)(value ^ 0x5A)).ToArray();
    }
}

// Synthetic key material only: random bytes in the shapes keys.dat accepts.
internal static class Fixtures
{
    internal static WrappedKey Hello() => new([], [], RandomNumberGenerator.GetBytes(256), [], Guid.NewGuid());
    internal static WrappedKey Password() => new(RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(12),
        RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(16));
    internal static Keys HistoryOnly() => new(RandomNumberGenerator.GetBytes(32), null, null);
    internal static Keys WithVault(Keys keys) => keys with { PublicKey = RandomNumberGenerator.GetBytes(32), Vault = Hello() };

    // A stand-in for the core's read-only check: the database opens with history and is bound to
    // bound (null: no vault binding).
    internal static Func<Keys, Task<KeyFit>> Database(byte[] history, byte[]? bound) => keys => Task.FromResult(
        !keys.Key.AsSpan().SequenceEqual(history) ? KeyFit.WrongHistory
        : keys.PublicKey == null ? bound == null ? KeyFit.Fits : KeyFit.VaultMissing
        : bound == null ? KeyFit.Unbound
        : keys.PublicKey.AsSpan().SequenceEqual(bound) ? KeyFit.Fits : KeyFit.VaultMismatch);

    // Each test works in a temporary folder of its own, removed afterwards.
    internal static void InFolder(string prefix, Action<string> test)
    {
        string root = Directory.CreateTempSubdirectory(prefix).FullName;
        try { test(root); }
        finally { Directory.Delete(root, recursive: true); }
    }

    internal static async Task InFolderAsync(string prefix, Func<string, Task> test)
    {
        string root = Directory.CreateTempSubdirectory(prefix).FullName;
        try { await test(root).Bounded(prefix); }
        finally { Directory.Delete(root, recursive: true); }
    }

    // Every file in a folder with its bytes, to prove that reading changed nothing.
    internal static Dictionary<string, byte[]> Snapshot(string root) =>
        Directory.EnumerateFiles(root).ToDictionary(file => Path.GetFileName(file), File.ReadAllBytes);

    internal static bool Unchanged(Dictionary<string, byte[]> before, string root)
    {
        var after = Snapshot(root);
        return before.Count == after.Count && before.All(file => after.TryGetValue(file.Key, out var bytes) && bytes.SequenceEqual(file.Value));
    }
}

internal static class ProfileStoreTests
{
    internal static async Task RunAsync()
    {
        var protector = new FakeProtector();
        await Fixtures.InFolderAsync("Draupnir-Keys-", root => Generations(root, protector));
        await Fixtures.InFolderAsync("Draupnir-Rename-", root => InterruptedTransition(root, protector));
        await Fixtures.InFolderAsync("Draupnir-Pending-", root => PendingNeverOverwritten(root, protector));
        await Fixtures.InFolderAsync("Draupnir-Crash-", root => FirstSaveCrash(root, protector));
        await Fixtures.InFolderAsync("Draupnir-Shapes-", root => Shapes(root, protector));
        Fixtures.InFolder("Draupnir-Settings-", root => Settings(root, protector));
        await Fixtures.InFolderAsync("Draupnir-Legacy-", root => Migration(root, protector));
        Fixtures.InFolder("Draupnir-Aside-", root => MoveAside(root, protector));
    }

    private static async Task Generations(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        string current = Path.Combine(root, "keys.dat");
        var none = await store.Keys.SelectAsync(null);
        Check(none.Keys == null && !none.Unopenable && none.Damaged.Count == 0, "a new profile has no keys");

        var first = store.Keys.Create(Fixtures.HistoryOnly());
        Check(first.Generation == 1 && File.Exists(current) && File.Exists(current + ".bak"), "the first keys are written twice (AR-W10)");
        var selected = await store.Keys.SelectAsync(Fixtures.Database(first.Key, null));
        Check(selected.Source == current && selected.Fit == KeyFit.Fits && KeyStore.Same(selected.Keys!, first), "the current copy is chosen");
        Check(store.Keys.Commit(selected).Count == 0, "committing what is already current changes nothing");

        // A damaged current copy: the backup of the same generation takes over, the damaged copy is set aside.
        File.WriteAllBytes(current, new byte[File.ReadAllBytes(current).Length]);
        var before = Fixtures.Snapshot(root);
        var recovered = await store.Keys.SelectAsync(Fixtures.Database(first.Key, null));
        Check(Fixtures.Unchanged(before, root), "choosing a copy changes nothing on disk");
        Check(recovered.Source == current + ".bak" && recovered.Damaged.SequenceEqual(["keys.dat"]) && KeyStore.Same(recovered.Keys!, first),
            "the backup holds the current generation");
        var kept = store.Keys.Commit(recovered);
        Check(kept.Count == 1 && Path.GetFileName(kept[0]).StartsWith("keys.dat.kept-damaged-", StringComparison.Ordinal), "the damaged copy is kept aside");
        Check((await store.Keys.SelectAsync(Fixtures.Database(first.Key, null))).Source == current, "the current copy is repaired");

        // Every readable copy has another history key: nothing is invented.
        var stranger = await store.Keys.SelectAsync(Fixtures.Database(RandomNumberGenerator.GetBytes(32), null));
        Check(stranger.Keys == null && stranger.Unopenable, "keys that do not open the history are never used");
    }

    // AR-W10 and AR-W1: a vault setup staged gen 2 and the core bound it, then the app stopped
    // between the two renames that make it current. The backup still held gen 1 without a vault.
    private static async Task InterruptedTransition(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        string current = Path.Combine(root, "keys.dat");
        var first = store.Keys.Create(Fixtures.HistoryOnly());
        var (next, staged) = store.Keys.Stage(Fixtures.WithVault(first));
        Check(next.Generation == 2 && File.Exists(staged), "a transition stages a newer generation");
        File.Move(current, current + ".bak", overwrite: true);

        // Bound to the staged key: the staged copy wins over the older backup without a vault.
        var bound = await store.Keys.SelectAsync(Fixtures.Database(first.Key, next.PublicKey));
        Check(bound.Source == staged && bound.Fit == KeyFit.Fits && bound.Keys!.Vault != null, "the database binding picks the staged generation");
        store.Keys.Commit(bound);
        var after = await store.Keys.SelectAsync(Fixtures.Database(first.Key, next.PublicKey));
        Check(after.Source == current && KeyStore.Same(after.Keys!, next) && !File.Exists(staged), "the staged generation became current");
        File.WriteAllText(current, "damaged");
        var fallback = await store.Keys.SelectAsync(Fixtures.Database(first.Key, next.PublicKey));
        Check(fallback.Source == current + ".bak" && fallback.Keys!.Vault != null, "the backup is a second copy of the current generation");

        // Not bound to the staged key: the reset never reached the core, so the older keys stay and
        // the staged copy is set aside rather than used.
        await Fixtures.InFolderAsync("Draupnir-Unbound-", async other =>
        {
            var second = new ProfileStore(other, protector);
            var old = second.Keys.Create(Fixtures.WithVault(Fixtures.HistoryOnly()));
            var (unused, path) = second.Keys.Stage(Fixtures.WithVault(old));
            var choice = await second.Keys.SelectAsync(Fixtures.Database(old.Key, old.PublicKey));
            Check(KeyStore.Same(choice.Keys!, old) && choice.Superseded.Single().Vault!.HelloId == unused.Vault!.HelloId,
                "an uncommitted reset is superseded by the bound generation");
            var kept = second.Keys.Commit(choice);
            Check(!File.Exists(path) && kept.Single().Contains(".kept-unused-", StringComparison.Ordinal), "the staged copy is kept aside, not deleted");
            var again = await second.Keys.SelectAsync(Fixtures.Database(old.Key, old.PublicKey));
            Check(again.Superseded.Count == 0 && again.Source == second.Keys.Path, "a copy set aside is settled: the next start finds nothing to clean up");
        });
    }

    // AR-W10: an unfinished write (.new, as earlier versions wrote it) is never overwritten by a
    // repair, even when another copy is chosen.
    private static async Task PendingNeverOverwritten(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        string current = Path.Combine(root, "keys.dat");
        var history = Fixtures.HistoryOnly();
        var bound = Fixtures.WithVault(history);
        var other = Fixtures.WithVault(history);
        File.WriteAllBytes(current + ".bak", protector.Protect(JsonSerializer.SerializeToUtf8Bytes(bound)));
        File.WriteAllBytes(current + ".new", protector.Protect(JsonSerializer.SerializeToUtf8Bytes(other)));
        byte[] pending = File.ReadAllBytes(current + ".new");
        var choice = await store.Keys.SelectAsync(Fixtures.Database(history.Key, bound.PublicKey));
        Check(choice.Source == current + ".bak", "the copy that fits the database is chosen");
        var kept = store.Keys.Commit(choice);
        Check(kept.Count == 1 && File.ReadAllBytes(kept[0]).SequenceEqual(pending), "the pending copy is set aside byte for byte");
        Check(KeyStore.Same((await store.Keys.SelectAsync(Fixtures.Database(history.Key, bound.PublicKey))).Keys!, bound), "the repair wrote the chosen keys");

        // Only the pending copy is readable: it is used, and the repair goes through a temporary name of its own.
        File.WriteAllText(current, "damaged");
        File.WriteAllText(current + ".bak", "damaged");
        File.WriteAllBytes(current + ".new", pending);
        var only = await store.Keys.SelectAsync(Fixtures.Database(history.Key, other.PublicKey));
        Check(only.Source == current + ".new", "a pending copy is a candidate");
        store.Keys.Commit(only);
        Check(!File.Exists(current + ".new") && KeyStore.Same((await store.Keys.SelectAsync(Fixtures.Database(history.Key, other.PublicKey))).Keys!, other),
            "the pending copy became current");
        Check(Directory.EnumerateFiles(root, "keys.dat.kept-damaged-*").Count() == 2, "both damaged copies are kept aside");
    }

    // A crash while the first keys were written leaves only the temporary copy.
    private static async Task FirstSaveCrash(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        var keys = Fixtures.HistoryOnly() with { Generation = 1 };
        File.WriteAllBytes(Path.Combine(root, "keys.dat.tmp-0123"), protector.Protect(JsonSerializer.SerializeToUtf8Bytes(keys)));
        var choice = await store.Keys.SelectAsync(null);
        Check(choice.Keys != null && KeyStore.Same(choice.Keys, keys), "an unfinished first write is found");
        store.Keys.Commit(choice);
        Check(File.Exists(Path.Combine(root, "keys.dat")) && File.Exists(Path.Combine(root, "keys.dat.bak")) &&
            !File.Exists(Path.Combine(root, "keys.dat.tmp-0123")), "and completed with its backup");
    }

    // Each wrapping method has a fixed shape; a damaged vault part never costs the history key.
    private static async Task Shapes(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        string current = Path.Combine(root, "keys.dat");
        var history = Fixtures.HistoryOnly();
        void Write(object value) => File.WriteAllBytes(current, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(value)));
        foreach (var (wrapped, valid) in new (WrappedKey, bool)[]
        {
            (Fixtures.Hello(), true), (Fixtures.Password(), true), (new([], [], [], [], Guid.NewGuid()), false),
            (Fixtures.Hello() with { HelloId = Guid.Empty }, false), (Fixtures.Password() with { Tag = new byte[15] }, false),
            (Fixtures.Hello() with { Salt = new byte[16] }, false)
        })
        {
            Write(history with { PublicKey = RandomNumberGenerator.GetBytes(32), Vault = wrapped });
            var choice = await store.Keys.SelectAsync(null);
            Check(choice.Keys!.Key.SequenceEqual(history.Key) && (choice.Keys.Vault != null) == valid && choice.VaultDamaged == !valid,
                $"a {(valid ? "valid" : "damaged")} vault wrap is {(valid ? "kept" : "isolated from the history key")}");
        }
        Write(history with { PublicKey = RandomNumberGenerator.GetBytes(32) });
        Check((await store.Keys.SelectAsync(null)).VaultDamaged, "a public key without its wrapped private key is damage");
        Write(new Keys(new byte[31], null, null));
        Check((await store.Keys.SelectAsync(null)).Keys == null, "a short history key is rejected");
    }

    private static void Settings(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        string current = Path.Combine(root, "settings.dat");
        var fresh = store.LoadSettings();
        Check(fresh.State == SettingsState.New && !fresh.Value.Paused, "a new profile starts with defaults");
        const string config = """{"url":"https://relay.example"}""";
        var paired = store.SaveSettings(new Preferences { SyncEnabled = true, SyncConfig = config });
        var later = store.SaveSettings(paired with { SyncEnabled = false, Paused = true, Denylist = ["Synthetic.exe"] });
        Check(later.Generation == paired.Generation + 1, "each save is a new generation");
        var loaded = store.LoadSettings();
        Check(loaded.State == SettingsState.Current && loaded.Value.Denylist.SequenceEqual(["Synthetic.exe"]), "the current settings load");

        // AR-W9: the readable backup is older; it is offered as recovered, never silently used as current.
        File.WriteAllBytes(current, []);
        var recovered = store.LoadSettings();
        Check(recovered.State == SettingsState.Recovered && recovered.Value.SyncEnabled && recovered.Source == "settings.dat.bak",
            "an older backup is a recovery, not the current settings");

        // A newer unfinished write next to a readable older file is also a recovery.
        File.Delete(current);
        File.Move(current + ".bak", current);
        File.WriteAllBytes(current + ".new", protector.Protect(JsonSerializer.SerializeToUtf8Bytes(later with { Generation = 99 })));
        Check(store.LoadSettings() is { State: SettingsState.Recovered, Value.Generation: 99 }, "a newer copy than the file is a recovery");
        Check(store.SaveSettings(store.LoadSettings().Value).Generation == 100 && store.LoadSettings().State == SettingsState.Current,
            "saving after review makes a newer generation current");

        // Readable settings with a nested value that cannot be used: that field is reset and the rest recovered.
        File.WriteAllBytes(current, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(
            new Preferences { SyncConfig = "{not json", SyncEnabled = true, Device = "", Generation = 200 })));
        var invalid = store.LoadSettings();
        Check(invalid.State == SettingsState.Recovered && invalid.Value.SyncConfig == null && !invalid.Value.SyncEnabled &&
            invalid.Value.Device == "Windows" && invalid.Notes.Count == 2, "invalid nested settings are reset and reported");

        // History exists but settings do not: never treated as a new profile.
        foreach (var file in Directory.EnumerateFiles(root, "settings.dat*")) File.Delete(file);
        File.WriteAllText(store.Database, "synthetic");
        Check(store.LoadSettings() is { State: SettingsState.Recovered, Source: null }, "missing settings on an existing profile are a recovery");
    }

    private static async Task Migration(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        Check(!store.MigrateLegacy(), "nothing to migrate");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var legacy = new
        {
            Key = key, PublicKey = RandomNumberGenerator.GetBytes(32), Vault = Fixtures.Hello(),
            Settings = new Preferences { Shortcut = "Ctrl+Shift+F9", Denylist = ["Notes.exe"], PauseFullscreen = true }
        };
        string legacyFile = Path.Combine(root, "profile.dat");
        File.WriteAllBytes(legacyFile, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(legacy)));
        Check(store.MigrateLegacy(), "the legacy profile migrates");
        var migrated = await store.Keys.SelectAsync(null);
        Check(migrated.Keys!.Key.SequenceEqual(key) && migrated.Keys.Generation == 1 && migrated.Keys.Vault != null, "the keys moved to keys.dat");
        var settings = store.LoadSettings().Value;
        Check(settings.Shortcut == "Ctrl+Shift+F9" && settings.PauseFullscreen, "preferences are kept");
        Check(settings.Denylist.Contains("Notes.exe") && settings.Denylist.Contains("KeePassXC.exe"), "password managers are added to the excluded apps");
        Check(!File.Exists(legacyFile) && File.Exists(legacyFile + ".migrated"), "the legacy file is kept aside");
        Check(!store.MigrateLegacy(), "migration runs once");

        // AR-W10: the migrated file stays a candidate, so its vault key is found when keys.dat lost it.
        foreach (var file in Directory.EnumerateFiles(root, "keys.dat*")) File.WriteAllBytes(file,
            protector.Protect(JsonSerializer.SerializeToUtf8Bytes(new Keys(key, null, null) { Generation = 1 })));
        var fromLegacy = await store.Keys.SelectAsync(Fixtures.Database(key, legacy.PublicKey));
        Check(fromLegacy.Source == legacyFile + ".migrated" && fromLegacy.Fit == KeyFit.Fits, "the migrated profile still recovers the vault key");

        // A key file holding another history key is never overwritten.
        File.Move(legacyFile + ".migrated", legacyFile);
        File.WriteAllBytes(legacyFile, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(legacy with { Key = RandomNumberGenerator.GetBytes(32) })));
        Throws<InvalidDataException>(() => store.MigrateLegacy(), "conflicting history keys stop the migration");
        Check(File.Exists(legacyFile), "a refused migration changes nothing");
        Check(new Preferences().Denylist.Contains("Bitwarden.exe") && !new Preferences().PauseFullscreen, "new profiles exclude password managers and capture in fullscreen");
    }

    private static void MoveAside(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        File.WriteAllText(store.Database, "synthetic");
        File.WriteAllText(store.Database + "-wal", "synthetic");
        store.Keys.Create(Fixtures.HistoryOnly());
        Directory.CreateDirectory(store.Images);
        store.SaveSettings(new Preferences());
        Check(store.HasHistory, "history files are found");
        string aside = store.MoveAside(new DateTime(2026, 3, 4, 5, 6, 7), path => Directory.CreateDirectory(path));
        Check(Path.GetFileName(aside).StartsWith("unreadable-20260304-050607-", StringComparison.Ordinal), "the folder is dated");
        Check(!store.HasHistory && store.Keys.Scan().Intact.Count == 0 && !Directory.Exists(store.Images), "history, keys and images moved");
        Check(File.Exists(Path.Combine(aside, "history.sqlite-wal")) && Directory.Exists(Path.Combine(aside, "images")), "nothing is deleted");
        Check(store.LoadSettings().State == SettingsState.Recovered && File.Exists(Path.Combine(aside, "settings.dat")), "settings parked");
    }
}

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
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

internal static class ProfileStoreTests
{
    internal static void Run()
    {
        var protector = new FakeProtector();
        InFolder("Draupnir-Profile-", root => Durability(root, protector));
        InFolder("Draupnir-Legacy-", root => Migration(root, protector));
        InFolder("Draupnir-Aside-", root => MoveAside(root, protector));
    }

    // Each test works in a temporary folder of its own, removed afterwards.
    private static void InFolder(string prefix, Action<string> test)
    {
        string root = Directory.CreateTempSubdirectory(prefix).FullName;
        try { test(root); }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static void Durability(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        string keysFile = Path.Combine(root, "keys.dat");

        var empty = store.LoadKeys();
        Check(empty.Value == null && empty.Damaged.Count == 0, "a new profile has no keys");

        var first = new Keys(RandomNumberGenerator.GetBytes(32), null, null);
        store.SaveKeys(first);
        Check(store.LoadKeys() is { Source: ProfileSource.Primary } loaded && loaded.Value!.Key.SequenceEqual(first.Key), "keys read back");
        var second = first with { PublicKey = RandomNumberGenerator.GetBytes(32), Vault = new([1], [2], [3], [4], Guid.NewGuid()) };
        store.SaveKeys(second);
        Check(File.Exists(keysFile + ".bak"), "a second write keeps the first as backup");

        // A zero-filled key file (a crash during a non-durable write) falls back to the backup and is repaired.
        File.WriteAllBytes(keysFile, new byte[File.ReadAllBytes(keysFile).Length]);
        var recovered = store.LoadKeys();
        Check(recovered.Source == ProfileSource.Backup && recovered.Damaged.SequenceEqual(["keys.dat"]), "recovery from the backup");
        Check(recovered.Value!.Key.SequenceEqual(first.Key) && recovered.Value.PublicKey == null, "the backup holds the previous keys");
        Check(store.LoadKeys().Source == ProfileSource.Primary, "the damaged file is repaired");

        // A finished write that was not yet renamed is used when the main file is unreadable.
        store.SaveKeys(second);
        File.Copy(keysFile, keysFile + ".new");
        File.WriteAllText(keysFile, "garbage");
        File.WriteAllText(keysFile + ".bak", "garbage");
        var pending = store.LoadKeys();
        Check(pending.Source == ProfileSource.Pending && pending.Value!.PublicKey!.SequenceEqual(second.PublicKey!), "recovery from a pending write");
        Check(pending.Damaged.SequenceEqual(["keys.dat", "keys.dat.bak"]), "damaged copies are named");
        Check(!File.Exists(keysFile + ".new") && store.LoadKeys().Source == ProfileSource.Primary, "the pending write is completed");

        // A stale pending file next to a readable key file is removed.
        File.WriteAllText(keysFile + ".new", "stale");
        Check(store.LoadKeys().Source == ProfileSource.Primary && !File.Exists(keysFile + ".new"), "a stale pending write is removed");

        // Every copy damaged: nothing is invented.
        foreach (var file in Directory.EnumerateFiles(root, "keys.dat*")) File.WriteAllText(file, "garbage");
        var lost = store.LoadKeys();
        Check(lost.Value == null && lost.Damaged.Count == 2, "damaged keys are reported, never replaced");

        // A key file with the wrong shape counts as damaged.
        File.WriteAllBytes(keysFile, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(new Keys(new byte[31], null, null))));
        Check(store.LoadKeys().Value == null, "a short history key is rejected");
        File.WriteAllBytes(keysFile, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(new Keys(new byte[32], new byte[32], null))));
        Check(store.LoadKeys().Value == null, "a public key without its wrapped private key is rejected");
    }

    private static void Migration(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        Check(!store.MigrateLegacy(), "nothing to migrate");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var legacy = new
        {
            Key = key, PublicKey = RandomNumberGenerator.GetBytes(32), Vault = new WrappedKey([1], [2], [3], [4], Guid.NewGuid()),
            Settings = new Preferences { Shortcut = "Ctrl+Shift+F9", Denylist = ["Notes.exe"], PauseFullscreen = true }
        };
        string legacyFile = Path.Combine(root, "profile.dat");
        File.WriteAllBytes(legacyFile, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(legacy)));
        Check(store.MigrateLegacy(), "the legacy profile migrates");
        Check(store.LoadKeys().Value!.Key.SequenceEqual(key), "the history key moved to keys.dat");
        var settings = store.LoadSettings().Value!;
        Check(settings.Shortcut == "Ctrl+Shift+F9" && settings.PauseFullscreen, "preferences are kept");
        Check(settings.Denylist.Contains("Notes.exe") && settings.Denylist.Contains("KeePassXC.exe"), "password managers are added to the excluded apps");
        Check(!File.Exists(legacyFile) && File.Exists(legacyFile + ".migrated"), "the legacy file is kept aside");
        Check(!store.MigrateLegacy(), "migration runs once");

        // A key file holding another history key is never overwritten.
        File.Move(legacyFile + ".migrated", legacyFile);
        File.WriteAllBytes(legacyFile, protector.Protect(JsonSerializer.SerializeToUtf8Bytes(legacy with { Key = RandomNumberGenerator.GetBytes(32) })));
        Throws<InvalidDataException>(() => store.MigrateLegacy(), "conflicting history keys stop the migration");
        Check(File.Exists(legacyFile) && store.LoadKeys().Value!.Key.SequenceEqual(key), "a refused migration changes nothing");
        Check(new Preferences().Denylist.Contains("Bitwarden.exe") && !new Preferences().PauseFullscreen, "new profiles exclude password managers and capture in fullscreen");
    }

    private static void MoveAside(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        File.WriteAllText(store.Database, "synthetic");
        File.WriteAllText(store.Database + "-wal", "synthetic");
        store.SaveKeys(new Keys(RandomNumberGenerator.GetBytes(32), null, null));
        Directory.CreateDirectory(store.Images);
        store.SaveSettings(new Preferences());
        Check(store.HasHistory, "history files are found");
        string aside = store.MoveAside(new DateTime(2026, 3, 4, 5, 6, 7), images: true);
        Check(Path.GetFileName(aside) == "unreadable-20260304-050607", "the folder is dated");
        Check(!store.HasHistory && store.LoadKeys().Value == null && !Directory.Exists(store.Images), "history, keys and images moved");
        Check(File.Exists(Path.Combine(aside, "history.sqlite-wal")) && Directory.Exists(Path.Combine(aside, "images")), "nothing is deleted");
        Check(store.LoadSettings().Value != null, "settings stay");
    }
}

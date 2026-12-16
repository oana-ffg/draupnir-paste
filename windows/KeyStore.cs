using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace Draupnir;

// The local vault key, wrapped by Windows Hello (HelloId set) or by the Windows password.
internal sealed record WrappedKey(byte[] Salt, byte[] Nonce, byte[] Ciphertext, byte[] Tag, Guid? HelloId = null)
{
    // Each method has a fixed shape; anything else cannot unlock and is damage.
    internal bool Valid => HelloId is Guid id
        ? id != Guid.Empty && Ciphertext?.Length == 256 && Salt?.Length == 0 && Nonce?.Length == 0 && Tag?.Length == 0
        : Salt?.Length == 16 && Nonce?.Length == 12 && Ciphertext?.Length == 32 && Tag?.Length == 16;
}

// Key material: the history key, and the vault's public key and wrapped private key once the
// Sensitive Vault exists. Generation grows with every change of key material, so copies can be
// ordered; files from before generations existed read as generation 0.
internal sealed record Keys(byte[] Key, byte[]? PublicKey, WrappedKey? Vault)
{
    public long Generation { get; init; }
}

// How a copy of the keys fits the history database (checked by the core, read-only).
internal enum KeyFit
{
    // The history key opens the database and the vault parts match its vault binding (or
    // both have none).
    Fits,
    // The history key opens the database; the copy has vault keys the database is not bound
    // to (an interrupted setup). Recover history only and retain the original copy.
    Unbound,
    // The history key opens the database, which is bound to a vault this copy has no key for.
    VaultMissing,
    // The history key opens the database, which is bound to a different vault key.
    VaultMismatch,
    // The history key does not open the database.
    WrongHistory
}

// One readable copy of keys.dat. VaultDamaged: its vault parts could not be used, so only its
// history key counts.
internal sealed record KeyCopy(string Path, Keys Keys, bool VaultDamaged);

// The keys to open the history with. Keys is null when no copy opens it: Unopenable says that
// readable copies exist but none has the history key; otherwise there are none at all. Damaged
// names copies that could not be read; Superseded holds newer generations that do not fit the
// database (an interrupted vault reset, for example).
internal sealed record KeySelection(Keys? Keys, KeyFit Fit, string? Source, bool VaultDamaged,
    IReadOnlyList<string> Damaged, IReadOnlyList<Keys> Superseded, bool Unopenable = false);

// keys.dat: written when the profile is created and when a vault transition commits, never on a
// preference change. Loading compares every readable copy with the database before repairing
// anything (AR-W10), so a backup of an older generation can never replace the one the database
// is bound to.
internal sealed class KeyStore(string path, IDataProtector protector, IEnumerable<string> extraCopies)
{
    private readonly DurableFile file = new(path, protector);

    internal string Path => path;

    // Every readable copy and the names of damaged ones, including legacy files given as extra copies.
    internal (List<KeyCopy> Intact, List<string> Damaged) Scan()
    {
        var scan = file.Scan(Parse);
        var intact = scan.Intact.Select(copy => copy.Value with { Path = copy.Path }).ToList();
        var damaged = scan.Damaged.ToList();
        foreach (var extra in extraCopies.Where(File.Exists))
        {
            if (file.Read(extra, Parse) is { } copy) intact.Add(copy with { Path = extra });
            else damaged.Add(System.IO.Path.GetFileName(extra));
        }
        return (intact, damaged);
    }

    // Choose the copy that opens the history and matches its vault binding, preferring the newest
    // generation. check is the core's read-only test; null means there is no database yet, so every
    // copy fits. Nothing on disk changes here.
    internal async Task<KeySelection> SelectAsync(Func<Keys, Task<KeyFit>>? check)
    {
        var (intact, damaged) = Scan();
        var fits = new List<(KeyCopy Copy, KeyFit Fit)>();
        foreach (var copy in intact)
            fits.Add((copy, check == null ? KeyFit.Fits : await check(copy.Keys)));
        var usable = fits.Where(candidate => candidate.Fit != KeyFit.WrongHistory)
            // An unbound staged key is not proof that setup committed. Prefer an exact
            // history-only match over silently completing an interrupted enrollment.
            .OrderBy(candidate => candidate.Fit switch { KeyFit.Fits => 0, KeyFit.Unbound => 1, _ => 2 })
            .ThenBy(candidate => candidate.Copy.VaultDamaged)
            .ThenByDescending(candidate => candidate.Copy.Keys.Generation)
            .ThenBy(candidate => Rank(candidate.Copy.Path))
            .ToList();
        if (usable.Count == 0) return new(null, KeyFit.WrongHistory, null, false, damaged, [], Unopenable: intact.Count > 0);
        // A kept file still participates in recovery, including the no-usable-key
        // check above. Its earlier quarantine is not a new repair each launch.
        damaged.RemoveAll(IsKept);
        var (chosen, fit) = usable[0];
        // Only a staged replacement proves an unfinished transition. An ordinary
        // newer copy could be the key to a different backup of the same history.
        var superseded = fits.Where(candidate => fit == KeyFit.Fits &&
                candidate.Copy.Path.StartsWith(file.Current + ".staged-", StringComparison.Ordinal) &&
                candidate.Copy.Keys.Generation > chosen.Keys.Generation &&
                candidate.Fit is KeyFit.VaultMismatch or KeyFit.Unbound && candidate.Copy.Keys.Vault != null)
            .Select(candidate => candidate.Copy.Keys).ToList();
        var keys = fit == KeyFit.Unbound ? chosen.Keys with { Vault = null, PublicKey = null } : chosen.Keys;
        return new(keys, fit, chosen.Path, chosen.VaultDamaged, damaged, superseded);
    }

    // Make the chosen copy the current one without overwriting any other copy: the chosen
    // content is written through a temporary name of its own, damaged copies and newer copies
    // that did not fit are set aside under kept-* names, and the backup becomes a second copy
    // of the current generation. Returns the names set aside.
    internal List<string> Commit(KeySelection selection)
    {
        var keys = selection.Keys ?? throw new InvalidOperationException("No keys were chosen.");
        var kept = new List<string>();
        bool Holds(string copy) => file.Read(copy, Parse) is { VaultDamaged: false } read && Same(read.Keys, keys);
        string Reason(string copy) => file.Read(copy, Parse) == null ? "damaged" : "unused";
        byte[] content = Serialize(keys);
        try
        {
            foreach (var (target, write) in new (string, Action)[]
                { (file.Current, () => file.Write(content, keepBackup: false)), (file.Backup, () => file.WriteBackup(content)) })
            {
                if (File.Exists(target) && Holds(target)) continue;
                if (File.Exists(target)) kept.Add(file.Keep(target, Reason(target)));
                write();
                Verify(target, keys);
            }
            // Unfinished writes and staged generations: redundant when they hold the chosen keys,
            // otherwise set aside. Copies set aside earlier stay where they are.
            foreach (var copy in file.Copies().Where(IsTransient))
            {
                if (Holds(copy)) File.Delete(copy);
                else kept.Add(file.Keep(copy, Reason(copy)));
            }
        }
        finally { CryptographicOperations.ZeroMemory(content); }
        return kept;
    }

    // The first keys of a profile (new, or migrated from profile.dat): written twice, so one
    // damaged copy loses nothing.
    internal Keys Create(Keys first)
    {
        if (file.Copies().Count > 0) throw new InvalidOperationException("A key file already exists.");
        var keys = first with { Generation = 1 };
        byte[] content = Serialize(keys);
        try
        {
            file.Write(content, keepBackup: false);
            Verify(file.Current, keys);
            file.WriteBackup(content);
            Verify(file.Backup, keys);
        }
        finally { CryptographicOperations.ZeroMemory(content); }
        return keys;
    }

    // A new generation for a vault transition, kept as a staged copy until the core confirms it
    // (Promote) or it is abandoned (Discard). A crash in between is settled by SelectAsync on the
    // next start: the database binding decides which generation is current.
    internal (Keys Keys, string Staged) Stage(Keys next)
    {
        long generation = checked(Scan().Intact.Select(copy => copy.Keys.Generation).DefaultIfEmpty(0).Max() + 1);
        var staged = next with { Generation = generation };
        byte[] content = Serialize(staged);
        try
        {
            string copy = file.WriteNew(content, $"staged-{generation}-{Guid.NewGuid():N}");
            Verify(copy, staged);
            return (staged, copy);
        }
        finally { CryptographicOperations.ZeroMemory(content); }
    }

    // Verify the committed primary independently of making its redundant copy.
    internal void Promote(string staged, Keys keys)
    {
        Verify(staged, keys);
        file.Promote(staged);
        Verify(file.Current, keys);
    }

    internal void Backup(Keys keys)
    {
        byte[] content = Serialize(keys);
        try { file.WriteBackup(content); Verify(file.Backup, keys); }
        finally { CryptographicOperations.ZeroMemory(content); }
    }

    // The transition failed before the core changed anything: the staged copy never applied.
    internal static void Discard(string staged) => File.Delete(staged);

    private void Verify(string copy, Keys expected)
    {
        if (file.Read(copy, Parse) is not { VaultDamaged: false } saved || !Same(saved.Keys, expected))
            throw new IOException("The saved key file did not read back intact.");
    }

    private static bool IsTransient(string copy)
    {
        string name = System.IO.Path.GetFileName(copy);
        return name.EndsWith(".new", StringComparison.Ordinal) || name.Contains(".tmp-", StringComparison.Ordinal) ||
            name.Contains(".staged-", StringComparison.Ordinal);
    }

    private static bool IsKept(string copy) => System.IO.Path.GetFileName(copy).Contains(".kept-", StringComparison.Ordinal);

    // Prefer the current file, then its backup, then unfinished writes, and copies set aside last,
    // for equal generations.
    private int Rank(string copy) => copy == file.Current ? 0 : copy == file.Backup ? 1 : IsKept(copy) ? 3 : 2;

    internal static bool Same(Keys a, Keys b) =>
        a.Generation == b.Generation && a.Key.AsSpan().SequenceEqual(b.Key) &&
        (a.PublicKey ?? []).AsSpan().SequenceEqual(b.PublicKey ?? []) && a.Vault?.HelloId == b.Vault?.HelloId &&
        (a.Vault?.Salt ?? []).AsSpan().SequenceEqual(b.Vault?.Salt ?? []) &&
        (a.Vault?.Nonce ?? []).AsSpan().SequenceEqual(b.Vault?.Nonce ?? []) &&
        (a.Vault?.Tag ?? []).AsSpan().SequenceEqual(b.Vault?.Tag ?? []) &&
        (a.Vault?.Ciphertext ?? []).AsSpan().SequenceEqual(b.Vault?.Ciphertext ?? []);

    internal static byte[] Serialize(Keys keys) => JsonSerializer.SerializeToUtf8Bytes(keys);

    // A copy with a valid history key is usable even when its vault parts are damaged; those are
    // then dropped, so a damaged vault never costs the history (AR-W10).
    internal static KeyCopy Parse(byte[] data)
    {
        Keys value;
        try { value = JsonSerializer.Deserialize<Keys>(data) ?? throw new InvalidDataException("Empty key file."); }
        catch (JsonException)
        {
            // Invalid base64 or a malformed field in the optional wrapper must
            // not make the independently usable history key disappear.
            var history = JsonSerializer.Deserialize<HistoryFields>(data);
            if (history?.Key is not { Length: 32 } || history.Generation < 0) throw;
            return new("", new Keys(history.Key, null, null) { Generation = history.Generation }, true);
        }
        if (value.Key is not { Length: 32 } || value.Generation < 0) throw new InvalidDataException("Invalid key file.");
        return ParseVault(value, "");
    }

    private sealed record HistoryFields(byte[] Key, long Generation);

    internal static KeyCopy ParseVault(Keys value, string path)
    {
        bool none = value.PublicKey == null && value.Vault == null;
        bool valid = value.PublicKey is { Length: 32 } && value.Vault is { Valid: true };
        return none || valid ? new(path, value, false) : new(path, value with { PublicKey = null, Vault = null }, true);
    }
}

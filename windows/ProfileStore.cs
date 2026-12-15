using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Draupnir;

internal sealed record Preferences
{
    // Common Windows password managers. Their copies never enter history even when they
    // carry no exclusion marker. New profiles start with these; migration adds them once.
    internal static readonly string[] PasswordManagers = ["1Password.exe", "Bitwarden.exe", "KeePass.exe", "KeePassXC.exe"];

    // Explicit, one-use permission to ask for this key at the next launch if the
    // Passport provider still cannot check it silently. Never evidence of availability.
    public Guid? RetryHello { get; init; }
    public bool AccountRepairRequired { get; init; }
    public bool HasAccountLedger { get; init; }
    public bool ReviewRequired { get; init; }
    public bool Paused { get; init; }
    public bool PauseFullscreen { get; init; }
    public string[] Denylist { get; init; } = PasswordManagers;
    public string Shortcut { get; init; } = "Alt+Win+V";
    public string Device { get; init; } = "Windows";
    public string Blobs { get; init; } = Path.Combine(ProfileStore.DefaultRoot, "images");
    public string? Archive { get; init; }
    public bool Updates { get; init; }
    public string? SyncConfig { get; init; }
    public string? EnrollmentDigest { get; init; }
    public string? DeviceId { get; init; }
    public bool SyncEnabled { get; init; }
    // Grows with every save, so copies of settings.dat can be ordered.
    public long Generation { get; init; }

    internal Preferences WithPasswordManagers() =>
        this with { Denylist = [.. Denylist.Union(PasswordManagers, StringComparer.OrdinalIgnoreCase)] };

    // This preferences without its sync account.
    internal Preferences WithoutAccount() => this with { DeviceId = null, EnrollmentDigest = null, SyncConfig = null, SyncEnabled = false };

    // Fields that cannot be used as saved, each replaced by its default; the reasons say which.
    internal (Preferences Value, List<string> Problems) Validated(string defaultBlobs)
    {
        var problems = new List<string>();
        var value = this;
        if (string.IsNullOrWhiteSpace(Device) || Encoding.UTF8.GetByteCount(Device) > 80)
        {
            problems.Add("The device label was not valid and was reset.");
            value = value with { Device = new Preferences().Device };
        }
        if (string.IsNullOrEmpty(Shortcut) || Shortcut.Length > 80 || !Draupnir.Shortcut.IsValid(Shortcut))
        {
            problems.Add("The drawer shortcut was invalid. The default shortcut is in use.");
            value = value with { Shortcut = new Preferences().Shortcut };
        }
        if (Denylist == null || Denylist.Length > 512 || Denylist.Any(name => string.IsNullOrWhiteSpace(name) || name.Length > 260))
        {
            problems.Add("The excluded apps were not valid and were reset to the password managers.");
            value = value with { Denylist = PasswordManagers };
        }
        if (string.IsNullOrEmpty(Blobs) || !Path.IsPathFullyQualified(Blobs))
        {
            problems.Add("The image folder was not valid and was reset to the default.");
            value = value with { Blobs = defaultBlobs };
        }
        if (Archive != null && !Path.IsPathFullyQualified(Archive))
        {
            problems.Add("The archive folder was not valid, so the archive is off.");
            value = value with { Archive = null };
        }
        if ((SyncConfig != null && SyncAccount.Origin(SyncConfig) == null) ||
            (SyncConfig == null && (DeviceId != null || EnrollmentDigest != null || SyncEnabled)))
        {
            problems.Add("The sync account could not be read, so this device is no longer paired.");
            value = value.WithoutAccount();
        }
        return (value, problems);
    }
}

internal enum SettingsState
{
    // A new profile: nothing to recover.
    New,
    // The current settings.dat, the newest copy.
    Current,
    // Recovered from a backup or an unfinished write, missing on a profile that has history, or
    // with fields that had to be reset. Capture, sync and maintenance wait until the user confirms.
    Recovered
}

// What loading settings.dat found. Source is the copy used (null for defaults); Notes says what
// was reset or why the settings count as recovered.
internal sealed record SettingsLoad(Preferences Value, SettingsState State, string? Source, IReadOnlyList<string> Damaged,
    IReadOnlyList<string> Notes);

// The data folder: keys.dat (key material), settings.dat (preferences and the sync credential,
// encrypted too) and the history database.
internal sealed class ProfileStore
{
    internal static readonly string DefaultRoot =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Draupnir", "Data");

    private sealed record LegacyProfile(Preferences Settings);

    private readonly string root;
    private readonly IDataProtector protector;
    private readonly DurableFile settings;

    internal ProfileStore(string root, IDataProtector protector)
    {
        this.root = root;
        this.protector = protector;
        settings = new(Path.Combine(root, "settings.dat"), protector);
        // A migrated profile.dat stays a candidate, so its key generation can still be recovered.
        Keys = new(Path.Combine(root, "keys.dat"), protector, [Legacy + ".migrated"], LegacyKeys);
    }

    internal DurableFile Incidents => new(Path.Combine(root, "incidents.dat"), protector);
    internal DurableFile Accounts => new(Path.Combine(root, "accounts.dat"), protector);
    internal KeyStore Keys { get; }
    internal string Root => root;
    internal string Database => Path.Combine(root, "history.sqlite");
    internal string Images => Path.Combine(root, "images");
    private string Legacy => Path.Combine(root, "profile.dat");
    private DurableFile Manifest => new(Path.Combine(root, "recovery.dat"), protector);
    private sealed record Move(Guid Id, DateTime When, string[] Entries)
    {
        internal string Folder => "unreadable-" + When.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" + Id.ToString("N");
    }

    private static bool Copy(string name, string file) =>
        name.Equals(file, StringComparison.OrdinalIgnoreCase) || name.StartsWith(file + ".", StringComparison.OrdinalIgnoreCase);
    private static bool History(string name) =>
        Copy(name, "history.sqlite") || name.StartsWith("history.sqlite-", StringComparison.OrdinalIgnoreCase);
    private static bool Owned(string name) => Path.GetFileName(name) == name && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
        (History(name) || OwnedFolder(name) || Copy(name, "profile.dat") || Copy(name, "keys.dat") ||
         Copy(name, "settings.dat") || Copy(name, "accounts.dat") || Copy(name, "incidents.dat"));
    private static bool OwnedFolder(string name) => name.Equals("images", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("history.sqlite.spool", StringComparison.OrdinalIgnoreCase);
    internal bool HasHistory => Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any(path => History(Path.GetFileName(path)));
    // A surviving key, account or local attachment can belong to a database
    // that was lost. Even a failed first launch needs an explicit fresh start.
    internal bool MissingDatabase => !File.Exists(Database) && Directory.Exists(root) &&
        (Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName).Any(name => name != null &&
            (History(name) || Copy(name, "keys.dat") || Copy(name, "profile.dat") || Copy(name, "accounts.dat"))) ||
         Directory.Exists(Images) && Directory.EnumerateFileSystemEntries(Images).Any());

    // FileShare.None fences other logon sessions too. Keep this handle through shutdown.
    internal FileStream Lock() => new(Path.Combine(root, "profile.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static void CheckEntry(string path, bool folder)
    {
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != folder)
            throw new InvalidDataException("A profile entry has an unexpected type or is a link. Check " + Path.GetFileName(path) + ".");
    }

    // Only app-owned entries directly under the profile may move. No external storage
    // path comes from settings, which might itself be missing, corrupt or untrusted.
    internal string MoveAside(DateTime now, Action<string> createPrivateFolder, Action? afterMove = null)
    {
        if (ResumeMove() is { } resumed) return resumed;
        var entries = Directory.EnumerateFileSystemEntries(root).Select(path => Path.GetFileName(path)).Where(Owned).Order().ToArray();
        foreach (var name in entries) CheckEntry(Path.Combine(root, name), OwnedFolder(name));
        var plan = new Move(Guid.NewGuid(), now, entries);
        string aside = Path.Combine(root, plan.Folder);
        if (Path.Exists(aside)) throw new IOException("Recovery folder already exists.");
        createPrivateFolder(aside);
        CheckEntry(aside, true);
        if (Directory.EnumerateFileSystemEntries(aside).Any()) throw new IOException("Recovery folder is not empty.");
        Manifest.Write(JsonSerializer.SerializeToUtf8Bytes(plan), keepBackup: false);
        return ResumeMove(afterMove) ?? throw new IOException("The recovery plan was not saved.");
    }

    // Every rename is its own progress marker. Never guess which of two copies
    // wins, overwrite anything, or start a new profile with an unfinished plan.
    internal string? ResumeMove(Action? afterMove = null)
    {
        var journal = Manifest;
        if (!Directory.EnumerateFileSystemEntries(root).Contains(journal.Current, StringComparer.OrdinalIgnoreCase)) return null;
        CheckEntry(journal.Current, false);
        var plan = journal.Read(journal.Current, data => JsonSerializer.Deserialize<Move>(data)!);
        if (plan?.Entries == null || plan.Entries.Any(name => name == null || !Owned(name)) ||
            plan.Entries.Distinct(StringComparer.OrdinalIgnoreCase).Count() != plan.Entries.Length)
            throw new InvalidDataException("The profile recovery manifest is damaged.");
        string aside = Path.Combine(root, plan.Folder);
        CheckEntry(aside, true);
        foreach (var name in plan.Entries)
        {
            string from = Path.Combine(root, name), to = Path.Combine(aside, name);
            if (Path.Exists(from))
            {
                CheckEntry(from, OwnedFolder(name));
                DurableFile.DurableMove(from, to, replace: false);
                afterMove?.Invoke();
            }
            CheckEntry(to, OwnedFolder(name));
        }
        if (Directory.EnumerateFileSystemEntries(root).Any(path => Owned(Path.GetFileName(path))))
            throw new IOException("New profile material appeared during recovery. Check the data folder before continuing.");
        DurableFile.DurableMove(journal.Current, Path.Combine(aside, "manifest.dat"), replace: false);
        return aside;
    }

    // The newest readable settings, and whether they can be used as they are (SettingsState).
    // Nothing on disk changes; a recovered copy becomes current only when the user saves.
    internal SettingsLoad LoadSettings()
    {
        var scan = settings.Scan(ParseSettings);
        var notes = new List<string>();
        var chosen = scan.Intact.OrderByDescending(copy => copy.Value.Generation)
            .ThenBy(copy => copy.Path == settings.Current ? 0 : copy.Path == settings.Backup ? 1 : 2).FirstOrDefault();
        if (chosen == null)
        {
            if (scan.Damaged.Count == 0 && !HasHistory && (!Directory.Exists(root) || !Directory.EnumerateDirectories(root, "unreadable-*").Any()))
                return new(new Preferences { Blobs = Images }, SettingsState.New, null, [], []);
            notes.Add(scan.Damaged.Count > 0 ? "Every copy of the settings is damaged, so defaults are in use." : "The settings file is missing, so defaults are in use.");
            return new(new Preferences { Blobs = Images }, SettingsState.Recovered, null, scan.Damaged, notes);
        }
        var (value, problems) = chosen.Value.Validated(Images);
        notes.AddRange(problems);
        bool current = chosen.Path == settings.Current;
        if (value.ReviewRequired) notes.Add("Review of the recovered settings is still pending.");
        if (!current)
            notes.Add(File.Exists(settings.Current) ? "The settings file is damaged or older than another copy, so a copy was used."
                : "The settings file is missing, so a copy was used.");
        return new(value, current && notes.Count == 0 ? SettingsState.Current : SettingsState.Recovered,
            chosen.Name, scan.Damaged, notes);
    }

    // Save as a new generation, newer than every copy on disk. The replaced file becomes the backup.
    internal Preferences SaveSettings(Preferences value)
    {
        long newest = settings.Scan(ParseSettings).Intact.Select(copy => copy.Value.Generation).DefaultIfEmpty(0).Max();
        var saved = value with { Generation = checked(Math.Max(newest, value.Generation) + 1) };
        byte[] content = JsonSerializer.SerializeToUtf8Bytes(saved);
        try { settings.Write(content, keepBackup: true); }
        finally { CryptographicOperations.ZeroMemory(content); }
        return saved;
    }

    private static Preferences ParseSettings(byte[] data) =>
        JsonSerializer.Deserialize<Preferences>(data) ?? throw new InvalidDataException("Empty settings.");

    private static Keys LegacyKeys(byte[] data) => KeyStore.Parse(data).Keys;

    // Split the legacy profile.dat, which held the history key and every preference in one file
    // rewritten on each change, into keys.dat and settings.dat. The legacy file is renamed only
    // after both new files read back, so the history key never exists in no file; the renamed
    // file stays a key candidate (see Keys).
    internal bool MigrateLegacy()
    {
        if (!File.Exists(Legacy)) return false;
        byte[] plain = protector.Unprotect(File.ReadAllBytes(Legacy));
        try
        {
            var legacy = JsonSerializer.Deserialize<LegacyProfile>(plain) ?? throw new InvalidDataException("The legacy profile is empty.");
            var migrated = LegacyKeys(plain);
            var (existing, damaged) = Keys.Scan();
            if (legacy.Settings == null || legacy.Settings.Denylist == null) throw new InvalidDataException("Missing legacy preferences.");
            // The intact legacy file remains authoritative until both replacements
            // read back. Commit preserves unreadable remnants of an interrupted write.
            if (existing.Count == 0)
                Keys.Commit(new(migrated with { Generation = 1 }, KeyFit.Fits, Legacy, false, damaged, []));
            else if (existing.Any(copy => !copy.Keys.Key.AsSpan().SequenceEqual(migrated.Key)))
                throw new InvalidDataException("keys.dat and profile.dat hold different history keys.");
            if (!Keys.Scan().Intact.Any(copy => copy.Keys.Key.AsSpan().SequenceEqual(migrated.Key)))
                throw new IOException("The migrated history key did not read back.");
            if (settings.Scan(ParseSettings).Intact.Count == 0) SaveSettings(legacy.Settings.WithPasswordManagers());
            if (settings.Scan(ParseSettings).Intact.Count == 0) throw new IOException("The migrated settings did not read back.");
            DurableFile.DurableMove(Legacy, Legacy + ".migrated", replace: false);
            return true;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}

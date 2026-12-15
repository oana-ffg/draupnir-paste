using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Draupnir;

internal sealed record Preferences
{
    // Common Windows password managers. Their copies never enter history even when they
    // carry no exclusion marker. New profiles start with these; migration adds them once.
    internal static readonly string[] PasswordManagers = ["1Password.exe", "Bitwarden.exe", "KeePass.exe", "KeePassXC.exe"];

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

    internal Preferences WithPasswordManagers() =>
        this with { Denylist = [.. Denylist.Union(PasswordManagers, StringComparer.OrdinalIgnoreCase)] };
}

// The local vault key, wrapped by Windows Hello (HelloId set) or by the Windows password.
internal sealed record WrappedKey(byte[] Salt, byte[] Nonce, byte[] Ciphertext, byte[] Tag, Guid? HelloId = null);

// Key material, written at creation and when the vault is set up or reset. The vault parts are
// absent until the user sets up the Sensitive Vault.
internal sealed record Keys(byte[] Key, byte[]? PublicKey, WrappedKey? Vault);

internal interface IDataProtector
{
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

internal enum ProfileSource { Primary, Backup, Pending }

// What a load found. Value is null when no copy could be read; Damaged names copies that
// existed but could not be decrypted or parsed.
internal sealed record LoadResult<T>(T? Value, ProfileSource Source, IReadOnlyList<string> Damaged) where T : class;

// A small encrypted file written durably: new content reaches the disk before it replaces the
// current file, which becomes the backup. A crash at any point leaves a complete copy under one
// of the three names, and loading tries them newest-complete first.
internal sealed class DurableFile(string path, IDataProtector protector)
{
    private string Backup => path + ".bak";
    private string Pending => path + ".new";

    internal void Write(byte[] plain) => Write(plain, keepBackup: true);

    private void Write(byte[] plain, bool keepBackup)
    {
        byte[] protectedData = protector.Protect(plain);
        using (var stream = new FileStream(Pending, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            stream.Write(protectedData);
            stream.Flush(flushToDisk: true);
        }
        if (keepBackup && File.Exists(path)) DurableMove(path, Backup);
        DurableMove(Pending, path);
    }

    internal LoadResult<T> Load<T>(Func<byte[], T> parse) where T : class
    {
        var damaged = new List<string>();
        foreach (var (candidate, source) in new[] { (path, ProfileSource.Primary), (Backup, ProfileSource.Backup), (Pending, ProfileSource.Pending) })
        {
            if (!File.Exists(candidate)) continue;
            byte[]? plain = null;
            try
            {
                plain = protector.Unprotect(File.ReadAllBytes(candidate));
                var value = parse(plain);
                if (source == ProfileSource.Primary)
                {
                    // An unfinished write that never replaced a readable file is stale.
                    if (File.Exists(Pending)) File.Delete(Pending);
                }
                // Repair the file in place; the backup stays as it is.
                else Write(plain, keepBackup: false);
                return new(value, source, damaged);
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidDataException)
            {
                damaged.Add(Path.GetFileName(candidate));
            }
            finally
            {
                if (plain != null) CryptographicOperations.ZeroMemory(plain);
            }
        }
        return new(null, ProfileSource.Primary, damaged);
    }

    // A rename that reaches the disk before returning (MOVEFILE_WRITE_THROUGH on Windows).
    internal static void DurableMove(string from, string to)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(from, to, overwrite: true);
            return;
        }
        const uint ReplaceExisting = 0x1, WriteThrough = 0x8;
        if (!MoveFileExW(from, to, ReplaceExisting | WriteThrough))
            throw new IOException("Could not replace a profile file.", Marshal.GetHRForLastWin32Error());
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool MoveFileExW(string from, string to, uint flags);
}

// Where the history key and preferences live: keys.dat holds key material, settings.dat the
// preferences (it is encrypted too, because it holds the sync credential).
internal sealed class ProfileStore(string root, IDataProtector protector)
{
    internal static readonly string DefaultRoot =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Draupnir", "Data");

    private sealed record LegacyProfile(byte[] Key, byte[] PublicKey, WrappedKey Vault, Preferences Settings);

    private readonly DurableFile keys = new(Path.Combine(root, "keys.dat"), protector);
    private readonly DurableFile settings = new(Path.Combine(root, "settings.dat"), protector);
    private string Legacy => Path.Combine(root, "profile.dat");

    internal string Root => root;
    internal string Database => Path.Combine(root, "history.sqlite");
    internal string Images => Path.Combine(root, "images");
    internal bool HasHistory => Directory.Exists(root) && Directory.EnumerateFiles(root, "history.sqlite*").Any();

    // Move a history that cannot be opened, with its key files and (when they belong to it) the
    // default image folder, into a new folder inside the data folder. Nothing is deleted.
    internal string MoveAside(DateTime now, bool images)
    {
        string aside = Path.Combine(root, "unreadable-" + now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(aside);
        foreach (var file in Directory.EnumerateFiles(root, "history.sqlite*").Concat(Directory.EnumerateFiles(root, "keys.dat*")).ToList())
            File.Move(file, Path.Combine(aside, Path.GetFileName(file)));
        if (images && Directory.Exists(Images)) Directory.Move(Images, Path.Combine(aside, "images"));
        return aside;
    }

    internal LoadResult<Keys> LoadKeys() => keys.Load(ParseKeys);
    internal void SaveKeys(Keys value) => keys.Write(JsonSerializer.SerializeToUtf8Bytes(value));
    internal LoadResult<Preferences> LoadSettings() =>
        settings.Load(data => JsonSerializer.Deserialize<Preferences>(data) ?? throw new InvalidDataException("Empty settings."));
    internal void SaveSettings(Preferences value) => settings.Write(JsonSerializer.SerializeToUtf8Bytes(value));

    // Split the legacy profile.dat, which held the history key and every preference in one file
    // rewritten on each change, into keys.dat and settings.dat. The legacy file is renamed only
    // after both new files read back, so the history key never exists in no file.
    internal bool MigrateLegacy()
    {
        if (!File.Exists(Legacy)) return false;
        byte[] plain = protector.Unprotect(File.ReadAllBytes(Legacy));
        try
        {
            var legacy = JsonSerializer.Deserialize<LegacyProfile>(plain) ?? throw new InvalidDataException("The legacy profile is empty.");
            var migrated = new Keys(legacy.Key, legacy.PublicKey, legacy.Vault);
            ParseKeys(JsonSerializer.SerializeToUtf8Bytes(migrated));
            var current = LoadKeys().Value;
            if (current == null) SaveKeys(migrated);
            else if (!current.Key.AsSpan().SequenceEqual(legacy.Key))
                throw new InvalidDataException("keys.dat and profile.dat hold different history keys.");
            if (LoadKeys().Value?.Key.AsSpan().SequenceEqual(legacy.Key) != true)
                throw new IOException("The migrated history key did not read back.");
            if (LoadSettings().Value == null) SaveSettings(legacy.Settings.WithPasswordManagers());
            if (LoadSettings().Value == null) throw new IOException("The migrated settings did not read back.");
            DurableFile.DurableMove(Legacy, Legacy + ".migrated");
            return true;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private static Keys ParseKeys(byte[] data)
    {
        var value = JsonSerializer.Deserialize<Keys>(data) ?? throw new InvalidDataException("Empty key file.");
        if (value.Key is not { Length: 32 } || value.PublicKey is { Length: not 32 } || (value.PublicKey == null) != (value.Vault == null))
            throw new InvalidDataException("Invalid key file.");
        return value;
    }
}

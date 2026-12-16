using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Draupnir;

internal interface IDataProtector
{
    byte[] Protect(byte[] data);
    byte[] Unprotect(byte[] data);
}

// One readable copy of a profile file and the name it was read from.
internal sealed record FileCopy<T>(string Path, T Value)
{
    internal string Name => System.IO.Path.GetFileName(Path);
}

// What a scan of a profile file found: every copy that reads back, and the names of copies
// that exist but cannot be decrypted or parsed.
internal sealed record FileScan<T>(IReadOnlyList<FileCopy<T>> Intact, IReadOnlyList<string> Damaged);

// A small encrypted profile file. DPAPI authenticates every copy, so a damaged or altered copy
// fails to decrypt. Copies live beside the file under its name plus a suffix:
//   name           the current copy
//   name.bak       the backup
//   name.new       a write in progress (written by earlier versions)
//   name.tmp-*     a write in progress
//   name.staged-*  a new generation waiting for its transition to commit
//   name.kept-*    a copy set aside during a repair, never read as current again unless chosen
// Reading never changes a copy, so every candidate can be compared before anything is repaired.
// Writing goes to a temporary name of its own, reaches the disk, and then replaces its target
// atomically.
internal sealed class DurableFile(string path, IDataProtector protector)
{
    internal string Current => path;
    internal string Backup => path + ".bak";
    private string Folder => Path.GetDirectoryName(path)!;
    private string Name => Path.GetFileName(path);

    // Every copy of this file on disk, in a stable order.
    internal IReadOnlyList<string> Copies() =>
        Directory.Exists(Folder)
            ? Directory.EnumerateFiles(Folder, Name + "*")
                .Where(file => Path.GetFileName(file) is var name && (name == Name || name.StartsWith(Name + ".", StringComparison.Ordinal)))
                .Order(StringComparer.Ordinal).ToList()
            : [];

    internal FileScan<T> Scan<T>(Func<byte[], T> parse) where T : class
    {
        var intact = new List<FileCopy<T>>();
        var damaged = new List<string>();
        foreach (var copy in Copies())
        {
            if (Read(copy, parse) is { } value) intact.Add(new(copy, value));
            else damaged.Add(Path.GetFileName(copy));
        }
        return new(intact, damaged);
    }

    // One copy, or null when it cannot be decrypted or parsed. Decrypted bytes are wiped.
    internal T? Read<T>(string copy, Func<byte[], T> parse) where T : class
    {
        byte[]? plain = null;
        try
        {
            plain = protector.Unprotect(File.ReadAllBytes(copy));
            return parse(plain);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidDataException or NotSupportedException)
        {
            return null;
        }
        finally
        {
            if (plain != null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    // A single, uniquely named pending capture. Its .new name is deterministic
    // so the capture queue can recover it even if the rename was interrupted.
    internal void Write(byte[] plain) => DurableMove(WriteNew(plain, "new"), path, replace: false);

    internal FileCopy<T> Load<T>(Func<byte[], T> parse) where T : class
    {
        string source = File.Exists(path) ? path : path + ".new";
        var value = Read(source, parse) ?? throw new InvalidDataException("A pending capture could not be decrypted or parsed.");
        if (source != path) DurableMove(source, path, replace: false);
        return new(path, value);
    }

    // Replace the current copy. With keepBackup the replaced copy becomes the backup.
    internal void Write(byte[] plain, bool keepBackup)
    {
        string temporary = WriteNew(plain, "tmp-" + Guid.NewGuid().ToString("N"));
        if (keepBackup && File.Exists(path)) DurableMove(path, Backup);
        DurableMove(temporary, path);
    }

    // Replace the backup with this content, for a second copy of the current generation.
    internal void WriteBackup(byte[] plain) => DurableMove(WriteNew(plain, "tmp-" + Guid.NewGuid().ToString("N")), Backup);

    // Write a copy under name.<suffix> and return its path. The suffix must be new.
    internal string WriteNew(byte[] plain, string suffix)
    {
        string target = path + "." + suffix;
        byte[] protectedData = protector.Protect(plain);
        try
        {
            using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            stream.Write(protectedData);
            stream.Flush(flushToDisk: true);
        }
        finally { CryptographicOperations.ZeroMemory(protectedData); }
        return target;
    }

    // Make copy the current one. The previous current copy becomes the backup.
    internal void Promote(string copy)
    {
        if (File.Exists(path)) DurableMove(path, Backup);
        DurableMove(copy, path);
    }

    // Set a copy aside under a new name that is never overwritten. Returns the new path.
    internal string Keep(string copy, string reason)
    {
        string kept = $"{path}.kept-{reason}-{Guid.NewGuid():N}";
        DurableMove(copy, kept, replace: false);
        return kept;
    }

    // A rename that reaches the disk before returning (MOVEFILE_WRITE_THROUGH on Windows).
    internal static void DurableMove(string from, string to, bool replace = true)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (Directory.Exists(from) && !replace) Directory.Move(from, to);
            else File.Move(from, to, overwrite: replace);
            return;
        }
        const uint ReplaceExisting = 0x1, WriteThrough = 0x8;
        if (!MoveFileExW(from, to, (replace ? ReplaceExisting : 0) | WriteThrough))
            throw new IOException("Could not replace a profile file.", Marshal.GetHRForLastWin32Error());
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool MoveFileExW(string from, string to, uint flags);
}

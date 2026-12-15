using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Draupnir;

// Committed roots are canonical. Resolve picker and profile directories by handle before
// comparing them. Keep the exact native spelling for I/O and saved preferences, including
// the verbatim prefix on Windows. A volume GUID has no equivalent DOS spelling.
internal static class StorageFolder
{
    private static bool DrivePath(string path) => path.Length >= 3 && char.IsAsciiLetter(path[0]) &&
        path[1] == ':' && path[2] == '\\';

    internal static string Display(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + path[8..];
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && DrivePath(path[4..])) return path[4..];
        return path;
    }

    // Accept short-name expansion, but reject redirection even on the same drive.
    // GetLongPathName preserves the selected drive and does not resolve junctions.
    internal static string LocalName(string selected, string final, Func<string, string> expand)
    {
        if (!DrivePath(Display(final)) || !Same(selected, final) && !Same(expand(selected), final))
            throw new FormatException("The selected folder resolves to another location. Choose its direct local path.");
        return final;
    }

    private static string Key(string path) => Display(path).Replace('/', '\\').TrimEnd('\\');

    internal static bool Same(string? left, string? right) => left == null || right == null ? left == right :
        string.Equals(Key(left), Key(right), StringComparison.OrdinalIgnoreCase);

    internal static bool Overlap(string left, string right)
    {
        string a = Key(left) + "\\", b = Key(right) + "\\";
        return a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle OpenFolder(string path, uint access, FileShare share,
        nint security, FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint FinalName(SafeFileHandle folder, StringBuilder name, uint size, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "GetLongPathNameW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint LongName(string path, StringBuilder name, uint size);

    private static string Expand(string path)
    {
        var buffer = new StringBuilder(32768);
        uint count = LongName(path, buffer, (uint)buffer.Capacity);
        if (count == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (count >= buffer.Capacity) throw new PathTooLongException("The selected folder name is too long.");
        return buffer.ToString();
    }

    // Check both the selected parent and the created child. Handle names can expand
    // short components. Show the resolved location before asking for confirmation.
    internal static string Local(string path)
    {
        string display = StorageFolder.Display(path);
        if (!Path.IsPathFullyQualified(display) || !char.IsAsciiLetter(display[0]) || display[1] != ':' ||
            new DriveInfo(display[..1]).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new FormatException("Select a folder on a local disk.");
        string name = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        for (var directory = new DirectoryInfo(name); directory != null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new FormatException("Choose a local folder without links, junctions or mount points.");
        return StorageFolder.LocalName(name, FinalPath(name), Expand);
    }

    internal static string FinalPath(string name)
    {
        const uint backupSemantics = 0x02000000;
        using var handle = OpenFolder(name, 0, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, backupSemantics, 0);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var buffer = new StringBuilder(32768);
        uint count = FinalName(handle, buffer, (uint)buffer.Capacity, 0);
        if (count == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (count >= buffer.Capacity) throw new PathTooLongException("The storage folder name is too long.");
        return buffer.ToString();
    }
}

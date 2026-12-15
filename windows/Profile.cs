using System;
using System.IO;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Draupnir;

// Profile files are encrypted with DPAPI for the current Windows user.
internal sealed class UserDataProtector : IDataProtector
{
    public byte[] Protect(byte[] data) => ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
    public byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
}

internal static class SecureFolder
{
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle OpenFolder(string path, uint access, FileShare share,
        nint security, FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint FinalName(SafeFileHandle folder, StringBuilder name, uint size, uint flags);

    // Check both the selected parent and the created child. Reject aliases, links and
    // volume mount points rather than confirm one name and dispatch another.
    internal static string Local(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            new DriveInfo(path[..1]).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new FormatException("Select a folder on a local disk.");
        string name = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        for (var directory = new DirectoryInfo(name); directory != null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new FormatException("Choose a local folder without links, junctions or mount points.");
        const uint backupSemantics = 0x02000000;
        using var handle = OpenFolder(name, 0, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, backupSemantics, 0);
        if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var buffer = new StringBuilder(32768);
        uint count = FinalName(handle, buffer, (uint)buffer.Capacity, 0);
        if (count == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (count >= buffer.Capacity || !string.Equals(buffer.ToString(), @"\\?\" + name, StringComparison.OrdinalIgnoreCase))
            throw new FormatException("The selected folder resolves to another location. Choose its direct local path.");
        return name;
    }

    // Treat any additional access grant or other owner conservatively. Never
    // rewrite the ACL on an existing user directory to make this check pass.
    internal static bool Shared(string path)
    {
        var acl = new DirectoryInfo(path).GetAccessControl();
        using var user = WindowsIdentity.GetCurrent();
        return !Equals(acl.GetOwner(typeof(SecurityIdentifier)), user.User) ||
            acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                    rule.IdentityReference is SecurityIdentifier sid && !Equals(sid, user.User) && !sid.IsWellKnown(WellKnownSidType.LocalSystemSid));
    }

    internal static void RequireEmptyPrivate(string path)
    {
        if (Shared(Local(path)) || Directory.EnumerateFileSystemEntries(path).Any())
            throw new IOException("This destination is shared or nonempty. Choose another parent folder.");
    }

    // Create a folder that only the current user and SYSTEM can open. An existing folder keeps
    // its permissions, so a folder the user chose and shared stays as it is.
    internal static void Create(string path)
    {
        if (Directory.Exists(path)) return;
        if (Path.GetDirectoryName(path) is { Length: > 0 } parent) Directory.CreateDirectory(parent);
        using var user = WindowsIdentity.GetCurrent();
        var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl, inherit,
            PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
    }
}

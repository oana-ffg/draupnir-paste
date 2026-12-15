using System;
using System.IO;
using System.Linq;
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
        string resolved = StorageFolder.Local(path);
        if (!StorageFolder.Same(path, resolved) || Shared(resolved) || Directory.EnumerateFileSystemEntries(resolved).Any())
            throw new IOException("Choose an empty private folder owned by your Windows user on a drive that supports Windows permissions.");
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
        security.SetOwner(user.User!);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl, inherit,
            PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).Create(security);
    }
}

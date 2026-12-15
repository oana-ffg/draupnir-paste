using System;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Draupnir;

// Edits to a PATH value that leave every other entry exactly as it was, unexpanded variables included.
internal static class PathList
{
    // Whether value lists folder, ignoring letter case, quotes and a trailing backslash, after
    // expanding environment variables.
    internal static bool Contains(string? value, string folder, Func<string, string> expand) =>
        (value ?? "").Split(';').Any(entry => Same(entry, folder, expand));

    // The value with folder appended, or null when it is listed already.
    internal static string? Add(string? value, string folder, Func<string, string> expand)
    {
        if (Contains(value, folder, expand)) return null;
        if (string.IsNullOrEmpty(value)) return folder;
        return value.EndsWith(';') ? value + folder : value + ";" + folder;
    }

    // The value without the entries for folder, or null when none is listed.
    internal static string? Remove(string? value, string folder, Func<string, string> expand) =>
        Contains(value, folder, expand)
            ? string.Join(';', value!.Split(';').Where(entry => !Same(entry, folder, expand)))
            : null;

    private static bool Same(string entry, string folder, Func<string, string> expand)
    {
        string path = Normal(expand(entry));
        return path.Length > 0 && path.Equals(Normal(folder), StringComparison.OrdinalIgnoreCase);
    }

    private static string Normal(string entry)
    {
        string path = entry.Trim().Trim('"');
        return path.Length > 3 ? path.TrimEnd('\\') : path;
    }
}

// The installed CLI's folder on the user PATH (HKCU\Environment\Path). Never uses setx, which
// truncates long values and expands variables.
[SupportedOSPlatform("windows")]
internal static class CliPath
{
    private const string Key = "Environment", Name = "Path";
    private const string MachineKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    // Whether a new terminal finds the CLI: folder is on the user or the machine PATH.
    internal static bool Listed(string folder)
    {
        using var user = Registry.CurrentUser.OpenSubKey(Key);
        using var machine = Registry.LocalMachine.OpenSubKey(MachineKey);
        return new[] { user, machine }.Any(key =>
            PathList.Contains(key?.GetValue(Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string,
                folder, Environment.ExpandEnvironmentVariables));
    }

    internal static void Add(string folder) => Change(value => PathList.Add(value, folder, Environment.ExpandEnvironmentVariables));

    internal static void Remove(string folder) => Change(value => PathList.Remove(value, folder, Environment.ExpandEnvironmentVariables));

    // Rewrite the user PATH, keeping its value kind, then tell running programs it changed.
    private static void Change(Func<string?, string?> edit)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key, writable: true);
        var value = key.GetValue(Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value is not (null or string)) throw new InvalidOperationException("The user PATH in the registry is not text.");
        var kind = value == null ? RegistryValueKind.ExpandString : key.GetValueKind(Name);
        if (edit((string?)value) is not { } next) return;
        if (next.Length == 0) key.DeleteValue(Name);
        else key.SetValue(Name, next, kind);
        Broadcast();
    }

    // Explorer reloads the environment for programs it starts later; running terminals keep theirs.
    private static void Broadcast()
    {
        const int Message = 0x001A; // WM_SETTINGCHANGE
        const uint AbortIfHung = 0x0002;
        if (SendMessageTimeoutW(0xFFFF, Message, 0, "Environment", AbortIfHung, 5000, out _) == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                "The PATH was changed, but Windows did not announce it. It applies after you sign out and back in.");
    }

    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SendMessageTimeoutW(nint window, int message, nint wParam, string lParam, uint flags, uint timeout, out nint result);
}

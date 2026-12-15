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

// The installed CLI's folder on the user PATH (HKCU\Environment\Path). Setup adds it on first
// install only; from then on the PATH is the user's. The SetUp mark records that it was added
// once, so a folder missing later was removed by the user: updates do not add it back and no
// problem asks to, until the user chooses Add CLI to PATH. Uninstall removes the folder and the
// mark, so a new install starts over. Never uses setx, which truncates long values and expands
// variables.
[SupportedOSPlatform("windows")]
internal static class CliPath
{
    private const string Key = "Environment", Name = "Path";
    private const string MachineKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";
    private const string StateKey = @"Software\Draupnir.Paste", SetUpName = "CliPathSetUp";

    // Whether a new terminal finds the CLI: folder is on the user or the machine PATH.
    internal static bool Listed(string folder)
    {
        using var user = Registry.CurrentUser.OpenSubKey(Key);
        using var machine = Registry.LocalMachine.OpenSubKey(MachineKey);
        return new[] { user, machine }.Any(key =>
            PathList.Contains(key?.GetValue(Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string,
                folder, Environment.ExpandEnvironmentVariables));
    }

    // Whether setup or Add CLI to PATH has put the folder on the PATH before.
    internal static bool SetUp
    {
        get
        {
            using var state = Registry.CurrentUser.OpenSubKey(StateKey);
            return state?.GetValue(SetUpName) is 1;
        }
    }

    // On first install, and when the user chooses Add CLI to PATH.
    internal static void Add(string folder)
    {
        bool changed = Change(value => PathList.Add(value, folder, Environment.ExpandEnvironmentVariables));
        using (var state = Registry.CurrentUser.CreateSubKey(StateKey, writable: true))
            state.SetValue(SetUpName, 1, RegistryValueKind.DWord);
        if (changed) Broadcast();
    }

    // On uninstall.
    internal static void Remove(string folder)
    {
        bool changed = Change(value => PathList.Remove(value, folder, Environment.ExpandEnvironmentVariables));
        bool empty;
        using (var state = Registry.CurrentUser.OpenSubKey(StateKey, writable: true))
        {
            state?.DeleteValue(SetUpName, throwOnMissingValue: false);
            empty = state is { ValueCount: 0, SubKeyCount: 0 };
        }
        if (empty) Registry.CurrentUser.DeleteSubKey(StateKey, throwOnMissingSubKey: false);
        if (changed) Broadcast();
    }

    // Rewrite the user PATH, keeping its value kind; false when it needed no change.
    private static bool Change(Func<string?, string?> edit)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key, writable: true);
        var value = key.GetValue(Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value is not (null or string)) throw new InvalidOperationException("The user PATH in the registry is not text.");
        var kind = value == null ? RegistryValueKind.ExpandString : key.GetValueKind(Name);
        if (edit((string?)value) is not { } next) return false;
        if (next.Length == 0) key.DeleteValue(Name);
        else key.SetValue(Name, next, kind);
        return true;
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

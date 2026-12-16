using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Draupnir;

// Edits to a PATH value that leave every other entry exactly as it was, unexpanded variables included.
internal static class PathList
{
    internal static (bool Found, string? MachineError) Lookup(Func<bool> user, Func<bool> machine)
    {
        if (user()) return (true, null);
        try { return (machine(), null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return (false, ex.Message);
        }
    }

    private static List<string> Entries(string? value)
    {
        if (value == null) return [];
        var entries = new List<string>();
        int start = 0;
        bool quoted = false;
        for (int i = 0; i < value.Length; ++i)
        {
            if (value[i] == '"') quoted = !quoted;
            if (quoted || value[i] != ';') continue;
            entries.Add(value[start..i]);
            start = i + 1;
        }
        if (quoted) throw new IOException("The PATH has an unmatched quotation mark. Check it in Environment Variables.");
        entries.Add(value[start..]);
        return entries;
    }

    internal static bool Contains(string? value, string folder, Func<string, string> expand) =>
        Entries(value).Any(entry => Same(entry, folder, expand));

    internal static string? Add(string? value, string folder, Func<string, string> expand)
    {
        if (folder.Length == 0 || folder.IndexOfAny([';', '"', '%']) >= 0)
            throw new InvalidOperationException("The install folder cannot be represented safely on PATH. Choose a folder without semicolons, quotes or percent signs.");
        if (Contains(value, folder, expand)) return null;
        if (string.IsNullOrEmpty(value)) return folder;
        return value.EndsWith(';') ? value + folder : value + ";" + folder;
    }

    // Only the exact entry we added, never another spelling or an ambiguous duplicate.
    internal static string? Remove(string? value, string folder, Func<string, string> expand, bool trailing = false)
    {
        var entries = Entries(value);
        if (!entries.Contains(folder) || entries.Count(entry => Same(entry, folder, expand)) != 1) return null;
        if (trailing && entries[^1] == folder) entries[^1] = "";
        else entries.Remove(folder);
        return string.Join(';', entries);
    }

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

// Setup records an exact entry only when this installation added one. The
// older SetUp flag alone never proves ownership. Pending broadcasts survive
// a crash or a hung listener independently of the registry value.
[SupportedOSPlatform("windows")]
internal static class CliPath
{
    private const string Key = "Environment", Name = "Path";
    private const string MachineKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";
    private const string StateKey = @"Software\Draupnir.Paste", SetUpName = "CliPathSetUp",
        Entry = "CliPathEntry", Pending = "CliPathBroadcast";

    private sealed record PathValue(string? Text, RegistryValueKind Kind)
    {
        internal string Expand(string text) => Kind == RegistryValueKind.ExpandString ? Environment.ExpandEnvironmentVariables(text) : text;
        internal bool Has(string folder) => PathList.Contains(Text, folder, Expand);
    }

    private static PathValue Read(RegistryKey? key)
    {
        var value = key?.GetValue(Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value == null) return new(null, RegistryValueKind.ExpandString);
        if (value is not string text || key!.GetValueKind(Name) is not (RegistryValueKind.ExpandString or RegistryValueKind.String))
            throw new IOException("The PATH in the registry is not text.");
        return new(text, key.GetValueKind(Name));
    }

    internal static (bool Found, string? MachineError) Listed(string folder)
    {
        using var user = Registry.CurrentUser.OpenSubKey(Key);
        return PathList.Lookup(() => Read(user).Has(folder), () =>
        {
            using var machine = Registry.LocalMachine.OpenSubKey(MachineKey);
            return Read(machine).Has(folder);
        });
    }

    internal static bool SetUp
    {
        get
        {
            using var state = Registry.CurrentUser.OpenSubKey(StateKey);
            return state?.GetValue(SetUpName) is 1;
        }
    }

    private static void Write(RegistryKey key, RegistryKey state, PathValue prior, string? next)
    {
        if (Read(key) != prior) throw new IOException("The PATH changed. Check it and try again.");
        state.SetValue(Pending, 1, RegistryValueKind.DWord);
        if (next == null) key.DeleteValue(Name);
        else key.SetValue(Name, next, prior.Kind);
        var actual = Read(key);
        if (actual.Text != next || next != null && actual.Kind != prior.Kind)
            throw new IOException("The PATH change could not be verified.");
    }

    internal static void Add(string folder, bool install = false)
    {
        using var state = Registry.CurrentUser.CreateSubKey(StateKey, writable: true);
        if ((!install || !SetUp) && !Listed(folder).Found)
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key, writable: true);
            var prior = Read(key);
            if (PathList.Add(prior.Text, folder, prior.Expand) is { } updated)
            {
                Write(key, state, prior, updated);
                string origin = prior.Text == null ? "missing" : prior.Text.EndsWith(';') ? "trailing" : "present";
                state.SetValue(Entry, new[] { folder, prior.Kind.ToString(), origin }, RegistryValueKind.MultiString);
            }
        }
        state.SetValue(SetUpName, 1, RegistryValueKind.DWord);
        RetryBroadcast();
    }

    internal static void Remove(string folder)
    {
        using var state = Registry.CurrentUser.OpenSubKey(StateKey, writable: true);
        if (state == null) return;
        if (state.GetValue(Entry) is string[] and [var owned, var kind, var origin])
        {
            if (!owned.Equals(folder, StringComparison.OrdinalIgnoreCase)) return;
            using var key = Registry.CurrentUser.OpenSubKey(Key, writable: true);
            var prior = Read(key);
            if (key != null && prior.Kind.ToString() == kind &&
                PathList.Remove(prior.Text, owned, prior.Expand, origin == "trailing") is { } next)
                Write(key, state, prior, next == "" && origin == "missing" ? null : next);
            state.DeleteValue(Entry);
        }
        state.DeleteValue(SetUpName, throwOnMissingValue: false);
        RetryBroadcast();
        if (state is { ValueCount: 0, SubKeyCount: 0 }) Registry.CurrentUser.DeleteSubKey(StateKey, throwOnMissingSubKey: false);
    }

    internal static void RetryBroadcast()
    {
        using var state = Registry.CurrentUser.OpenSubKey(StateKey, writable: true);
        if (state?.GetValue(Pending) is not 1) return;
        Broadcast();
        state.DeleteValue(Pending, throwOnMissingValue: false);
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

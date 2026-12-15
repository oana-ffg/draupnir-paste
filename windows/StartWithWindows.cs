using System;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Draupnir;

internal enum StartupState
{
    Unknown,
    Off,
    On,
    // The Run value starts another copy of Draupnir.
    OtherCopy,
    // Turned off on Task Manager's Startup apps page, which Draupnir never overrides.
    DisabledInTaskManager
}

// "Start with Windows": the HKCU Run value, read back from the registry rather than kept in settings.
internal static class StartWithWindows
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string Name = "Draupnir.Paste";

    // Only interpret known 12-byte StartupApproved layouts.
    internal static StartupState State(object? command, object? approval, string exe)
    {
        if (command == null) return StartupState.Off;
        if (command is not string text) return StartupState.Unknown;
        if (!string.Equals(text.Trim().Trim('"'), exe, StringComparison.OrdinalIgnoreCase)) return StartupState.OtherCopy;
        return approval switch
        {
            null or byte[] { Length: 12 } and [2 or 6, 0, 0, 0, ..] => StartupState.On,
            byte[] { Length: 12 } and [3 or 7, 0, 0, 0, ..] => StartupState.DisabledInTaskManager,
            _ => StartupState.Unknown
        };
    }

    internal static string Command(string exe) => '"' + exe + '"';

    internal sealed record Registration(StartupState State, string? Command);

    [SupportedOSPlatform("windows")]
    internal static Registration Read(string exe)
    {
        using var run = Registry.CurrentUser.OpenSubKey(Run);
        using var approved = Registry.CurrentUser.OpenSubKey(Approved);
        var command = run?.GetValue(Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return new(State(command, approved?.GetValue(Name), exe), command as string);
    }

    [SupportedOSPlatform("windows")]
    internal static bool LegacyShortcut()
    {
        foreach (var location in new[] { Environment.SpecialFolder.Startup, Environment.SpecialFolder.CommonStartup })
        {
            string folder = Environment.GetFolderPath(location);
            if (folder != "" && Directory.EnumerateFiles(folder, "Draupnir*.lnk").Any()) return true;
        }
        return false;
    }

    [SupportedOSPlatform("windows")]
    internal static Registration Set(bool on, string exe, Registration expected)
    {
        if (expected.State == StartupState.Unknown || Read(exe) != expected || !on && expected.State == StartupState.OtherCopy)
            throw new IOException("The startup entry changed or is not recognized. Review it in Startup apps.");
        using var run = Registry.CurrentUser.CreateSubKey(Run, writable: true);
        if (on) run.SetValue(Name, Command(exe), RegistryValueKind.String);
        else run.DeleteValue(Name, throwOnMissingValue: false);
        var result = Read(exe);
        if (result.Command != (on ? Command(exe) : null)) throw new IOException("The startup change could not be verified.");
        return result;
    }

    // On uninstall: remove the value only when it starts this copy.
    [SupportedOSPlatform("windows")]
    internal static void Remove(string exe)
    {
        var entry = Read(exe);
        if (entry.State is StartupState.On or StartupState.DisabledInTaskManager) Set(false, exe, entry);
    }
}

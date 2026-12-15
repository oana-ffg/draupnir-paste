using System;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Draupnir;

internal enum StartupState
{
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

    // command is the Run value, approval Task Manager's 12-byte switch for it: an odd first byte
    // (0x03, 0x07) means turned off there, an even one (0x02, 0x06) on.
    internal static StartupState State(object? command, object? approval, string exe)
    {
        if (command is not string text) return StartupState.Off;
        if (!string.Equals(text.Trim().Trim('"'), exe, StringComparison.OrdinalIgnoreCase)) return StartupState.OtherCopy;
        return approval is byte[] and [var flags, ..] && (flags & 1) == 1 ? StartupState.DisabledInTaskManager : StartupState.On;
    }

    internal static string Command(string exe) => '"' + exe + '"';

    [SupportedOSPlatform("windows")]
    internal static StartupState Read(string exe)
    {
        using var run = Registry.CurrentUser.OpenSubKey(Run);
        using var approved = Registry.CurrentUser.OpenSubKey(Approved);
        return State(run?.GetValue(Name), approved?.GetValue(Name), exe);
    }

    [SupportedOSPlatform("windows")]
    internal static void Set(bool on, string exe)
    {
        using var run = Registry.CurrentUser.CreateSubKey(Run, writable: true);
        if (on) run.SetValue(Name, Command(exe), RegistryValueKind.String);
        else run.DeleteValue(Name, throwOnMissingValue: false);
    }

    // On uninstall: remove the value only when it starts this copy.
    [SupportedOSPlatform("windows")]
    internal static void Remove(string exe)
    {
        if (Read(exe) is StartupState.On or StartupState.DisabledInTaskManager) Set(false, exe);
    }
}

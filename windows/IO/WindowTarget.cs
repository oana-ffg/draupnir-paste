using Microsoft.Win32.SafeHandles;
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// A window of another process that a paste goes into.
internal sealed record WindowTarget(nint Handle, uint Pid, string Name) : IPasteTarget
{
    private static readonly TimeSpan FocusWait = TimeSpan.FromMilliseconds(750);

    internal string Id => Name + "#" + Handle.ToInt64().ToString(CultureInfo.InvariantCulture);
    uint IPasteTarget.ProcessId => Pid;

    internal static WindowTarget? Foreground() => Find(GetForegroundWindow());

    // The window as a target, or null when it is none of ours and its process can be named.
    internal static WindowTarget? Find(nint handle)
    {
        if (handle == 0 || GetWindowThreadProcessId(handle, out uint pid) == 0 || pid == Environment.ProcessId) return null;
        return ProcessName(pid) is { } name ? new(handle, pid, name) : null;
    }

    // The executable name of a process, or null when Windows does not say.
    internal static string? ProcessName(uint pid)
    {
        using var process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        uint capacity = 32768;
        var path = new StringBuilder((int)capacity);
        return !process.IsInvalid && QueryFullProcessImageNameW(process, 0, path, ref capacity) ? Path.GetFileName(path.ToString()) : null;
    }

    // The process of a window, or 0.
    internal static uint ProcessOf(nint window) => GetWindowThreadProcessId(window, out uint pid) != 0 ? pid : 0;

    // A full-screen game, video or presentation, as Windows itself reports it for notifications.
    // Throws COMException when Windows cannot say.
    internal static bool FullscreenAppRunning()
    {
        Marshal.ThrowExceptionForHR(SHQueryUserNotificationState(out int state));
        return state is 2 or 3 or 4; // QUNS_BUSY, QUNS_RUNNING_D3D_FULL_SCREEN, QUNS_PRESENTATION_MODE
    }

    // Integrity level RID, or null when the token cannot be read.
    private static int? Integrity(nint process)
    {
        if (!OpenProcessToken(process, 8, out var token)) return null; // TOKEN_QUERY
        using (token)
        {
            GetTokenInformation(token, 25, 0, 0, out int size); // TokenIntegrityLevel
            if (size <= 0) return null;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, 25, buffer, size, out _)) return null;
                var sid = Marshal.ReadIntPtr(buffer);
                int index = Marshal.ReadByte(GetSidSubAuthorityCount(sid)) - 1;
                return Marshal.ReadInt32(GetSidSubAuthority(sid, index));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    // Windows drops synthetic input into a process with a higher integrity level without telling
    // anyone, so such a target, or one whose level cannot be read, is refused up front.
    private bool Elevated()
    {
        using var process = OpenProcess(0x1000, false, Pid);
        if (process.IsInvalid) return true;
        int? own = Integrity(GetCurrentProcess()), target = Integrity(process.DangerousGetHandle());
        return own == null || target == null || target > own;
    }

    public async Task FocusAsync(bool activate, CancellationToken token)
    {
        if (Elevated())
            throw new PasteRefusedException(PasteRefusal.Elevated, "The target window runs as administrator, so Draupnir cannot type into it.");
        if (activate) SetForegroundWindow(Handle);
        var clock = Stopwatch.StartNew();
        while (!Ready())
        {
            if (clock.Elapsed >= FocusWait)
                throw new PasteRefusedException(PasteRefusal.TargetChanged, "The target window is not in front, or a modifier key is held down.");
            await Task.Delay(15, token);
        }
    }

    public void Verify()
    {
        if (!Ready()) throw new PasteRefusedException(PasteRefusal.TargetChanged, "The target window changed, or a modifier key is held down.");
    }

    private bool Ready() => GetForegroundWindow() == Handle && ProcessOf(Handle) == Pid && Released();

    private static bool Released()
    {
        foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5b, 0x5c, 0x56 }) // Shift, Ctrl, Alt, both Windows keys, V
            if (GetAsyncKeyState(key) < 0) return false;
        return true;
    }

    // Ctrl+V with the key that types "v" in the target's keyboard layout, with matching scan codes
    // for apps that read those (terminals, remote desktops).
    public bool SendPaste()
    {
        nint layout = GetKeyboardLayout(GetWindowThreadProcessId(Handle, out _));
        short scan = VkKeyScanExW('v', layout);
        // No key types "v" without modifiers (a non-Latin layout): apps still map Ctrl+V to VK_V.
        ushort v = scan != -1 && (scan & 0xFF00) == 0 ? (ushort)(scan & 0xFF) : (ushort)0x56;
        const ushort control = 0x11;
        Input[] keys =
        [
            new(control, Scan(control, layout)), new(v, Scan(v, layout)),
            new(v, Scan(v, layout), up: true), new(control, Scan(control, layout), up: true)
        ];
        uint sent = SendInput((uint)keys.Length, keys, Marshal.SizeOf<Input>());
        if (sent == keys.Length) return true;
        // Release whatever went down, so no key stays held.
        Input[] release = sent switch { 1 => [keys[3]], 2 => [keys[2], keys[3]], 3 => [keys[3]], _ => [] };
        bool released = release.Length == 0 || SendInput((uint)release.Length, release, Marshal.SizeOf<Input>()) == release.Length;
        if (sent < 2)
            throw new PasteRefusedException(PasteRefusal.InputBlocked, released
                ? "Windows blocked the paste keystroke."
                : "Windows blocked the paste keystroke. If Ctrl seems stuck, press and release it.");
        return released;
    }

    private static ushort Scan(ushort key, nint layout) => (ushort)MapVirtualKeyExW(key, 0, layout); // MAPVK_VK_TO_VSC

    // INPUT contains an aligned union sized for MOUSEINPUT, even for keyboard events.
    [StructLayout(LayoutKind.Sequential)]
    private struct Input(ushort key, ushort scan, bool up = false)
    {
        public uint Type = 1; // INPUT_KEYBOARD
        public Payload Data = new() { Key = key, Scan = scan, Flags = up ? 2u : 0 }; // KEYEVENTF_KEYUP
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct Payload
    {
        [FieldOffset(0)] public ushort Key;
        [FieldOffset(2)] public ushort Scan;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(0)] public Mouse Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mouse { public int X, Y, Data, Flags, Time; public nint Extra; }

    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32")] private static extern nint GetKeyboardLayout(uint thread);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern short VkKeyScanExW(char character, nint layout);
    [DllImport("user32", ExactSpelling = true)] private static extern uint MapVirtualKeyExW(uint code, uint type, nint layout);
    [DllImport("shell32")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("kernel32")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref uint capacity);
    [DllImport("advapi32")] private static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32")] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int type, nint buffer, int size, out int required);
    [DllImport("advapi32")] private static extern nint GetSidSubAuthorityCount(nint sid);
    [DllImport("advapi32")] private static extern nint GetSidSubAuthority(nint sid, int index);
}

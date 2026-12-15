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

// A window of another process that a paste goes into: its handle, process and that process's
// start time, to detect reuse by a different process.
internal sealed class WindowTarget : IPasteTarget
{
    private static readonly TimeSpan FocusWait = TimeSpan.FromMilliseconds(750);
    private const ushort Control = 0x11, VKeyV = 0x56;
    private Input[]? keys;
    private ushort pasteKey = VKeyV;

    internal WindowTarget(nint handle, uint pid, string name, long started)
    {
        Handle = handle;
        Pid = pid;
        Name = name;
        Started = started;
    }

    internal nint Handle { get; }
    internal uint Pid { get; }
    internal string Name { get; }
    internal long Started { get; }
    // For an agent: false once the foreground changed at all since the request arrived.
    private Func<bool>? Unchanged { get; init; }

    internal string Id => Name + "#" + Handle.ToInt64().ToString(CultureInfo.InvariantCulture);
    uint IPasteTarget.ProcessId => Pid;

    internal bool Same(WindowTarget other) => Handle == other.Handle && Pid == other.Pid && Started == other.Started;

    // This target, refused as soon as unchanged reports any foreground change.
    internal WindowTarget Pinned(Func<bool> unchanged) => new(Handle, Pid, Name, Started) { Unchanged = unchanged };

    internal static WindowTarget? Foreground() => Find(GetForegroundWindow());

    // The window as a target, or null when it is one of ours or its process cannot be identified.
    internal static WindowTarget? Find(nint handle)
    {
        if (handle == 0 || GetWindowThreadProcessId(handle, out uint pid) == 0 || pid == Environment.ProcessId) return null;
        using var process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process.IsInvalid || !GetProcessTimes(process, out long created, out _, out _, out _)) return null;
        uint capacity = 32768;
        var path = new StringBuilder((int)capacity);
        return QueryFullProcessImageNameW(process, 0, path, ref capacity) ? new(handle, pid, Path.GetFileName(path.ToString()), created) : null;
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
        return FullscreenState(state);
    }

    // QUNS_BUSY also includes presentation settings. Quiet time is unrelated to full screen.
    internal static bool FullscreenState(int state) => state is 2 or 3 or 4;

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
    public bool Elevated()
    {
        using var process = OpenProcess(0x1000, false, Pid);
        if (ProcessOf(Handle) != Pid || process.IsInvalid ||
            !GetProcessTimes(process, out long started, out _, out _, out _) || started != Started) throw Changed();
        int? own = Integrity(GetCurrentProcess()), target = Integrity(process.DangerousGetHandle());
        if (own == null || target == null) throw Changed();
        return target > own;
    }

    public async Task FocusAsync(bool activate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (activate)
        {
            if (ProcessOf(Handle) != Pid || !StillStarted()) throw Changed();
            SetForegroundWindow(Handle);
        }
        // An agent's window must already be in front and stay there; only the keys may need a moment.
        else if (!InFront()) throw Changed();
        var clock = Stopwatch.StartNew();
        while (!Ready())
        {
            if (!activate && !InFront()) throw Changed();
            if (clock.Elapsed >= FocusWait)
                throw new PasteRefusedException(PasteRefusal.TargetChanged, "The target window is not in front, or a modifier key is held down.");
            await Task.Delay(15, token);
        }
    }

    public void Verify()
    {
        if (!Ready()) throw Changed();
    }

    private static PasteRefusedException Changed() =>
        new(PasteRefusal.TargetChanged, "The target window changed, or a modifier key is held down.");

    private bool InFront() => StillStarted() && ProcessOf(Handle) == Pid && GetForegroundWindow() == Handle && (Unchanged?.Invoke() ?? true);

    private bool StillStarted()
    {
        using var process = OpenProcess(0x1000, false, Pid);
        return !process.IsInvalid && GetProcessTimes(process, out long created, out _, out _, out _) && created == Started;
    }

    private bool Ready() => InFront() && Released();

    // No modifier, V or the key that types "v" in the target's layout may be down.
    private bool Released()
    {
        foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5b, 0x5c, VKeyV, pasteKey }) // Shift, Ctrl, Alt, both Windows keys, V
            if (GetAsyncKeyState(key) < 0) return false;
        return true;
    }

    // Ctrl+V with the key that types "v" in the target's keyboard layout, with matching scan codes
    // for apps that read those (terminals, remote desktops).
    public void PrepareInput()
    {
        nint layout = GetKeyboardLayout(GetWindowThreadProcessId(Handle, out _));
        short scan = VkKeyScanExW('v', layout);
        // No key types "v" without modifiers (a non-Latin layout): apps still map Ctrl+V to VK_V.
        pasteKey = scan != -1 && (scan & 0xFF00) == 0 ? (ushort)(scan & 0xFF) : VKeyV;
        keys =
        [
            new(Control, Scan(Control, layout)), new(pasteKey, Scan(pasteKey, layout)),
            new(pasteKey, Scan(pasteKey, layout), up: true), new(Control, Scan(Control, layout), up: true)
        ];
    }

    public bool SendPaste()
    {
        var input = keys ?? throw new InvalidOperationException("The paste keystroke was not prepared.");
        uint sent = SendInput((uint)input.Length, input, Marshal.SizeOf<Input>());
        if (sent == input.Length) return true;
        // Release whatever went down, so no key stays held. V never goes down a second time.
        Input[] release = sent switch { 1 => [input[3]], 2 => [input[2], input[3]], 3 => [input[3]], _ => [] };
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
    [DllImport("kernel32")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref uint capacity);
    [DllImport("advapi32")] private static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32")] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int type, nint buffer, int size, out int required);
    [DllImport("advapi32")] private static extern nint GetSidSubAuthorityCount(nint sid);
    [DllImport("advapi32")] private static extern nint GetSidSubAuthority(nint sid, int index);
}

using Microsoft.Win32.SafeHandles;
using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Draupnir;

internal sealed record WindowTarget(nint Handle, uint Pid, string Name)
{
    internal string Id => Name + "#" + Handle.ToInt64().ToString(CultureInfo.InvariantCulture);
    internal static WindowTarget Foreground() => Inspect(GetForegroundWindow());

    internal static WindowTarget Inspect(nint handle)
    {
        if (handle == 0 || GetWindowThreadProcessId(handle, out uint pid) == 0 || pid == Environment.ProcessId)
            throw new InvalidOperationException("No external target window available.");
        using var process = OpenProcess(0x1000, false, pid);
        uint capacity = 32768;
        var path = new StringBuilder((int)capacity);
        if (process.IsInvalid || !QueryFullProcessImageNameW(process, 0, path, ref capacity))
            throw new InvalidOperationException("Cannot verify the window owner.");
        return new(handle, pid, Path.GetFileName(path.ToString()));
    }

    internal static bool IsFullscreen()
    {
        nint window = GetForegroundWindow();
        if (window == 0 || window == GetShellWindow() || !GetWindowRect(window, out var rect)) return false;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        const uint nearest = 2;
        if (!GetMonitorInfoW(MonitorFromWindow(window, nearest), ref info))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        var screen = info.Bounds;
        return rect.Left <= screen.Left && rect.Top <= screen.Top &&
               rect.Right >= screen.Right && rect.Bottom >= screen.Bottom;
    }

    private static int Integrity(nint process)
    {
        const string failure = "Cannot verify window integrity.";
        if (!OpenProcessToken(process, 8, out var token)) throw new InvalidOperationException(failure);
        using (token)
        {
            GetTokenInformation(token, 25, 0, 0, out int size); // TokenIntegrityLevel
            if (size <= 0) throw new InvalidOperationException(failure);
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, 25, buffer, size, out _)) throw new InvalidOperationException(failure);
                var sid = Marshal.ReadIntPtr(buffer);
                int index = Marshal.ReadByte(GetSidSubAuthorityCount(sid)) - 1;
                return Marshal.ReadInt32(GetSidSubAuthority(sid, index));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    internal void Focus(bool activate, CancellationToken token)
    {
        using var process = OpenProcess(0x1000, false, Pid);
        if (process.IsInvalid || Integrity(process.DangerousGetHandle()) > Integrity(GetCurrentProcess()))
            throw new InvalidOperationException("Elevated target. Select Copy and paste manually.");
        if (activate) SetForegroundWindow(Handle);
        for (int attempt = 0; attempt < 50; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (GetForegroundWindow() == Handle && Released()) return;
            Thread.Sleep(15);
        }
        throw new InvalidOperationException("Target lost focus or modifier keys held.");
    }

    internal void Verify()
    {
        if (Foreground() != this || !Released())
            throw new InvalidOperationException("Target or keyboard state changed.");
    }

    private static bool Released()
    {
        foreach (int key in new[] { 0x10, 0x11, 0x12, 0x5b, 0x5c, 0x56 })
            if (GetAsyncKeyState(key) < 0) return false;
        return true;
    }

    internal static void SendPaste()
    {
        Input[] keys = [new(0x11), new(0x56), new(0x56, true), new(0x11, true)];
        uint sent = SendInput((uint)keys.Length, keys, Marshal.SizeOf<Input>());
        if (sent == keys.Length) return;
        if (sent is 1 or 2 or 3)
        {
            Input[] release = sent == 2 ? keys[2..] : keys[3..];
            if (SendInput((uint)release.Length, release, Marshal.SizeOf<Input>()) != release.Length)
                App.Report("Windows blocked key release. Release Ctrl and V manually.");
        }
        throw new InvalidOperationException("Windows blocked paste. Use Copy for manual paste.");
    }

    // INPUT contains an aligned union sized for MOUSEINPUT, even for keyboard events.
    [StructLayout(LayoutKind.Sequential)]
    private struct Input(ushort code, bool up = false)
    {
        public uint Type = 1;
        public Payload Data = new() { Key = code, Flags = up ? 2u : 0 };
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct Payload
    {
        [FieldOffset(0)] public ushort Key;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(0)] public Mouse Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mouse { public int X, Y, Data, Flags, Time; public nint Extra; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Bounds, Work; public uint Flags; }

    [DllImport("user32")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32", SetLastError = true)] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern nint GetShellWindow();
    [DllImport("user32")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("kernel32")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32")] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref uint capacity);
    [DllImport("advapi32")] private static extern bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32")] private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int type, nint buffer, int size, out int required);
    [DllImport("advapi32")] private static extern nint GetSidSubAuthorityCount(nint sid);
    [DllImport("advapi32")] private static extern nint GetSidSubAuthority(nint sid, int index);
}

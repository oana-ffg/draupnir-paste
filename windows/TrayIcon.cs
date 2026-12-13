using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Draupnir;

// Reuse the shelf's native message loop instead of loading a second UI framework.
internal sealed class TrayIcon : IDisposable
{
    private const int Callback = 0x8001; // WM_APP + 1
    private const uint Add = 0, Modify = 1, Delete = 2, SetVersion = 4;
    private const uint Message = 1, Icon = 2, Tip = 4, Info = 16, ShowTip = 128;
    private readonly uint taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private readonly Drawer drawer;
    private readonly HwndSource source;
    private readonly nint window;
    private readonly nint icon;

    internal TrayIcon(Drawer drawer)
    {
        this.drawer = drawer;
        window = new WindowInteropHelper(drawer).Handle;
        source = HwndSource.FromHwnd(window);
        if (taskbarCreated == 0 || ExtractIconExW(Environment.ProcessPath!, 0, 0, out icon, 1) != 1 || icon == 0)
            throw new InvalidOperationException("Could not load the tray icon.");
        source.AddHook(Receive);
        Register();
    }

    private NotifyData Data(uint flags) => new()
    {
        Size = Marshal.SizeOf<NotifyData>(), Window = window, Id = 1, Flags = flags,
        Callback = Callback, Icon = icon, Tip = "Draupnir Paste"
    };

    private void Register()
    {
        var data = Data(Message | Icon | Tip | ShowTip);
        data.Version = 4;
        // Explorer can also send TaskbarCreated after a DPI change when the icon still exists.
        if (!Shell_NotifyIconW(Add, ref data) && !Shell_NotifyIconW(Modify, ref data))
            MessageBox.Show("Tray icon unavailable. Use the shelf shortcut.", "Draupnir Paste");
        else if (!Shell_NotifyIconW(SetVersion, ref data))
            Warn("Keyboard activation of the tray icon is unavailable. Use the shelf shortcut.");
    }

    internal void Warn(string message)
    {
        var data = Data(Info);
        data.Title = "Draupnir Paste";
        data.Body = message;
        data.InfoFlags = 2; // NIIF_WARNING
        if (!Shell_NotifyIconW(Modify, ref data))
            MessageBox.Show(message, data.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private nint Receive(nint hwnd, int message, nint w, nint l, ref bool handled)
    {
        if (message == taskbarCreated) Register();
        if (message != Callback) return 0;
        handled = true;
        switch ((int)l & 0xffff)
        {
            case 0x0203: // WM_LBUTTONDBLCLK
            case 0x0401: // NIN_KEYSELECT
                drawer.Toggle();
                break;
            case 0x007b: // WM_CONTEXTMENU
            case 0x0205 when l == 0x0205: // Legacy WM_RBUTTONUP if version negotiation failed
                ShowMenu();
                break;
        }
        return 0;
    }

    private void ShowMenu()
    {
        var menu = CreatePopupMenu();
        try
        {
            if (menu == 0 || !AppendMenuW(menu, 0, 1, "Show shelf") ||
                !AppendMenuW(menu, 0, 2, "Pause or resume") || !AppendMenuW(menu, 0, 3, "Settings…") ||
                !AppendMenuW(menu, 0, 4, "Quit") || !GetCursorPos(out var point))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            SetForegroundWindow(window);
            const uint flags = 0x100 | 0x02; // TPM_RETURNCMD | TPM_RIGHTBUTTON
            int command = TrackPopupMenu(menu, flags, point.X, point.Y, 0, window, 0);
            PostMessageW(window, 0, 0, 0); // WM_NULL lets the next popup dismiss correctly.
            switch (command)
            {
                case 1: drawer.Toggle(); break;
                case 2: drawer.Pause(); break;
                case 3: drawer.Settings(); break;
                case 4:
                    drawer.Stop();
                    Application.Current.Shutdown();
                    break;
            }
        }
        catch (Win32Exception ex) { App.Report($"Could not open the tray menu. {ex.Message}"); }
        finally { if (menu != 0) DestroyMenu(menu); }
    }

    public void Dispose()
    {
        if (!source.IsDisposed) source.RemoveHook(Receive);
        var data = Data(0);
        Shell_NotifyIconW(Delete, ref data);
        DestroyIcon(icon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyData
    {
        public int Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Body;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [DllImport("shell32")] private static extern bool Shell_NotifyIconW(uint action, ref NotifyData data);
    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern uint ExtractIconExW(string file, int index, nint large, out nint small, uint count);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32", SetLastError = true)] private static extern nint CreatePopupMenu();
    [DllImport("user32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string label);
    [DllImport("user32", SetLastError = true)] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] private static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint owner, nint rect);
    [DllImport("user32")] private static extern bool PostMessageW(nint hwnd, int message, nint w, nint l);
    [DllImport("user32")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32")] private static extern bool DestroyIcon(nint icon);
}

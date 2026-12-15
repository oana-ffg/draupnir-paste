using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Draupnir;

// Reuse the shelf's native message loop instead of loading a second UI framework. The icon
// carries a badge while there are problems, and its menu lists them with their actions.
internal sealed class TrayIcon : IDisposable
{
    private const int Callback = 0x8001; // WM_APP + 1
    private const uint Add = 0, Modify = 1, Delete = 2, SetVersion = 4;
    private const uint Message = 1, Icon = 2, Tip = 4, Info = 16, ShowTip = 128;
    private const int MaxProblems = 8, ProblemBase = 100;
    private readonly uint taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private readonly Drawer drawer;
    private readonly HwndSource source;
    private readonly nint window;
    private readonly nint icon;
    private readonly nint badge;
    private string? feedback;

    internal void Feedback(string? message)
    {
        if (feedback == message) return;
        feedback = message;
        Update();
    }

    internal TrayIcon(Drawer drawer)
    {
        this.drawer = drawer;
        window = new WindowInteropHelper(drawer).Handle;
        source = HwndSource.FromHwnd(window);
        if (taskbarCreated == 0 || ExtractIconExW(Environment.ProcessPath!, 0, 0, out icon, 1) != 1 || icon == 0)
            throw new InvalidOperationException("Could not load the tray icon.");
        try { badge = Badge(icon); }
        catch (Win32Exception ex)
        {
            // The tooltip still counts the problems.
            App.Problems.Report("tray-badge", CoreCode.Error, "The tray icon cannot show a problem badge. " + ex.Message,
                App.Problems.Dismiss("tray-badge"));
        }
        source.AddHook(Receive);
        Register();
    }

    private NotifyData Data(uint flags)
    {
        int count = App.Problems.Current.Count;
        return new()
        {
            Size = Marshal.SizeOf<NotifyData>(), Window = window, Id = 1, Flags = flags, Callback = Callback,
            Icon = (count > 0 || feedback != null) && badge != 0 ? badge : icon,
            Tip = feedback != null ? "Draupnir Paste — " + feedback[..Math.Min(105, feedback.Length)] : count switch { 0 => "Draupnir Paste", 1 => "Draupnir Paste: 1 problem", _ => $"Draupnir Paste: {count} problems" }
        };
    }

    private void Register()
    {
        var data = Data(Message | Icon | Tip | ShowTip);
        data.Version = 4;
        // Explorer can also send TaskbarCreated after a DPI change when the icon still exists.
        if ((!Shell_NotifyIconW(Add, ref data) && !Shell_NotifyIconW(Modify, ref data)) ||
            !Shell_NotifyIconW(SetVersion, ref data))
        {
            App.Problems.Report("tray", CoreCode.Error, "The tray icon is unavailable. Use the drawer shortcut or retry.",
                new("Try again", () => { Register(); return System.Threading.Tasks.Task.CompletedTask; }));
            // The shortcut may be unavailable too. Always provide an independent way in.
            drawer.Dispatcher.InvokeAsync(() => { if (!Modal.Active) drawer.Settings(); });
        }
        else App.Problems.Clear("tray");
    }

    // Show the current problem count on the icon.
    internal void Update()
    {
        var data = Data(Icon | Tip | ShowTip);
        if (!Shell_NotifyIconW(Modify, ref data)) Register();
    }

    internal void Balloon(string message, bool warning)
    {
        var data = Data(Info | ShowTip);
        data.Title = "Draupnir Paste";
        data.Body = message.Length > 255 ? message[..254] + "…" : message;
        data.InfoFlags = (warning ? 2u : 1u) | 0x80; // NIIF_WARNING or NIIF_INFO, NIIF_RESPECT_QUIET_TIME
        if (!Shell_NotifyIconW(Modify, ref data))
        {
            App.Problems.Report("notification", CoreCode.Error, "Windows could not show a notification. " + message,
                App.Problems.Dismiss("notification"));
            Dialogs.Attention("Draupnir could not show a notification. Check Problems in Settings.");
        }
        else App.Problems.Clear("notification");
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
                if (Modal.Active) drawer.Toggle();
                else ShowMenu();
                break;
        }
        return 0;
    }

    [DllImport("user32")] private static extern bool EndMenu();
    private bool menuOpen, openAfterMenu;

    internal bool CloseMenuForShelf()
    {
        if (!menuOpen) return false;
        openAfterMenu = true;
        if (!EndMenu()) Dialogs.Attention("Close the tray menu to open the shelf.");
        return true;
    }

    private async void ShowMenu()
    {
        var problems = App.Problems.Current;
        var menu = CreatePopupMenu();
        int command;
        try
        {
            if (menu == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            for (int i = 0; i < Math.Min(problems.Count, MaxProblems); i++)
            {
                var problem = problems[i];
                string text = $"{problem.Code}: {problem.Text}";
                string label = text.Length > 110 ? text[..109] + "…" : text;
                if (problem.Action != null) label += "  →  " + problem.Action.Label;
                Append(menu, 0, ProblemBase + i, label.Replace("&", "&&"));
            }
            if (problems.Count > MaxProblems) Append(menu, 0, 3, $"{problems.Count - MaxProblems} more in Settings…");
            if (problems.Count > 0) Append(menu, 0x800, 0, null); // MF_SEPARATOR
            Append(menu, 0, 1, "Show shelf");
            Append(menu, 0, 2, App.Preferences.Paused ? "Resume capture" : "Pause capture");
            Append(menu, 0, 5, "Delete last item…");
            Append(menu, 0, 3, "Settings…");
            Append(menu, 0, 4, "Quit");
            if (!GetCursorPos(out var point)) throw new Win32Exception(Marshal.GetLastWin32Error());
            SetForegroundWindow(window);
            const uint flags = 0x100 | 0x02; // TPM_RETURNCMD | TPM_RIGHTBUTTON
            menuOpen = true;
            try { command = TrackPopupMenu(menu, flags, point.X, point.Y, 0, window, 0); }
            finally { menuOpen = false; }
            PostMessageW(window, 0, 0, 0); // WM_NULL lets the next popup dismiss correctly.
        }
        catch (Win32Exception ex)
        {
            Balloon($"Could not open the tray menu. {ex.Message}", warning: true);
            return;
        }
        finally { if (menu != 0) DestroyMenu(menu); }
        if (openAfterMenu || Modal.Active)
        {
            openAfterMenu = false;
            drawer.Toggle();
            return;
        }
        switch (command)
        {
            case 1: drawer.Toggle(); break;
            case 2: drawer.Pause(); break;
            case 3: drawer.Settings(); break;
            case 4: App.Quit(); break;
            case 5: drawer.DeleteLast(); break;
            case >= ProblemBase when command - ProblemBase < problems.Count:
                var chosen = problems[command - ProblemBase];
                if (chosen.Action == null) drawer.Settings();
                else await App.Problems.RunAsync(chosen);
                break;
        }
    }

    private static void Append(nint menu, uint flags, int id, string? label)
    {
        if (!AppendMenuW(menu, flags, (nuint)id, label)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    // The tray icon with a red dot in its lower right corner.
    private static nint Badge(nint baseIcon)
    {
        var source = Imaging.CreateBitmapSourceFromHIcon(baseIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        int width = source.PixelWidth, height = source.PixelHeight;
        double radius = Math.Max(3, width * 0.22);
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawImage(source, new Rect(0, 0, width, height));
            context.DrawEllipse(new SolidColorBrush(Color.FromRgb(0xE5, 0x3E, 0x3E)), new Pen(Brushes.White, 1),
                new Point(width - radius, height - radius), radius - 0.5, radius - 0.5);
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var png = new MemoryStream();
        encoder.Save(png);
        byte[] bytes = png.ToArray();
        // A PNG is a valid icon resource since Windows Vista; 0x00030000 is the icon format version.
        nint result = CreateIconFromResourceEx(bytes, (uint)bytes.Length, true, 0x00030000, width, height, 0);
        if (result == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        return result;
    }

    public void Dispose()
    {
        if (!source.IsDisposed) source.RemoveHook(Receive);
        var data = Data(0);
        Shell_NotifyIconW(Delete, ref data);
        DestroyIcon(icon);
        if (badge != 0) DestroyIcon(badge);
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
    private struct NativePoint { public int X, Y; }

    [DllImport("shell32")] private static extern bool Shell_NotifyIconW(uint action, ref NotifyData data);
    [DllImport("shell32", CharSet = CharSet.Unicode)] private static extern uint ExtractIconExW(string file, int index, nint large, out nint small, uint count);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32", SetLastError = true)] private static extern nint CreatePopupMenu();
    [DllImport("user32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string? label);
    [DllImport("user32", SetLastError = true)] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] private static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint owner, nint rect);
    [DllImport("user32")] private static extern bool PostMessageW(nint hwnd, int message, nint w, nint l);
    [DllImport("user32")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32", SetLastError = true)]
    private static extern nint CreateIconFromResourceEx(byte[] data, uint size, bool icon, uint version, int width, int height, uint flags);
}

using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Draupnir;

// A rectangle in physical pixels, as Win32 reports monitor work areas to a per-monitor DPI aware app.
internal readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    internal int Width => Right - Left;
    internal int Height => Bottom - Top;
}

// Where the drawer goes on a monitor: centred at the bottom of the work area, 94% of its width up
// to 1320 DIP, 324 DIP tall and 14 DIP above the bottom edge. Scale is the monitor DPI / 96.
internal static class DrawerPlacement
{
    internal const double MaxWidth = 1320, Height = 324, Margin = 14, Share = 0.94;

    internal static double Width(PixelRect work, double scale) => Math.Min(MaxWidth, Share * work.Width / scale);

    // The physical bounds of the drawer on the given work area.
    internal static PixelRect Bounds(PixelRect work, double scale)
    {
        int width = (int)Math.Round(Width(work, scale) * scale);
        int height = (int)Math.Round(Height * scale);
        int left = work.Left + (work.Width - width) / 2;
        int top = work.Bottom - height - (int)Math.Round(Margin * scale);
        return new(left, top, left + width, top + height);
    }

    internal static (int X, int Y) AttentionOrigin(PixelRect work, double scale)
    {
        int inset = (int)Math.Round(18 * scale);
        return (work.Left + inset, work.Top + inset);
    }

    internal static bool Exposed(nint handle, PixelRect bounds)
    {
        var centre = new NativePoint { X = bounds.Left + bounds.Width / 2, Y = bounds.Top + bounds.Height / 2 };
        return GetAncestor(WindowFromPoint(centre), 2) == handle; // GA_ROOT
    }

    [DllImport("user32")] private static extern nint WindowFromPoint(NativePoint point);
    [DllImport("user32")] private static extern nint GetAncestor(nint window, uint flags);

    // The work area and scale of the monitor under the mouse pointer.
    internal static (PixelRect Work, double Scale) PointerMonitor()
    {
        if (!GetCursorPos(out var point)) throw new Win32Exception(Marshal.GetLastWin32Error());
        nint monitor = MonitorFromPoint(point, 2); // MONITOR_DEFAULTTONEAREST
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(monitor, ref info)) throw new Win32Exception("Could not read the monitor work area.");
        int result = GetDpiForMonitor(monitor, 0, out uint dpi, out _); // MDT_EFFECTIVE_DPI
        if (result != 0) throw new Win32Exception(result);
        var work = info.Work;
        return (new PixelRect(work.Left, work.Top, work.Right, work.Bottom), dpi / 96.0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Bounds, Work; public uint Flags; }

    [DllImport("user32", SetLastError = true)] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32")] private static extern nint MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("user32")] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("shcore")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);
}

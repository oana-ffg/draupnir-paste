using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// A message-only window on its own thread. It owns everything this app puts on the clipboard and
// listens for clipboard changes. Its thread only pumps messages and runs short clipboard work,
// so it can always answer WM_RENDERFORMAT while a paste waits; nothing on it sleeps.
[SupportedOSPlatform("windows")]
internal sealed class ClipboardWindow : IClipboardSystem
{
    private const uint WmDestroy = 0x0002, WmClose = 0x0010, WmRenderFormat = 0x0305, WmRenderAllFormats = 0x0306,
        WmDestroyClipboard = 0x0307, WmClipboardUpdate = 0x031D, WmWork = 0x8002;
    private readonly ClipboardQueue work;
    private readonly TaskCompletionSource<nint> created = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly WindowProcedure procedure;
    private readonly Thread thread;
    private readonly Action<Exception> failed;
    private volatile bool closing;

    // Raised on the clipboard thread after the clipboard changed.
    public event Action? Changed;
    // The current content this app put on the clipboard; clipboard thread only.
    public IClipboardOwner? Owner { get; set; }
    internal nint Handle { get; }

    internal ClipboardWindow(Action<Exception> failed)
    {
        this.failed = failed;
        work = new ClipboardQueue(() => PostMessageW(Handle, WmWork, 0, 0));
        procedure = Receive; // The delegate must outlive the window.
        thread = new Thread(Run) { IsBackground = true, Name = "Draupnir clipboard" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Handle = created.Task.GetAwaiter().GetResult();
    }

    private void Run()
    {
        nint window;
        try
        {
            nint instance = GetModuleHandleW(null);
            var type = new WindowClass
            {
                Size = Marshal.SizeOf<WindowClass>(), Procedure = Marshal.GetFunctionPointerForDelegate(procedure),
                Instance = instance, ClassName = "Draupnir.Clipboard." + Guid.NewGuid().ToString("N")
            };
            if (RegisterClassExW(ref type) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            window = CreateWindowExW(0, type.ClassName, "", 0, 0, 0, 0, 0, -3, 0, instance, 0); // HWND_MESSAGE
            if (window == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!AddClipboardFormatListener(window)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch (Win32Exception ex)
        {
            created.SetException(ex);
            return;
        }
        created.SetResult(window);
        int result;
        while ((result = GetMessageW(out var message, 0, 0, 0)) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessageW(ref message);
        }
        var reason = new ClipboardStoppedException(result < 0
            ? $"The clipboard message loop failed (error {Marshal.GetLastPInvokeError()})."
            : "The clipboard window closed.");
        work.Stop(reason);
        if (!closing || result < 0) failed(reason);
    }

    public Task<T> InvokeAsync<T>(Func<T> action, CancellationToken token) => work.InvokeAsync(action, token);

    public uint Sequence => NativeClipboard.Sequence;
    public nint OwnerWindow => NativeClipboard.Owner;
    public bool Owned => NativeClipboard.Owner == Handle;
    public bool InUse => NativeClipboard.InUse;
    public uint Register(string name) => NativeClipboard.Register(name);
    public uint[] FormatIds() => NativeClipboard.FormatIds();
    public bool TryOpen() => NativeClipboard.TryOpen(Handle);
    public bool Close() => NativeClipboard.Close();
    public void Empty() => NativeClipboard.Empty();
    public void Set(uint format, byte[]? data) => NativeClipboard.Set(format, data);
    public List<(uint Format, string? Name)> Formats() => NativeClipboard.Formats();
    public FormatRead Read(uint format, long limit) => NativeClipboard.Read(format, limit);

    private nint Receive(nint window, uint message, nint wParam, nint lParam)
    {
        // An exception must never unwind through the native message loop.
        try
        {
            switch (message)
            {
                case WmWork:
                    work.Drain();
                    return 0;
                case WmClipboardUpdate:
                    Changed?.Invoke();
                    return 0;
                case WmRenderFormat:
                    Owner?.Render((uint)wParam);
                    return 0;
                case WmRenderAllFormats:
                    Owner?.RenderAll();
                    return 0;
                case WmDestroyClipboard:
                    IClipboardSystem.RetireIfDisplaced(this);
                    return 0;
                case WmClose:
                    if (!RemoveClipboardFormatListener(window)) failed(new Win32Exception(Marshal.GetLastWin32Error()));
                    if (!DestroyWindow(window)) failed(new Win32Exception(Marshal.GetLastWin32Error()));
                    return 0;
                case WmDestroy:
                    work.Stop(new ClipboardStoppedException("The clipboard window was destroyed."));
                    PostQuitMessage(0);
                    return 0;
            }
        }
        catch (Exception ex) { failed(ex); }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    // Close the window; Windows asks the current owner to render or clear its delayed formats first.
    public void Dispose()
    {
        if (closing) return;
        closing = true;
        work.Stop(new ClipboardStoppedException("Draupnir is closing its clipboard window."));
        if (!PostMessageW(Handle, WmClose, 0, 0)) failed(new Win32Exception(Marshal.GetLastWin32Error()));
        else if (!thread.Join(TimeSpan.FromSeconds(3))) failed(new TimeoutException("The clipboard window did not close."));
    }

    private delegate nint WindowProcedure(nint window, uint message, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public int Size;
        public uint Style;
        public nint Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
        public nint SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nint WParam, LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassExW(ref WindowClass type);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint extended, string type, string name, uint style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32", SetLastError = true)] private static extern bool DestroyWindow(nint window);
    [DllImport("user32")] private static extern nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32", SetLastError = true)] private static extern int GetMessageW(out Message message, nint window, uint min, uint max);
    [DllImport("user32")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32")] private static extern nint DispatchMessageW(ref Message message);
    [DllImport("user32", SetLastError = true)] private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32")] private static extern void PostQuitMessage(int code);
    [DllImport("user32", SetLastError = true)] private static extern bool AddClipboardFormatListener(nint window);
    [DllImport("user32", SetLastError = true)] private static extern bool RemoveClipboardFormatListener(nint window);
}

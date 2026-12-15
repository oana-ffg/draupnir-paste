using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// Receives the clipboard messages of whatever this app currently has on the clipboard. Called on
// the clipboard thread.
internal interface IClipboardOwner
{
    // WM_RENDERFORMAT: another app has the clipboard open and asks for this delayed format.
    void Render(uint format);
    // WM_RENDERALLFORMATS: the clipboard window is closing while it still owns delayed formats.
    void RenderAll();
    // The placement was displaced by an empty, by this app or another one.
    void Destroyed();
}

internal enum ReadStatus
{
    Data,
    // The format holds no bytes (an empty placeholder), and Windows reported no error.
    Empty,
    // The format is listed but its data cannot be read.
    Unreadable,
    // The data is larger than the caller allows.
    TooLarge
}

internal readonly record struct FormatRead(ReadStatus Status, byte[]? Data = null);

// The Win32 clipboard as ClipboardHost uses it (ClipboardWindow on Windows). The tests drive the
// clipboard transactions through an in-memory double of this interface.
internal interface IClipboardSystem : IDisposable
{
    // Raised on the clipboard thread after the clipboard changed.
    event Action? Changed;
    // What this app currently has on the clipboard; clipboard thread only.
    IClipboardOwner? Owner { get; set; }

    // WM_DESTROYCLIPBOARD carries no identity. A notification from an earlier
    // empty can arrive after this window has published another item. Our own
    // successful empties retire their exact predecessor in ClipboardHost.Write.
    static void RetireIfDisplaced(IClipboardSystem clipboard)
    {
        if (!clipboard.Owned) clipboard.Owner?.Destroyed();
    }

    // Run short clipboard work on the clipboard thread. The work does not start once token is
    // cancelled; work that has started runs to completion.
    Task<T> InvokeAsync<T>(Func<T> body, CancellationToken token);

    // Any thread.
    uint Sequence { get; }
    nint OwnerWindow { get; }
    // Whether this app's clipboard window owns the clipboard.
    bool Owned { get; }
    // Whether any app holds the clipboard open.
    bool InUse { get; }
    uint Register(string name);
    // Currently advertised IDs, including conversions Windows adds at close. No open or render.
    uint[] FormatIds();

    // Clipboard thread, with the clipboard open by TryOpen; Set also inside Render.
    bool TryOpen();
    bool Close();
    // Throws Win32Exception.
    void Empty();
    // A null data is offered with delayed rendering. Throws Win32Exception.
    void Set(uint format, byte[]? data);
    // The listed formats in clipboard order, with the names of registered formats.
    List<(uint Format, string? Name)> Formats();
    // CF_ENHMETAFILE is read as its metafile bits.
    FormatRead Read(uint format, long limit);
}

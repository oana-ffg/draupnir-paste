using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace Draupnir;

// Choose formats whose bytes can outlive their owner. ClipboardHost checks protection before
// reading any of them and installs its own exclusion markers on restore.
internal static class ClipboardFormats
{
    internal const uint Tiff = 6, Dib = 8, Unicode = 13, EnhancedMetafile = 14, Files = 15, DibV5 = 17;

    // Registered formats with which apps ask clipboard tools to leave a copy alone, and the one
    // that marks Draupnir's own paste offers.
    internal const string ExcludeName = "ExcludeClipboardContentFromMonitorProcessing", HistoryName = "CanIncludeInClipboardHistory",
        CloudName = "CanUploadToCloudClipboard", ViewerIgnoreName = "Clipboard Viewer Ignore", InjectedName = "agent-injected";

    internal static void CheckDelayed(uint format, bool advertised, int error)
    {
        if (!advertised)
            throw new Win32Exception(error, $"Windows did not list delayed clipboard format {format} (last error {error}).");
    }

    // Windows advertises synthesized alternatives when the writer closes the clipboard.
    // Count only missing IDs, never a later replacement of an existing format.
    // https://learn.microsoft.com/windows/win32/dataxchg/clipboard-formats#synthesized-clipboard-formats
    internal static void AddConversions(HashSet<uint> formats)
    {
        if (formats.Contains(Unicode) || formats.Contains(1) || formats.Contains(7))
            formats.UnionWith([1, 7, Unicode, 16]); // TEXT, OEMTEXT, UNICODETEXT, LOCALE
        if (formats.Contains(Dib) || formats.Contains(DibV5))
            formats.UnionWith([2, Dib, DibV5]); // BITMAP
        if (formats.Contains(EnhancedMetafile)) formats.Add(3); // METAFILEPICT
    }

    // Whether a format can be copied now and put back later.
    internal static bool Restorable(uint format, string? name)
    {
        if (format >= 0xC000) return name is not ("DataObject" or "Ole Private Data");
        // Memory formats: CF_TEXT, SYLK, DIF, TIFF, OEMTEXT, DIB, PENDATA, RIFF, WAVE, UNICODETEXT, HDROP,
        // LOCALE, DIBV5 and DSPTEXT, plus CF_ENHMETAFILE, copied through its bits. Skipped: the GDI
        // handles Windows re-creates from DIB and EMF data (CF_BITMAP, CF_METAFILEPICT, CF_PALETTE),
        // owner display and display formats, the private (0x200–0x2FF) and GDI object (0x300–0x3FF)
        // ranges, and anything else this list does not know.
        return format is 1 or 4 or 5 or Tiff or 7 or 8 or 10 or 11 or 12 or 13 or 14 or 15 or 16 or 17 or 0x81;
    }

    // Keep distinct DIB encodings. Offer the richer V5 representation first even when the
    // producer listed the older DIB first. The snapshot budget applies to both together.
    internal static List<uint> Plan(IEnumerable<(uint Format, string? Name)> formats)
    {
        var copy = formats.Where(entry => Restorable(entry.Format, entry.Name)).Select(entry => entry.Format).ToList();
        int older = copy.IndexOf(Dib), richer = copy.IndexOf(DibV5);
        if (older >= 0 && richer > older) (copy[older], copy[richer]) = (copy[richer], copy[older]);
        return copy;
    }
}

// Capture and foreign snapshots must reach the same decision before reading any content.
// Presence markers take precedence. Only a readable DWORD 1 opts into history or cloud.
internal sealed class ClipboardProtection(Func<string, uint> register)
{
    internal readonly uint Exclude = register(ClipboardFormats.ExcludeName);
    internal readonly uint History = register(ClipboardFormats.HistoryName);
    internal readonly uint Cloud = register(ClipboardFormats.CloudName);
    internal readonly uint Injected = register(ClipboardFormats.InjectedName);
    private readonly uint viewerIgnore = register(ClipboardFormats.ViewerIgnoreName);

    internal bool Marker(uint format) =>
        format == Exclude || format == History || format == Cloud || format == Injected || format == viewerIgnore;

    internal bool Protected(Func<uint, bool> available, Func<uint, long, FormatRead> read)
    {
        bool OptedOut(uint format) => available(format) &&
            (read(format, 16) is not { Status: ReadStatus.Data, Data: { Length: >= 4 } data } || BitConverter.ToUInt32(data) != 1);
        return available(Exclude) || available(Injected) || available(viewerIgnore) || OptedOut(History) || OptedOut(Cloud);
    }
}

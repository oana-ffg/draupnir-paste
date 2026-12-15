using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace Draupnir;

// How a paste treats each format on the clipboard it has to put back afterwards (appendix B of the
// review): copy every memory format verbatim, including other apps' markers, and skip formats that
// Windows synthesizes or that cannot outlive their owner. Restorability, not a list of known names.
internal static class ClipboardFormats
{
    internal const uint Dib = 8, Unicode = 13, EnhancedMetafile = 14, Files = 15, DibV5 = 17;

    // Registered formats with which apps ask clipboard tools to leave a copy alone, and the one
    // that marks Draupnir's own paste offers.
    internal const string ExcludeName = "ExcludeClipboardContentFromMonitorProcessing", HistoryName = "CanIncludeInClipboardHistory",
        CloudName = "CanUploadToCloudClipboard", ViewerIgnoreName = "Clipboard Viewer Ignore", InjectedName = "agent-injected";

    internal static void CheckDelayed(uint format, bool advertised, int error)
    {
        if (!advertised)
            throw new Win32Exception(error, $"Windows did not list delayed clipboard format {format} (last error {error}).");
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
        return format is 1 or 4 or 5 or 6 or 7 or 8 or 10 or 11 or 12 or 13 or 14 or 15 or 16 or 17 or 0x81;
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

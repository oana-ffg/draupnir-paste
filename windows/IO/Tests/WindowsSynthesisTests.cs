using System;
using System.Buffers.Binary;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

internal static partial class WindowsTests
{
    private const uint Ansi = 1, Bitmap = 2;

    // Windows decides which conversions appear and how far the sequence moves.
    // A strict refusal is safe only if the original formats really came back.
    private static async Task SynthesisAsync(ClipboardHost host, ClipboardHost reader, ClipboardData original,
        bool foreign, uint requested = ClipboardFormats.Unicode)
    {
        await (foreign ? reader : host).CopyAsync(original, false, null, default).Bounded("eager copy");
        var prior = await host.SnapshotAsync(Budget, default).Bounded("snapshot for synthesis");
        Check(prior.Unrestorable == null, "the synthetic clipboard can be restored");
        foreach (var (format, bytes) in original.Formats)
            Check(prior.Data.Formats.Any(item => item.Format == format && item.Data.AsSpan().StartsWith(bytes)),
                $"the snapshot preserved format {format}");

        await HostedPasteAsync(host, prior, requested, allowMismatch: true);
        await reader.LockedAsync(() =>
        {
            var ids = NativeClipboard.FormatIds();
            Console.WriteLine($"[clipboard] After helper requested={requested} observed={NativeClipboard.Sequence} formats=[{string.Join(",", ids)}]");
            Check(!ids.Contains(NativeClipboard.Protection.Injected) && ids.Contains(NativeClipboard.Protection.Exclude),
                "the protected restore replaced the delayed offer");
            foreach (var (format, bytes) in original.Formats)
            {
                var restored = NativeClipboard.Read(format, 64 * 1024L);
                Check(restored.Status == ReadStatus.Data && restored.Data.AsSpan().StartsWith(bytes),
                    $"the clipboard still contains the original format {format} bytes");
            }
            return true;
        }, Budget, default).Bounded("verify restored formats");
    }

    private static ClipboardData Picture()
    {
        // One opaque pixel, RGBA (3, 2, 1, 255), in both representations.
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGNgZmL8DwABGAEGZspmjgAAAABJRU5ErkJggg==");
        return new ConvertedImage(png, Dib.V5(1, 1, [1, 2, 3, 255])).Payload(NativeClipboard.Png);
    }

    private static ClipboardData Paletted()
    {
        // BITMAPINFOHEADER, 256 RGBQUADs and a DWORD-aligned scanline.
        var dib = new byte[40 + 256 * 4 + 4];
        BinaryPrimitives.WriteInt32LittleEndian(dib, 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14), 8);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(20), 4);
        for (int i = 0; i < 256; i++) dib.AsSpan(40 + i * 4, 3).Fill((byte)i);
        dib[^4] = 123;
        return new([(ClipboardFormats.Dib, dib)]);
    }

    private static ClipboardData Metafile()
    {
        var dc = CreateEnhMetaFileW(0, 0, 0, 0);
        Check(dc != 0, "create a memory-only metafile");
        bool drawn = Rectangle(dc, 0, 0, 16, 16);
        var file = CloseEnhMetaFile(dc);
        Check(file != 0, "close the metafile");
        try
        {
            uint length = GetEnhMetaFileBits(file, 0, null);
            Check(drawn && length is > 0 and <= 65536, "a small synthetic metafile");
            var bits = new byte[length];
            Check(GetEnhMetaFileBits(file, length, bits) == length, "read the metafile bits");
            return new([(ClipboardFormats.EnhancedMetafile, bits)]);
        }
        finally { Check(DeleteEnhMetaFile(file), "release the test metafile"); }
    }

    // Child process only. Request just the synthesized format, never the source
    // first. The clipboard owns every returned handle, including the HBITMAP.
    private static void CheckHelperRead(uint requested)
    {
        if (requested == Bitmap)
        {
            var handle = GetClipboardData(Bitmap);
            int size = Marshal.SizeOf<BitmapInfo>();
            Check(handle != 0 && GetObjectW(handle, size, out var bitmap) == size && bitmap.Width == 1 && bitmap.Height == 1,
                "received the synthesized 1x1 bitmap handle");
            return;
        }

        var read = NativeClipboard.Read(requested, 4096L);
        Check(read.Status == ReadStatus.Data, "GetClipboardData completed the WM_RENDERFORMAT round trip");
        var data = read.Data!;
        Check(requested switch
        {
            ClipboardFormats.Unicode => Content.DecodeText(data) == "Draupnir test: pasted",
            Ansi => data.AsSpan().StartsWith("Draupnir test: pasted\0"u8),
            ClipboardFormats.Dib => data.Length >= 44 && BitConverter.ToInt32(data, 4) == 1 && BitConverter.ToInt32(data, 8) == 1,
            _ => false
        }, "the helper received the expected synthetic data");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        internal int Type, Width, Height, WidthBytes;
        internal ushort Planes, BitsPerPixel;
        internal nint Bits;
    }

    [DllImport("user32")] private static extern nint GetClipboardData(uint format);
    [DllImport("gdi32", ExactSpelling = true)] private static extern int GetObjectW(nint handle, int size, out BitmapInfo data);
    [DllImport("gdi32", ExactSpelling = true)] private static extern nint CreateEnhMetaFileW(nint dc, nint path, nint bounds, nint description);
    [DllImport("gdi32")] private static extern bool Rectangle(nint dc, int left, int top, int right, int bottom);
    [DllImport("gdi32")] private static extern nint CloseEnhMetaFile(nint dc);
    [DllImport("gdi32")] private static extern uint GetEnhMetaFileBits(nint file, uint size, [Out] byte[]? data);
    [DllImport("gdi32")] private static extern bool DeleteEnhMetaFile(nint file);
}

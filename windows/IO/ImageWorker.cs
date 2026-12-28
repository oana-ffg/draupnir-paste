using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;

namespace Draupnir;

// Decodes untrusted images in a child process: capture (store, preview, then OCR), conversion to the
// formats ordinary apps paste, and previews for clips that arrived without one.
// Request: mode byte, kind byte, length-prefixed image bytes. Reply: length-prefixed parts.
internal static class ImageWorker
{
    private const byte Normalize = 1, Clipboard = 2, Preview = 3, Inspect = 4;
    private const int ThumbSide = 512, ThumbLimit = 96 * 1024;
    private static readonly TimeSpan ImageTime = TimeSpan.FromSeconds(15), OcrTime = TimeSpan.FromSeconds(20);

    // Send only the normalized primary frame to the parent. The parent stages it privately
    // before starting another worker on exactly those bytes for the optional work.
    internal static async Task<Content> NormalizeAsync(Content clip, Action<Exception> failed, CancellationToken stop)
    {
        using var worker = Launch(failed, stop);
        await worker.StartAsync(Normalize, clip, ImageTime);
        var kind = await worker.ReadAsync(1);
        var stored = await worker.ReadAsync(Content.MaxBlob);
        if (kind is not [2 or 4] || stored.Length == 0) throw new InvalidDataException("Invalid stored image.");
        await worker.FinishAsync();
        return new(ImagePolicy.InputKind(kind[0]), "", stored);
    }

    internal static async Task<ImageDetails> InspectAsync(Content still, Action<Exception> failed, CancellationToken stop)
    {
        using var worker = Launch(failed, stop);
        await worker.StartAsync(Inspect, still, ImageTime);
        var thumb = await worker.ReadAsync(ThumbLimit);
        worker.Extend(OcrTime);
        var text = await worker.ReadAsync(Content.MaxText);
        await worker.FinishAsync();
        return new(thumb.Length > 0 ? thumb : null, Content.Utf8.GetString(text));
    }

    // A stored image as optional PNG plus CF_DIBV5, for pasting and copying.
    internal static async Task<ConvertedImage> ConvertAsync(Content clip, Action<Exception> failed, CancellationToken stop)
    {
        using var worker = Launch(failed, stop);
        await worker.StartAsync(Clipboard, clip, ImageTime);
        var converted = new ConvertedImage(await worker.ReadAsync(Content.MaxBlob), await worker.ReadAsync(ImagePolicy.MaxDib));
        await worker.FinishAsync();
        return converted;
    }

    // A preview for an image that has none, or null when none fits in 96 KiB.
    internal static async Task<byte[]?> PreviewAsync(Content clip, Action<Exception> failed, CancellationToken stop)
    {
        using var worker = Launch(failed, stop);
        await worker.StartAsync(Preview, clip, ImageTime);
        var thumb = await worker.ReadAsync(ThumbLimit);
        await worker.FinishAsync();
        return thumb.Length > 0 ? thumb : null;
    }

    private static ImageProcess Launch(Action<Exception> failed, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Environment.ProcessPath!, "--ocr-worker")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        start.Environment["OMP_THREAD_LIMIT"] = "1";
        start.Environment.Remove("TESSDATA_PREFIX");
        var process = Process.Start(start) ?? throw new IOException("The image worker did not start.");
        return ImageProcess.Attach(process, failed, stop, WorkerJob.Attach);
    }

    // Child process only. No profile, clipboard, history key or temporary files.
    internal static async Task<int> RunAsync()
    {
        try
        {
            using var input = Console.OpenStandardInput();
            int mode = input.ReadByte();
            string kind = ImagePolicy.InputKind(input.ReadByte());
            // Reserve room for the BMP header instead of copying up to 256 MiB of pixels.
            int reserve = kind == "dib" ? Content.BitmapHeaderSize : 0;
            byte[] data = await ImageProcess.ReadBytesAsync(input, kind == "dib" ? ImagePolicy.InputLimit : ImagePolicy.EncodedLimit,
                CancellationToken.None, reserve);
            if (kind == "dib") Content.BitmapHeader(data.AsSpan(reserve)).CopyTo(data, 0);

            var request = new Request(mode, ImagePolicy.KindCode(kind), mode == Inspect && Identity.HasIdentity() ? 1 : 0,
                (uint)Content.MaxBitmapPixels, ImagePolicy.MaxPixels, Content.MaxBlob, ThumbSide, ThumbLimit, Content.MaxText);
            return await Task.Run(() => ProcessJob(request, data));
        }
        catch (Exception ex)
        {
            // Keep clipboard data and decoded text out of diagnostics.
            Console.Error.WriteLine($"Image worker failed ({ex.GetType().Name}).");
            return 1;
        }
    }

    // Mirrors native/src/image.rs. The native worker owns each slice only
    // for the duration of this callback. No exception may cross the ABI.
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Request(int Mode, int Kind, int Identity, uint InputPixels, uint Pixels,
        uint Blob, uint ThumbnailSide, uint ThumbnailBytes, uint Text);

    private enum Part { Bytes, Bgra, LocalOcr }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate int Emit(Part part, byte* data, int length, int width, int height);

    [DefaultDllImportSearchPaths(WinRt.Search)]
    [DllImport(WinRt.Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int process_image(in Request request, byte[] input, int length, Emit emit);

    private static unsafe int ProcessJob(Request request, byte[] data)
    {
        using var output = Console.OpenStandardOutput();
        Exception? failure = null;
        int Send(Part part, byte* pointer, int length, int width, int height)
        {
            try
            {
                var bytes = new ReadOnlySpan<byte>(pointer, length);
                switch (part)
                {
                    case Part.Bytes: break;
                    case Part.Bgra:
                        bytes = Dib.V5(width, height, bytes);
                        break;
                    case Part.LocalOcr:
                        bytes = Content.Utf8.GetBytes(LocalOcr.Read(bytes.ToArray()));
                        if (bytes.Length > Content.MaxText) throw new InvalidDataException("OCR text exceeds the limit.");
                        break;
                    default: throw new InvalidDataException("Unknown image reply.");
                }
                output.Write(BitConverter.GetBytes(bytes.Length));
                output.Write(bytes);
                output.Flush();
                return 0;
            }
            catch (Exception ex)
            {
                failure = ex;
                return 1;
            }
        }

        int result = process_image(in request, data, data.Length, Send);
        if (failure != null) throw new IOException("Image processing failed.", failure);
        Marshal.ThrowExceptionForHR(result);
        return result;
    }

    // Exercise DIB capture, the IPC stream, real OCR, previews and the paste conversion without
    // touching the user's desktop, profile or clipboard. Run against unpackaged output.
    internal static async Task<int> TestAsync()
    {
        var image = new DrawingVisual();
        using (var context = image.RenderOpen())
        {
            context.DrawRectangle(Brushes.White, null, new Rect(0, 0, 800, 170));
            context.DrawText(new FormattedText("Draupnir 4826", CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface("Arial"), 64, Brushes.Black, 1), new Point(40, 32));
        }
        var bitmap = new Imaging.RenderTargetBitmap(800, 170, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(image);
        var encoder = new Imaging.BmpBitmapEncoder();
        encoder.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        void Failed(Exception ex) => Console.Error.WriteLine("Stopping the image worker failed: " + ex.Message);
        var tiff = new Imaging.TiffBitmapEncoder();
        tiff.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
        using var encoded = new MemoryStream();
        tiff.Save(encoded);
        var jpeg = new Imaging.JpegBitmapEncoder();
        jpeg.Frames.Add(Imaging.BitmapFrame.Create(bitmap));
        using var photo = new MemoryStream();
        jpeg.Save(photo);
        var normalized = await NormalizeAsync(new Content("jpeg", "", photo.ToArray()), Failed, CancellationToken.None);
        if (normalized.Kind != "jpeg" || ImageHeader.Size(normalized.Data!) is not (800, 170)) return 17;
        try
        {
            await NormalizeAsync(new Content("png", "", photo.ToArray()), Failed, CancellationToken.None);
            return 18;
        }
        catch (IOException ex) when (ex.Message.Contains("does not match", StringComparison.Ordinal)) { /* Expected codec rejection. */ }
        var page = await NormalizeAsync(new Content("tiff", "", encoded.ToArray()), Failed, CancellationToken.None);
        if (page.Kind != "png" || ImageHeader.Size(page.Data!) is not (800, 170)) return 16;
        var captured = await NormalizeAsync(new Content("dib", "", stream.ToArray()[14..]), Failed, CancellationToken.None);
        var details = await InspectAsync(captured, Failed, CancellationToken.None);
        if (!details.Ocr.Contains("4826") || captured.Kind != "png" || details.Thumb is not { } thumb ||
            ImageHeader.Size(thumb) is not (512, _)) return 10;
        var again = await NormalizeAsync(captured, Failed, CancellationToken.None);
        if (!details.Ocr.Contains("Draupnir", StringComparison.OrdinalIgnoreCase) || ImageHeader.Size(again.Data!) is not (800, 170)) return 11;
        // An 8x8, two-frame APNG (red, green) with an ancillary tEXt comment.
        var animated = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAGnRFWHRDb21tZW50AHN5bnRoZXRpYy1tZXRhZGF0YYlZpssAAAAIYWNUTAAAAAIAAAAA842TcAAAABpmY1RMAAAAAAAAAAgAAAAIAAAAAAAAAAAAAQABAAD+G1WDAAAAEklEQVR4nGP4z8CAFWEXHbQSACj/P8Fu7N9hAAAAGmZjVEwAAAABAAAACAAAAAgAAAAAAAAAAAABAAEAAGVov1cAAAAUZmRBVAAAAAJ4nGNg+M+AHQ0tCQDpMD/Bl5L9DgAAAABJRU5ErkJggg==");
        var still = await NormalizeAsync(new Content("png", "", animated), Failed, CancellationToken.None);
        if (still.Data.AsSpan().IndexOf("synthetic-metadata"u8) >= 0 ||
            still.Data.AsSpan().IndexOf("acTL"u8) >= 0 || ImageHeader.Size(still.Data!) is not (8, 8)) return 14;
        var primary = await ConvertAsync(still, Failed, CancellationToken.None);
        if (primary.Dib[124] != 0 || primary.Dib[125] != 0 || primary.Dib[126] != 255) return 15;
        var converted = await ConvertAsync(captured, Failed, CancellationToken.None);
        if (ImageHeader.Size(converted.Png) is not (800, 170) || converted.Dib.Length != 124 + 800 * 170 * 4) return 12;
        return await PreviewAsync(captured, Failed, CancellationToken.None) is { } preview && ImageHeader.Size(preview) is (512, _) ? 0 : 13;
    }
}

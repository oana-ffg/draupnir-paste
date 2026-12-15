using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Draupnir;

// A copied image as it is stored: at most 24 megapixels and 25 MiB, with a preview of at most
// 512 px and 96 KiB when one fits. Ocr is null when the text could not be read.
internal sealed record CapturedImage(Content Image, byte[]? Thumb, string? Ocr, string? OcrFailure);

// Decodes untrusted images in a child process: capture (store, preview, then OCR), conversion to the
// formats ordinary apps paste, and previews for clips that arrived without one.
// Request: mode byte, kind byte, length-prefixed image bytes. Reply: length-prefixed parts.
internal static class ImageWorker
{
    private const byte Capture = 1, Clipboard = 2, Preview = 3;
    private const int ThumbSide = 512, ThumbLimit = 96 * 1024, InputLimit = 256 * 1024 * 1024 + 128;
    private static readonly TimeSpan ImageTime = TimeSpan.FromSeconds(15), OcrTime = TimeSpan.FromSeconds(20);
    private static readonly string[] Kinds = ["", "dib", "png", "webp", "jpeg"];

    private static byte KindCode(string kind) => Array.IndexOf(Kinds, kind) is var code and > 0
        ? (byte)code
        : throw new InvalidDataException($"Images of kind {kind} cannot be read.");

    // Store first: the image and its preview arrive before OCR, and an OCR failure or timeout
    // still returns the image.
    internal static async Task<CapturedImage> CaptureAsync(Content clip, Action<Exception> failed, CancellationToken stop)
    {
        using var worker = new Worker(failed, stop);
        await worker.StartAsync(Capture, clip, ImageTime);
        var kind = await worker.ReadAsync(1);
        var stored = await worker.ReadAsync(Content.MaxBlob);
        var thumb = await worker.ReadAsync(ThumbLimit);
        var image = new Content(Kinds[kind is [var code and >= 2 and <= 4] ? code : throw new InvalidDataException("Unknown stored image kind.")], "", stored);
        worker.Extend(OcrTime);
        try
        {
            var text = await worker.ReadAsync(Content.MaxText);
            await worker.FinishAsync();
            return new(image, thumb.Length > 0 ? thumb : null, Content.Utf8.GetString(text), null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return new(image, thumb.Length > 0 ? thumb : null, null, worker.TimedOut ? "Reading its text took too long." : ex.Message);
        }
    }

    // A stored image as PNG plus CF_DIBV5, for pasting and copying.
    internal static async Task<ConvertedImage> ConvertAsync(Content clip, Action<Exception> failed, CancellationToken stop)
    {
        using var worker = new Worker(failed, stop);
        await worker.StartAsync(Clipboard, clip, ImageTime);
        var converted = new ConvertedImage(await worker.ReadAsync(Content.MaxBlob), await worker.ReadAsync(ImagePolicy.MaxDib));
        await worker.FinishAsync();
        return converted;
    }

    // A preview for an image that has none, or null when none fits in 96 KiB.
    internal static async Task<byte[]?> PreviewAsync(Content clip, Action<Exception> failed, CancellationToken stop)
    {
        using var worker = new Worker(failed, stop);
        await worker.StartAsync(Preview, clip, ImageTime);
        var thumb = await worker.ReadAsync(ThumbLimit);
        await worker.FinishAsync();
        return thumb.Length > 0 ? thumb : null;
    }

    // One worker process. Windows process streams can block inside a synchronous pipe read even
    // after cancellation, so a deadline kills the process, which releases the read. Running past the
    // deadline fails with IOException; stop cancels with OperationCanceledException.
    private sealed class Worker(Action<Exception> failed, CancellationToken stop) : IDisposable
    {
        private Process? process;
        private IDisposable? job;
        private CancellationTokenSource? deadline;
        private CancellationTokenRegistration kill;

        private Process Running => process ?? throw new InvalidOperationException("The image worker is not running.");

        internal bool TimedOut => deadline!.IsCancellationRequested && !stop.IsCancellationRequested;

        internal async Task StartAsync(byte mode, Content clip, TimeSpan time)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!, "--ocr-worker")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true
            };
            start.Environment["OMP_THREAD_LIMIT"] = "1";
            start.Environment.Remove("TESSDATA_PREFIX");
            process = Process.Start(start) ?? throw new IOException("The image worker did not start.");
            job = WorkerJob.Attach(process);
            deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
            deadline.CancelAfter(time);
            kill = deadline.Token.Register(Kill);
            var input = process.StandardInput.BaseStream;
            var bytes = clip.Data ?? throw new InvalidDataException("The image has no data.");
            try
            {
                await input.WriteAsync(new[] { mode, KindCode(clip.Kind) }, deadline.Token);
                await input.WriteAsync(BitConverter.GetBytes(bytes.Length), deadline.Token);
                await input.WriteAsync(bytes, deadline.Token);
                process.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException && TimedOut) { throw TooSlow(); }
        }

        // Allow more time for the next reply part.
        internal void Extend(TimeSpan time) => deadline!.CancelAfter(time);

        // The next reply part. When the worker stops early, its exit code says why.
        internal async Task<byte[]> ReadAsync(int cap)
        {
            try
            {
                try { return await ReadBytesAsync(Running.StandardOutput.BaseStream, cap, deadline!.Token); }
                catch (EndOfStreamException)
                {
                    await Running.WaitForExitAsync(deadline!.Token);
                    throw new IOException(Running.ExitCode switch
                    {
                        2 or 3 => "The image is too large.",
                        4 => "The image data does not match its format.",
                        _ => $"The image could not be read (exit code {Running.ExitCode})."
                    });
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException && TimedOut) { throw TooSlow(); }
        }

        internal async Task FinishAsync()
        {
            try { await Running.WaitForExitAsync(deadline!.Token); }
            catch (OperationCanceledException) when (TimedOut) { throw TooSlow(); }
            if (Running.ExitCode != 0) throw new IOException($"The image worker failed (exit code {Running.ExitCode}).");
        }

        private static IOException TooSlow() => new("Reading the image took too long.");

        private void Kill()
        {
            try { process?.Kill(); }
            catch (InvalidOperationException) when (process is { HasExited: true }) { return; }
            catch (Exception ex) { failed(ex); }
        }

        public void Dispose()
        {
            kill.Dispose();
            if (job != null) job.Dispose();
            else if (process is { HasExited: false }) Kill();
            process?.Dispose();
            deadline?.Dispose();
        }
    }

    private static async Task<byte[]> ReadBytesAsync(Stream stream, int cap, CancellationToken token)
    {
        byte[] prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, token);
        int size = BitConverter.ToInt32(prefix);
        if (size < 0 || size > cap) throw new InvalidDataException("A worker message exceeds its limit.");
        byte[] data = new byte[size];
        await stream.ReadExactlyAsync(data, token);
        return data;
    }

    // Child process only. No profile, clipboard, history key or temporary files.
    internal static async Task<int> RunAsync()
    {
        try
        {
            using var input = Console.OpenStandardInput();
            int mode = input.ReadByte(), kind = input.ReadByte();
            byte[] data = await ReadBytesAsync(input, InputLimit, CancellationToken.None);
            if (kind == 1) data = Content.WrapBitmap(data);
            else if (kind is not (2 or 3 or 4) || data.Length > InputLimit - 128) return 2;

            using var stream = new MemoryStream(data).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || (ulong)decoder.PixelWidth * decoder.PixelHeight > Content.MaxBitmapPixels) return 3;
            var expected = kind switch
            {
                1 => BitmapDecoder.BmpDecoderId, 2 => BitmapDecoder.PngDecoderId, 3 => BitmapDecoder.WebpDecoderId, _ => BitmapDecoder.JpegDecoderId
            };
            if (decoder.DecoderInformation.CodecId != expected) return 4;
            using var stdout = Console.OpenStandardOutput();
            async Task Send(params byte[][] parts)
            {
                foreach (var bytes in parts)
                {
                    await stdout.WriteAsync(BitConverter.GetBytes(bytes.Length));
                    await stdout.WriteAsync(bytes);
                }
                await stdout.FlushAsync();
            }
            switch (mode)
            {
                case Capture:
                    var (storedKind, stored) = await StoreAsync(decoder, kind);
                    await Send([storedKind], stored);
                    using (var still = new MemoryStream(stored).AsRandomAccessStream())
                    {
                        var saved = await BitmapDecoder.CreateAsync(still);
                        await Send(await ThumbAsync(saved));
                        await Send(await RecognizeAsync(saved));
                    }
                    break;
                case Clipboard:
                    var (png, dib) = await ConvertAsync(decoder);
                    await Send(png, dib);
                    break;
                case Preview:
                    await Send(await ThumbAsync(decoder));
                    break;
                default:
                    return 5;
            }
            return 0;
        }
        catch (Exception ex)
        {
            // Keep clipboard data and decoded text out of diagnostics.
            Console.Error.WriteLine($"Image worker failed ({ex.GetType().Name}).");
            return 1;
        }
    }

    private static Task<SoftwareBitmap> DecodeAsync(BitmapDecoder decoder, double scale, BitmapAlphaMode alpha)
    {
        var (width, height) = ImagePolicy.Size(decoder.PixelWidth, decoder.PixelHeight, scale);
        var transform = new BitmapTransform { ScaledWidth = width, ScaledHeight = height, InterpolationMode = BitmapInterpolationMode.Fant };
        return decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, alpha, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage).AsTask();
    }

    private static double Scale(BitmapDecoder decoder) =>
        Math.Min(1, Math.Sqrt(ImagePolicy.MaxPixels / ((double)decoder.PixelWidth * decoder.PixelHeight)));

    private static async Task<(byte Kind, byte[] Data)> StoreAsync(BitmapDecoder decoder, int kind)
    {
        using var bitmap = await DecodeAsync(decoder, Scale(decoder), BitmapAlphaMode.Straight);
        return await ImagePolicy.StillAsync(kind == 4, jpeg => jpeg
            ? EncodeAsync(bitmap, BitmapEncoder.JpegEncoderId, 0.9)
            : EncodeAsync(bitmap, BitmapEncoder.PngEncoderId, boundedPng: true));
    }

    // A preview of at most 512 px: PNG, or JPEG when that is smaller than 96 KiB; empty when neither fits.
    private static async Task<byte[]> ThumbAsync(BitmapDecoder decoder)
    {
        double scale = Math.Min(1, ThumbSide / (double)Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        using var bitmap = await DecodeAsync(decoder, scale, BitmapAlphaMode.Straight);
        foreach (var (codec, quality) in new[] { (BitmapEncoder.PngEncoderId, 0d), (BitmapEncoder.JpegEncoderId, 0.8), (BitmapEncoder.JpegEncoderId, 0.6) })
        {
            var thumb = await EncodeAsync(bitmap, codec, quality);
            if (thumb.Length <= ThumbLimit) return thumb;
        }
        return [];
    }

    private static async Task<byte[]> RecognizeAsync(BitmapDecoder decoder)
    {
        var engine = Identity.HasIdentity() ? OcrEngine.TryCreateFromUserProfileLanguages() : null;
        uint cap = engine == null ? 4096 : Math.Min(4096, OcrEngine.MaxImageDimension);
        using var bitmap = await DecodeAsync(decoder, Math.Min(1d, cap / (double)Math.Max(decoder.PixelWidth, decoder.PixelHeight)), BitmapAlphaMode.Ignore);
        string recognized = engine == null
            ? LocalOcr.Read(await EncodeAsync(bitmap, BitmapEncoder.PngEncoderId))
            : string.Join("\n", (await engine.RecognizeAsync(bitmap)).Lines.Select(line => line.Text));
        var text = Content.Utf8.GetBytes(recognized);
        return text.Length <= Content.MaxText ? text : throw new InvalidDataException("The recognized text exceeds the text limit.");
    }

    // Optional PNG and CF_DIBV5 with straight alpha, at most 24 MP.
    private static async Task<(byte[] Png, byte[] Dib)> ConvertAsync(BitmapDecoder decoder)
    {
        using var bitmap = await DecodeAsync(decoder, Scale(decoder), BitmapAlphaMode.Straight);
        var pixels = new byte[checked(bitmap.PixelWidth * bitmap.PixelHeight * 4)];
        bitmap.CopyToBuffer(pixels.AsBuffer());
        return (await EncodeAsync(bitmap, BitmapEncoder.PngEncoderId, boundedPng: true),
            Dib.V5(bitmap.PixelWidth, bitmap.PixelHeight, pixels));
    }

    // quality applies to JPEG only.
    private static async Task<byte[]> EncodeAsync(SoftwareBitmap bitmap, Guid codec, double quality = 0, bool boundedPng = false)
    {
        using var buffer = new MemoryStream();
        using var output = buffer.AsRandomAccessStream();
        var encoder = quality > 0
            ? await BitmapEncoder.CreateAsync(codec, output,
                new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue((float)quality, Windows.Foundation.PropertyType.Single) })
            : await BitmapEncoder.CreateAsync(codec, output);
        // JPEG has no alpha channel.
        using var opaque = codec == BitmapEncoder.JpegEncoderId ? SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore) : null;
        encoder.SetSoftwareBitmap(opaque ?? bitmap);
        await encoder.FlushAsync();
        return boundedPng ? ImagePolicy.OptionalPng(buffer) : buffer.ToArray();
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
        var captured = await CaptureAsync(new Content("dib", "", stream.ToArray()[14..]), Failed, CancellationToken.None);
        if (captured.Ocr?.Contains("4826") != true || captured.Image.Kind != "png" || captured.Thumb is not { } thumb ||
            ImageHeader.Size(thumb) is not (512, _)) return 10;
        var again = await CaptureAsync(captured.Image, Failed, CancellationToken.None);
        if (again.Ocr?.Contains("Draupnir", StringComparison.OrdinalIgnoreCase) != true || ImageHeader.Size(again.Image.Data!) is not (800, 170)) return 11;
        // An 8x8, two-frame APNG (red, green) with an ancillary tEXt comment.
        var animated = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAIAAABLbSncAAAAGnRFWHRDb21tZW50AHN5bnRoZXRpYy1tZXRhZGF0YYlZpssAAAAIYWNUTAAAAAIAAAAA842TcAAAABpmY1RMAAAAAAAAAAgAAAAIAAAAAAAAAAAAAQABAAD+G1WDAAAAEklEQVR4nGP4z8CAFWEXHbQSACj/P8Fu7N9hAAAAGmZjVEwAAAABAAAACAAAAAgAAAAAAAAAAAABAAEAAGVov1cAAAAUZmRBVAAAAAJ4nGNg+M+AHQ0tCQDpMD/Bl5L9DgAAAABJRU5ErkJggg==");
        var still = await CaptureAsync(new Content("png", "", animated), Failed, CancellationToken.None);
        if (still.Image.Data.AsSpan().IndexOf("synthetic-metadata"u8) >= 0 ||
            still.Image.Data.AsSpan().IndexOf("acTL"u8) >= 0 || ImageHeader.Size(still.Image.Data!) is not (8, 8)) return 14;
        var primary = await ConvertAsync(still.Image, Failed, CancellationToken.None);
        if (primary.Dib[124] != 0 || primary.Dib[125] != 0 || primary.Dib[126] != 255) return 15;
        var converted = await ConvertAsync(captured.Image, Failed, CancellationToken.None);
        if (ImageHeader.Size(converted.Png) is not (800, 170) || converted.Dib.Length != 124 + 800 * 170 * 4) return 12;
        return await PreviewAsync(captured.Image, Failed, CancellationToken.None) is { } preview && ImageHeader.Size(preview) is (512, _) ? 0 : 13;
    }
}

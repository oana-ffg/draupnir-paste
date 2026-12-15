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

// Decodes untrusted images in a child process: OCR for capture, and conversion to the formats
// ordinary apps paste. Request: mode byte, kind byte, length-prefixed image bytes.
internal static class OcrWorker
{
    private const byte Scan = 1, Clipboard = 2;
    private const int MaxPixels = 16_777_216, DibLimit = MaxPixels * 4 + 124;

    private static byte KindCode(string kind) => kind switch
    {
        "dib" => 1,
        "png" => 2,
        "webp" => 3,
        _ => throw new InvalidDataException($"Images of kind {kind} cannot be converted.")
    };

    // The image as PNG (converted when it came as a DIB) and its recognized text.
    internal static Task<(Content Image, string Text)> ScanAsync(Content clip, Action<Exception> failed, CancellationToken stop) =>
        RunAsync(Scan, clip, failed, stop, async output =>
        {
            var png = await ReadBytesAsync(output, Content.MaxBlob, stop);
            var text = await ReadBytesAsync(output, Content.MaxText, stop);
            if (clip.Kind == "dib" && png.Length == 0) throw new IOException("The image could not be converted.");
            return (png.Length > 0 ? new Content("png", "", png) : clip, Content.Utf8.GetString(text));
        });

    // A stored image as PNG plus CF_DIBV5, for pasting and copying.
    internal static Task<ConvertedImage> ConvertAsync(Content clip, Action<Exception> failed, CancellationToken stop) =>
        RunAsync(Clipboard, clip, failed, stop, async output =>
            new ConvertedImage(await ReadBytesAsync(output, Content.MaxBlob, stop), await ReadBytesAsync(output, DibLimit, stop)));

    private static async Task<T> RunAsync<T>(byte mode, Content clip, Action<Exception> failed, CancellationToken stop, Func<Stream, Task<T>> read)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var start = new ProcessStartInfo(Environment.ProcessPath!, "--ocr-worker")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = Content.Utf8
        };
        start.Environment["OMP_THREAD_LIMIT"] = "1";
        start.Environment.Remove("TESSDATA_PREFIX");
        using var worker = Process.Start(start) ?? throw new IOException("The image worker did not start.");
        // Windows process streams can block inside a synchronous pipe read even after token
        // cancellation. Killing the worker releases the read.
        using var deadline = token.Register(() =>
        {
            try { worker.Kill(); }
            catch (InvalidOperationException)
            {
                // The worker already exited, which releases the read as well.
            }
            catch (Exception ex) { failed(ex); }
        });
        try
        {
            var input = worker.StandardInput.BaseStream;
            var bytes = clip.Data ?? throw new InvalidDataException("The image has no data.");
            await input.WriteAsync(new[] { mode, KindCode(clip.Kind) }, token);
            await input.WriteAsync(BitConverter.GetBytes(bytes.Length), token);
            await input.WriteAsync(bytes, token);
            worker.StandardInput.Close();
            var result = await read(worker.StandardOutput.BaseStream);
            await worker.WaitForExitAsync(token);
            if (worker.ExitCode != 0) throw new IOException($"The image worker failed (exit code {worker.ExitCode}).");
            return result;
        }
        finally { if (!worker.HasExited) worker.Kill(); }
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
            byte[] data = await ReadBytesAsync(input, 64 * 1024 * 1024 + 128, CancellationToken.None);
            if (kind == 1) data = Content.WrapBitmap(data);
            else if (data.Length > Content.MaxBlob || kind is not (2 or 3)) return 2;

            using var stream = new MemoryStream(data).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.FrameCount != 1 || (long)decoder.PixelWidth * decoder.PixelHeight > MaxPixels ||
                decoder.PixelWidth > 16384 || decoder.PixelHeight > 16384) return 3;
            var expected = kind switch
            {
                1 => BitmapDecoder.BmpDecoderId, 2 => BitmapDecoder.PngDecoderId, _ => BitmapDecoder.WebpDecoderId
            };
            if (decoder.DecoderInformation.CodecId != expected) return 4;
            byte[][] output = mode switch
            {
                Scan => await RecognizeAsync(decoder, kind),
                Clipboard => await ConvertAsync(decoder, kind == 2 ? data : null),
                _ => throw new InvalidDataException("Unknown worker mode.")
            };
            using var stdout = Console.OpenStandardOutput();
            foreach (var bytes in output)
            {
                await stdout.WriteAsync(BitConverter.GetBytes(bytes.Length));
                await stdout.WriteAsync(bytes);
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

    private static async Task<byte[][]> RecognizeAsync(BitmapDecoder decoder, int kind)
    {
        var engine = Identity.HasIdentity() ? OcrEngine.TryCreateFromUserProfileLanguages() : null;
        byte[] png = [];
        if (kind == 1)
        {
            using var original = await decoder.GetSoftwareBitmapAsync();
            png = await PngAsync(original);
        }
        uint cap = engine == null ? 4096 : Math.Min(4096, OcrEngine.MaxImageDimension);
        var scale = Math.Min(1d, cap / (double)Math.Max(decoder.PixelWidth, decoder.PixelHeight));
        var transform = new BitmapTransform
        {
            ScaledWidth = Math.Max(1, (uint)(scale * decoder.PixelWidth)),
            ScaledHeight = Math.Max(1, (uint)(scale * decoder.PixelHeight))
        };
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        string recognized = engine == null
            ? LocalOcr.Read(await PngAsync(bitmap))
            : string.Join("\n", (await engine.RecognizeAsync(bitmap)).Lines.Select(line => line.Text));
        var text = Content.Utf8.GetBytes(recognized);
        if (text.Length > Content.MaxText) throw new InvalidDataException("The recognized text exceeds the text limit.");
        return [png, text];
    }

    // PNG (the original when it is one) and CF_DIBV5 with straight alpha.
    private static async Task<byte[][]> ConvertAsync(BitmapDecoder decoder, byte[]? png)
    {
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        var pixels = new byte[checked(bitmap.PixelWidth * bitmap.PixelHeight * 4)];
        bitmap.CopyToBuffer(pixels.AsBuffer());
        return [png ?? await PngAsync(bitmap), Dib.V5(bitmap.PixelWidth, bitmap.PixelHeight, pixels)];
    }

    private static async Task<byte[]> PngAsync(SoftwareBitmap bitmap)
    {
        using var buffer = new MemoryStream();
        using var output = buffer.AsRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetSoftwareBitmap(bitmap);
        await encoder.FlushAsync();
        if (buffer.Length > Content.MaxBlob) throw new InvalidDataException("PNG exceeds the image limit.");
        return buffer.ToArray();
    }

    // Exercise DIB conversion, the IPC stream, real OCR and the paste conversion without touching
    // the user's desktop, profile or clipboard. Run against unpackaged output.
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
        var dib = new Content("dib", "", stream.ToArray()[14..]);
        var (png, text) = await ScanAsync(dib, Failed, CancellationToken.None);
        if (!text.Contains("4826") || png.Kind != "png") return 10;
        var (_, second) = await ScanAsync(png, Failed, CancellationToken.None);
        if (!second.Contains("4826") || !second.Contains("Draupnir", StringComparison.OrdinalIgnoreCase)) return 11;
        var converted = await ConvertAsync(png, Failed, CancellationToken.None);
        if (!converted.Png.AsSpan().SequenceEqual(png.Data) || converted.Dib.Length != 124 + 800 * 170 * 4) return 12;
        return 0;
    }
}

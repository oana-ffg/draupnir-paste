using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Imaging = System.Windows.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace Draupnir;

internal static class OcrWorker
{
    internal static async Task<(Content, string)> ScanAsync(Content clip, CancellationToken stop)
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
        using var worker = Process.Start(start) ?? throw new IOException("OCR process did not start.");
        // Windows process streams can block inside a synchronous pipe read
        // even after token cancellation. Killing the worker releases the read.
        using var deadline = token.Register(() =>
        {
            try { if (!worker.HasExited) worker.Kill(); }
            catch (Exception ex)
            {
                string message = $"Stopping OCR failed ({ex.GetType().Name}).";
                if (System.Windows.Application.Current != null) App.Report(message);
                else Console.Error.WriteLine(message);
            }
        });
        try
        {
            var input = worker.StandardInput.BaseStream;
            var bytes = clip.Data!;
            await input.WriteAsync(new byte[] { clip.Kind switch { "dib" => 1, "png" => 2, _ => 3 } }, token);
            await input.WriteAsync(BitConverter.GetBytes(bytes.Length), token);
            await input.WriteAsync(bytes, token);
            worker.StandardInput.Close();
            var output = worker.StandardOutput.BaseStream;
            var png = await ReadBytesAsync(output, Content.MaxBlob, token);
            var text = await ReadBytesAsync(output, Content.MaxText, token);
            await worker.WaitForExitAsync(token);
            if (worker.ExitCode != 0 || (clip.Kind == "dib" && png.Length == 0))
                throw new IOException("OCR worker failed.");
            return (png.Length > 0 ? new Content("png", "", png) : clip, Content.Utf8.GetString(text));
        }
        finally { if (!worker.HasExited) worker.Kill(); }
    }

    private static async Task<byte[]> ReadBytesAsync(Stream stream, int cap, CancellationToken token)
    {
        byte[] prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, token);
        int size = BitConverter.ToInt32(prefix);
        if (size < 0 || size > cap) throw new InvalidDataException("Worker message exceeds limit.");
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
            int kind = input.ReadByte();
            byte[] data = await ReadBytesAsync(input, 64 * 1024 * 1024 + 128, CancellationToken.None);
            if (kind == 1) data = Content.WrapBitmap(data);
            else if (data.Length > Content.MaxBlob || kind is not (2 or 3)) return 2;

            using var stream = new MemoryStream(data).AsRandomAccessStream();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.FrameCount != 1 || (long)decoder.PixelWidth * decoder.PixelHeight > 16_777_216 ||
                decoder.PixelWidth > 16384 || decoder.PixelHeight > 16384) return 3;
            var expected = kind switch
            {
                1 => BitmapDecoder.BmpDecoderId, 2 => BitmapDecoder.PngDecoderId, _ => BitmapDecoder.WebpDecoderId
            };
            if (decoder.DecoderInformation.CodecId != expected) return 4;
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
            if (text.Length > Content.MaxText) return 7;
            using var stdout = Console.OpenStandardOutput();
            foreach (var bytes in new[] { png, text })
            {
                await stdout.WriteAsync(BitConverter.GetBytes(bytes.Length));
                await stdout.WriteAsync(bytes);
            }
            return 0;
        }
        catch (Exception ex)
        {
            // Keep clipboard data and decoded text out of diagnostics.
            Console.Error.WriteLine($"OCR worker failed ({ex.GetType().Name}).");
            return 1;
        }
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

    // Exercise DIB conversion, the IPC stream and real OCR without touching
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
        var dib = new Content("dib", "", stream.ToArray()[14..]);
        var (png, text) = await ScanAsync(dib, CancellationToken.None);
        if (!text.Contains("4826") || png.Kind != "png") return 10;
        var (_, second) = await ScanAsync(png, CancellationToken.None);
        return second.Contains("4826") && second.Contains("Draupnir", StringComparison.OrdinalIgnoreCase) ? 0 : 11;
    }
}

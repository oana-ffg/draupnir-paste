using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Draupnir;
using Draupnir.Tests;

using static Draupnir.Tests.Expect;

if (args is ["--image-blocked" or "--image-failed"])
{
    Console.WriteLine("ready");
    if (args[0] == "--image-failed")
    {
        await TestRun.Worker("read image request", () => Console.OpenStandardInput().CopyToAsync(Stream.Null));
        Environment.ExitCode = 3;
    }
    else await TestRun.Worker("wait for image worker termination", () => Task.Delay(System.Threading.Timeout.Infinite));
    return;
}

if (args is ["--job-child" or "--reader-child"])
{
    if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("DRAUPNIR_DISPOSABLE_RUNNER") != "1")
        throw new InvalidOperationException("The test worker only runs on a disposable Windows runner.");
    if (args[0] == "--reader-child") await TestRun.Worker("clipboard reader worker", WindowsTests.ReadAsHelperAsync);
    else
    {
        Console.WriteLine("ready");
        // This watchdog must outlast the parent's wait for job termination.
        await TestRun.Worker("worker stdin", Console.In.ReadLineAsync);
    }
    return;
}

await TestRun.Portable("Content, images and framing", ContentAsync);
await TestRun.Portable(nameof(ForegroundTests), ForegroundTests.Run);
await TestRun.Portable(nameof(QueueTests), QueueTests.RunAsync);
await TestRun.Portable(nameof(ImageProcessTests), ImageProcessTests.RunAsync);
await TestRun.Portable(nameof(CaptureTests), CaptureTests.RunAsync);
await TestRun.Portable(nameof(PasteTests), PasteTests.RunAsync);
await TestRun.Portable(nameof(ClipboardShutdownTests), ClipboardShutdownTests.RunAsync);
await TestRun.Portable(nameof(ProblemsTests), ProblemsTests.RunAsync);
await TestRun.Portable(nameof(ProfileStoreTests), ProfileStoreTests.RunAsync);
await TestRun.Portable(nameof(VaultTransitionTests), VaultTransitionTests.RunAsync);
await TestRun.Portable(nameof(ShelfTests), ShelfTests.Run);
await TestRun.Portable(nameof(SyncTests), SyncTests.Run);
await TestRun.Portable(nameof(UpdateTests), UpdateTests.RunAsync);
await TestRun.Portable(nameof(RegistrationTests), RegistrationTests.Run);
await TestRun.Portable(nameof(CardTests), CardTests.Run);
// The real-clipboard tests briefly replace this machine's clipboard before putting it back, so
// they run only where DRAUPNIR_DISPOSABLE_RUNNER=1 marks a throwaway CI machine; CI=true alone
// is not enough, as self-hosted runners and local tools can set it too.
bool realClipboard = Environment.GetEnvironmentVariable("DRAUPNIR_DISPOSABLE_RUNNER") == "1";
if (OperatingSystem.IsWindows() && realClipboard) await WindowsTests.RunAsync();
Console.WriteLine((OperatingSystem.IsWindows() && realClipboard ? "The real clipboard and agent pipe, " : "") +
    "Windows clipboard formats, bitmaps, the image queue, paste sessions, agent replies, framing, problems, profile files, shelf, placement, shortcuts, the sync schedule, signed updates, the CLI PATH entry, Start with Windows and card text passed.");

static async Task ContentAsync()
{
    var fragment = Content.Utf8.GetBytes("<b>Æ Ω 𐐷</b>");
    var full = Content.HtmlClipboard(fragment);
    Check(Content.HtmlFragment(full).AsSpan().SequenceEqual(fragment), "HTML byte offsets");
    Check(Content.Classify("#1cF") == "color", "hex color");
    Check(Content.Classify("http://example.org") == "url", "web URL");
    Check(Content.Classify("file:///example") == "text", "file URLs stay inert");
    Check(Content.DecodeText(Content.Utf16.GetBytes("å𐐷\0trailing")) == "å𐐷", "UTF-16 alignment");
    await Reject<InvalidDataException>(() => Task.FromResult(Content.DecodeText([1, 0, 0])));
    await Reject<InvalidDataException>(() => Task.FromResult(Content.HtmlFragment(full[..40])));
    var invalid = (byte[])full.Clone();
    invalid[Array.IndexOf(full, (byte)0xC3)] = 0xFF; // the "Æ" lead byte becomes invalid UTF-8
    await Reject<InvalidDataException>(() => Task.FromResult(Content.HtmlFragment(invalid)));

    var dib = new byte[44];
    dib[0] = 40;
    dib[4] = dib[8] = dib[12] = 1;
    dib[14] = 24;
    var bitmap = Content.WrapBitmap(dib);
    Check(bitmap.AsSpan(0, 2).SequenceEqual("BM"u8) && bitmap[10] == 54, "DIB pixel start");
    await Reject<InvalidDataException>(() => Task.FromResult(Content.WrapBitmap(dib[..42])));
    dib[7] = 1;
    await Reject<InvalidDataException>(() => Task.FromResult(Content.WrapBitmap(dib)));

    // A one-pixel bitmap; the pixels start after the header, any bit masks and the colour table.
    static byte[] Bitmap(int bits, int compression, int colors, int length)
    {
        var header = new byte[length];
        header[0] = 40;
        header[4] = header[8] = header[12] = 1;
        header[14] = (byte)bits;
        header[16] = (byte)compression;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(32), colors);
        return header;
    }
    static int PixelStart(byte[] dib) => BinaryPrimitives.ReadInt32LittleEndian(Content.WrapBitmap(dib).AsSpan(10));
    Check(PixelStart(Bitmap(8, 0, 0, 40 + 1024 + 4)) == 14 + 40 + 1024, "a full 8-bit colour table");
    Check(PixelStart(Bitmap(1, 0, 2, 40 + 8 + 4)) == 14 + 40 + 8, "a 1-bit colour table");
    Check(PixelStart(Bitmap(16, 3, 0, 40 + 12 + 4)) == 14 + 40 + 12, "16-bit masks after a short header");
    await Reject<InvalidDataException>(() => Task.FromResult(Content.WrapBitmap(Bitmap(8, 1, 0, 40 + 1024 + 4))));
    await Reject<InvalidDataException>(() => Task.FromResult(Content.WrapBitmap(Bitmap(8, 0, 300, 40 + 1200 + 4))));
    await Reject<InvalidDataException>(() => Task.FromResult(Content.WrapBitmap(Bitmap(8, 0, 0, 40 + 1024))));

    var single = new ByteBudget(20);
    Check(single.Read(21, () => throw new Exception("allocated too early")).Status == ReadStatus.TooLarge, "reserve before copying");
    Check(single.Read(20, () => null).Status == ReadStatus.Unreadable, "a failed lock returns its reservation");
    Throws<IOException>(() => single.Read(20, () => throw new IOException()), "failed allocation");
    Check(single.Read(20, () => new byte[20]).Status == ReadStatus.Data && !single.TryTake(long.MaxValue), "claims survive successful reads");
    foreach (var input in new[] { "heic", "tiff" })
    {
        string kind = ImagePolicy.InputKind(ImagePolicy.KindCode(input));
        var image = await ImagePolicy.StillAsync(kind, jpeg => Task.FromResult<byte[]>(jpeg ? [1] : [2]));
        Check(kind == input && (input == "heic" ? image is (4, [1]) : image is (2, [2])),
            "Worker routes HEIC to a JPEG still and TIFF to PNG");
    }
    var still = await ImagePolicy.StillAsync("png", jpeg => Task.FromResult<byte[]>(jpeg ? [9] : [1, 2]));
    Check(still is (2, [1, 2]), "a still is built from the primary frame encoder");
    Check(await ImagePolicy.StillAsync("png", jpeg => Task.FromResult<byte[]>(jpeg ? [9] : [])) is (4, [9]), "oversized PNG becomes JPEG");
    await Reject<InvalidDataException>(() => ImagePolicy.StillAsync("jpeg", _ => Task.FromResult(Array.Empty<byte>())));
    using (var oversized = new MemoryStream(new byte[Content.MaxBlob + 1]))
    {
        var fallback = new ConvertedImage(ImagePolicy.OptionalPng(oversized), Dib.V5(1, 1, new byte[4]));
        Check(fallback.Payload(123).Formats is [(ClipboardFormats.DibV5, _)], "an oversized PNG leaves the bounded bitmap available");
    }
    Check(ImagePolicy.Size(64 * 1024 * 1024, 1, 0.6) == (ImagePolicy.MaxPixels, 1u), "very thin images fit the pixel cap");
    var budget = new ByteBudget(100);
    Check(!budget.TryTake(150), "a single oversized image must be refused even with an empty queue");
    Check(budget.TryTake(60) && budget.TryTake(40) && !budget.TryTake(1), "images share the limit");
    budget.Return(40);
    Check(budget.TryTake(40), "returned bytes are admitted again");

    static Task<string> Parse(byte[] bytes) => Framing.ReadLineAsync(new MemoryStream(bytes), default);
    var maximum = new string('a', Framing.Limit - 1);
    Check(await Parse(Content.Utf8.GetBytes(maximum + "\n")) == maximum, "exact IPC boundary");
    await Reject<InvalidDataException>(() => Parse(Content.Utf8.GetBytes(maximum + "a\n")));
    await Reject<InvalidDataException>(() => Parse("{}\n{}\n"u8.ToArray()));
    await Reject<DecoderFallbackException>(() => Parse([0xff, 10]));
    await Reject<EndOfStreamException>(() => Parse("{}"u8.ToArray()));
    Check(System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>("""{"deadline":"soon"}""").Number("deadline") == 0,
        "a non-numeric field reads as absent");
}

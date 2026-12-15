using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Draupnir;

using static Draupnir.Tests.Expect;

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

var budget = new ByteBudget(100);
Check(budget.TryTake(150), "one image over the queue limit is admitted when nothing waits");
Check(!budget.TryTake(1), "nothing more is admitted while over the limit");
budget.Return(150);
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
Draupnir.Tests.ForegroundTests.Run();
await Draupnir.Tests.QueueTests.RunAsync();
await Draupnir.Tests.PasteTests.RunAsync();
// The real-clipboard tests briefly replace this machine's clipboard before putting it back, so
// they run only where DRAUPNIR_DISPOSABLE_RUNNER=1 marks a throwaway CI machine; CI=true alone
// is not enough, as self-hosted runners and local tools can set it too.
bool realClipboard = Environment.GetEnvironmentVariable("DRAUPNIR_DISPOSABLE_RUNNER") == "1";
if (OperatingSystem.IsWindows() && realClipboard) await Draupnir.Tests.WindowsTests.RunAsync();
Draupnir.Tests.ProblemsTests.Run();
Draupnir.Tests.ProfileStoreTests.Run();
Draupnir.Tests.ShelfTests.Run();
Draupnir.Tests.SyncTests.Run();
await Draupnir.Tests.UpdateTests.RunAsync();
Draupnir.Tests.RegistrationTests.Run();
Draupnir.Tests.CardTests.Run();
Console.WriteLine((OperatingSystem.IsWindows() && realClipboard ? "The real clipboard and agent pipe, " : "") +
    "Windows clipboard formats, bitmaps, the image queue, paste sessions, agent replies, framing, problems, profile files, shelf, placement, shortcuts, the sync schedule, signed updates, the CLI PATH entry, Start with Windows and card text passed.");

using System;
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

static Task<string> Parse(byte[] bytes) => Framing.ReadLineAsync(new MemoryStream(bytes), default);
var maximum = new string('a', Framing.Limit - 1);
Check(await Parse(Content.Utf8.GetBytes(maximum + "\n")) == maximum, "exact IPC boundary");
await Reject<InvalidDataException>(() => Parse(Content.Utf8.GetBytes(maximum + "a\n")));
await Reject<InvalidDataException>(() => Parse("{}\n{}\n"u8.ToArray()));
await Reject<DecoderFallbackException>(() => Parse([0xff, 10]));
await Reject<EndOfStreamException>(() => Parse("{}"u8.ToArray()));
Check(System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>("""{"deadline":"soon"}""").Number("deadline") == 0,
    "a non-numeric field reads as absent");
await Draupnir.Tests.PasteTests.RunAsync();
if (OperatingSystem.IsWindows()) await Draupnir.Tests.WindowsTests.RunAsync();
Draupnir.Tests.ProblemsTests.Run();
Draupnir.Tests.ProfileStoreTests.Run();
Draupnir.Tests.ShelfTests.Run();
Console.WriteLine((OperatingSystem.IsWindows() ? "The real clipboard and agent pipe, " : "") +
    "Windows clipboard formats, paste sessions, agent replies, framing, problems, profile files, shelf, placement and shortcuts passed.");

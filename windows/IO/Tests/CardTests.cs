using System.Globalization;
using System.Linq;
using System.Text.Json;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

// Card text and rules shared with the macOS drawer, and removing a card for undo.
internal static class CardTests
{
    internal static void Run()
    {
        Labels();
        Cards();
        Removal();
    }

    private static void Labels()
    {
        Check(CardText.LabelProblem("Work") == null && CardText.LabelProblem("") == null, "ordinary and empty labels pass");
        Check(CardText.LabelProblem(new string('a', 128)) == null, "128 bytes pass");
        Check(CardText.LabelProblem(new string('æ', 65)) != null, "the limit counts UTF-8 bytes");
        Check(Enumerable.Range(12, 117).All(length => CardText.PasswordLength(length.ToString(CultureInfo.InvariantCulture)) == length)
            && CardText.PasswordLength(" 24 ") == 24, "every password length from 12 to 128 is accepted");
        foreach (var text in new[] { "11", "129", "0", "", " ", "-12", "+24", "24.0", "1e2", "024x", "\u0662\u0664" })
            Check(CardText.PasswordLength(text) == null, $"password length “{text}” is refused");
    }

    private static void Cards()
    {
        Check(CardText.PrivateMask("text", "Sommer2024!") == "•••••• · 11 characters · Possible secret", "a masked private clip shows its length");
        Check(CardText.PrivateMask("text", "é👍🏽") == "•••••• · 2 characters · Possible secret", "length counts what people see as characters");
        Check(CardText.PrivateMask("text", new string('x', 512)) == "•••••• · 512+ characters · Possible secret", "previews stop at 512");
        Check(CardText.PrivateMask("png", "") == "•••••• · Image · Possible secret", "a private image");
        Check(CardText.VaultCard("password") == "Generated password" && CardText.VaultCard("text") == "Protected text", "vault cards");
        Check(CardText.ClassNotice("private") != null && CardText.ClassNotice("secret") != null && CardText.ClassNotice("ordinary") == null,
            "only copies that leave ordinary history are announced");
        Check(CardText.Grantable("text", false) && CardText.Grantable("url", false), "text can be sent to agents");
        Check(new[] { "png", "webp", "jpeg", "file" }.All(kind => !CardText.Grantable(kind, false)) && !CardText.Grantable("text", true),
            "images, files and private clips cannot");
        // Expected values from Python's colorsys with the same hue hash as the macOS drawer.
        Check(CardText.DeviceColor("Synthetic") == (255, 115, 197), "device colour");
        Check(CardText.DeviceColor("Ω-device") == (115, 255, 171), "device colour of a non-ASCII label");
        Check(CardText.DeviceColor("") == (255, 115, 115), "an unnamed device");
    }

    private static void Removal()
    {
        static ShelfItem Item(string id) => ShelfItem.From(JsonSerializer.SerializeToElement(new { id, created = 1, kind = "text" }));
        var shelf = new ShelfList();
        shelf.Reset([Item("c"), Item("b"), Item("a")]);
        shelf.Select(1);
        shelf.Remove("b");
        Check(shelf.Items.Select(item => item.Id).SequenceEqual(["c", "a"]) && shelf.SelectedId == "a", "a removed card passes the selection on");
        shelf.Remove("a");
        Check(shelf.SelectedId == "c", "removing the last card selects the one before");
    }
}

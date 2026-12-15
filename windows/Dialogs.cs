using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QRCoder;

namespace Draupnir;

// Small modal dialogs. Every one goes through Modal, so the hotkey can bring it forward, and
// every one is kept out of screenshots, as on macOS.
internal static class Dialogs
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);

    // WDA_EXCLUDEFROMCAPTURE keeps a window out of screenshots and recordings; WDA_NONE ends it.
    internal static void Protect(nint handle, bool on = true)
    {
        if (!SetWindowDisplayAffinity(handle, on ? 0x11u : 0u))
            throw new InvalidOperationException(on
                ? "Screen capture exclusion failed. Protected content will remain locked."
                : "Could not end screen capture exclusion.");
    }

    internal static nint Handle(Window? window) => window == null ? 0 : new WindowInteropHelper(window).Handle;

    internal static bool Confirm(Window? owner, string message, string accept = "Yes", string cancel = "No")
    {
        var (dialog, stack) = Dialog(owner, "Draupnir Paste");
        stack.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0) };
        var yes = new Button { Content = accept, Padding = new Thickness(14, 4, 14, 4), Margin = new Thickness(0, 0, 8, 0) };
        var no = new Button { Content = cancel, Padding = new Thickness(14, 4, 14, 4), IsCancel = true, IsDefault = true };
        yes.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(yes);
        buttons.Children.Add(no);
        stack.Children.Add(buttons);
        dialog.Loaded += (_, _) => no.Focus();
        return Modal.Show(dialog) == true;
    }

    private static (Window, StackPanel) Dialog(Window? owner, string title)
    {
        var stack = new StackPanel { Margin = new Thickness(18) };
        var dialog = new Window
        {
            Title = title, Width = 480, ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.Height,
            Topmost = true, Content = stack
        };
        if (owner is { IsVisible: true })
        {
            dialog.Owner = owner;
            dialog.ShowInTaskbar = false;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Protect(new WindowInteropHelper(dialog).EnsureHandle());
        return (dialog, stack);
    }

    // concealed: the value is typed into a password box, for pairing codes.
    internal static string? Input(Window? owner, string title, string initial, bool concealed = false)
    {
        var (dialog, stack) = Dialog(owner, title);
        var box = new TextBox { Text = initial, Padding = new Thickness(6), IsUndoEnabled = !concealed };
        var password = new PasswordBox { Padding = new Thickness(6), MaxLength = 8192 };
        Control field = concealed ? password : box;
        stack.Children.Add(field);
        dialog.Loaded += (_, _) => { field.Focus(); box.SelectAll(); };
        if (!Form(dialog, stack, "Confirm", () => null)) return null;
        return concealed ? password.Password : box.Text;
    }

    // The length for Generate password, 24 unless the user types another.
    internal static int? PasswordLength(Window? owner)
    {
        var (dialog, stack) = Dialog(owner, "Generate password");
        stack.Children.Add(Note($"Length in characters, {CardText.MinPasswordLength} to {CardText.MaxPasswordLength}"));
        var box = new TextBox { Text = CardText.DefaultPasswordLength.ToString(System.Globalization.CultureInfo.InvariantCulture), Padding = new Thickness(6), MaxLength = 3 };
        stack.Children.Add(box);
        dialog.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        string? Problem() => CardText.PasswordLength(box.Text) == null
            ? $"Enter a whole number from {CardText.MinPasswordLength} to {CardText.MaxPasswordLength}." : null;
        return Form(dialog, stack, "Generate", Problem) ? CardText.PasswordLength(box.Text) : null;
    }

    // Pin or label a clip. No authentication: both only keep a clip longer.
    internal static (string Label, bool Pinned)? PinOrLabel(Window? owner, string label, bool pinned)
    {
        var (dialog, stack) = Dialog(owner, "Pin or label");
        stack.Children.Add(Note("Pinned and labelled clips do not expire. A label puts the clip on a board of that name; leave it blank for none."));
        var (box, pin) = LabelFields(stack, label, pinned);
        dialog.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        // A label the clip already has, for example from another device, is kept as it is.
        if (!Form(dialog, stack, "Save", () => box.Text.Trim() == label ? null : CardText.LabelProblem(box.Text.Trim()))) return null;
        return (box.Text.Trim(), pin.IsChecked == true);
    }

    // A new clip typed here for later pasting ("New prefill…").
    internal static (string Text, string Label, bool Pinned)? Prefill(Window? owner, string label)
    {
        var (dialog, stack) = Dialog(owner, "New prefill");
        var text = new TextBox
        {
            Padding = new Thickness(6), Height = 120, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        stack.Children.Add(text);
        var (box, pin) = LabelFields(stack, label, pinned: true);
        dialog.Loaded += (_, _) => text.Focus();
        if (!Form(dialog, stack, "Save", () => text.Text.Trim().Length == 0 ? "Type the text to keep." : CardText.LabelProblem(box.Text.Trim())))
            return null;
        return (text.Text, box.Text.Trim(), pin.IsChecked == true);
    }

    private static (TextBox Label, CheckBox Pinned) LabelFields(StackPanel stack, string label, bool pinned)
    {
        stack.Children.Add(Note("Board label (optional)"));
        var box = new TextBox { Text = label, Padding = new Thickness(6), MaxLength = CardText.MaxLabelBytes };
        var pin = new CheckBox { Content = "Pinned", IsChecked = pinned, Margin = new Thickness(0, 10, 0, 0) };
        stack.Children.Add(box);
        stack.Children.Add(pin);
        return (box, pin);
    }

    private static TextBlock Note(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 6) };

    // Show a form. check runs on the accept button; a message it returns keeps the form open.
    private static bool Form(Window dialog, StackPanel stack, string action, Func<string?> check)
    {
        var error = new TextBlock { Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 8, 0, 0) };
        var accept = new Button { Content = action, IsDefault = true, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(6) };
        accept.Click += (_, _) =>
        {
            if (check() is { } problem)
            {
                error.Text = problem;
                error.Visibility = Visibility.Visible;
            }
            else dialog.DialogResult = true;
        };
        stack.Children.Add(error);
        stack.Children.Add(accept);
        return Modal.Show(dialog) == true;
    }

    // The first device's ID and enrollment fingerprint, for the Worker's enroll command. Neither is a
    // secret; the fingerprint is a digest of the bearer token, which is never shown.
    internal static void Enrollment(Window? owner, DesktopIO io, string id, string digest)
    {
        var (dialog, stack) = Dialog(owner, "Operator enrollment");
        stack.Children.Add(new TextBlock
        {
            Text = "On your Worker, run npm run enroll -- followed by the device ID below. Supply the enrollment fingerprint on standard input, then turn on sync.",
            TextWrapping = TextWrapping.Wrap
        });
        stack.Children.Add(new TextBox { Text = id, IsReadOnly = true, Margin = new Thickness(0, 12, 0, 12) });
        stack.Children.Add(new TextBox { Text = digest, IsReadOnly = true, Margin = new Thickness(0, 0, 0, 12) });
        stack.Children.Add(CopyButton(io, digest, "Copy enrollment fingerprint"));
        Modal.Show(dialog);
    }

    // A one-time pairing code as a QR code only (never as selectable text), with the time left
    // until it expires. Copy puts it on the clipboard concealed, cleared after 60 seconds.
    internal static void Pairing(Window? owner, DesktopIO io, string code, DateTimeOffset expires)
    {
        var (dialog, stack) = Dialog(owner, "Pair another device");
        stack.Children.Add(new TextBlock
        {
            Text = "On the other device, choose Join and scan this code, or paste it there after Copy pairing code. " +
                "It works once and gives that device access to your synced history.",
            TextWrapping = TextWrapping.Wrap
        });
        var picture = new Image { Source = QrCode(code), Height = 360, Margin = new Thickness(0, 12, 0, 12) };
        var left = new TextBlock { Margin = new Thickness(0, 0, 0, 12) };
        var copy = CopyButton(io, code, "Copy pairing code");
        stack.Children.Add(picture);
        stack.Children.Add(left);
        stack.Children.Add(copy);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        void Tick()
        {
            var remaining = expires - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                left.Text = $"Expires in {(int)remaining.TotalMinutes}:{remaining.Seconds:00}";
                return;
            }
            timer.Stop();
            picture.Visibility = Visibility.Collapsed;
            copy.IsEnabled = false;
            left.Text = "This pairing code expired. Close this window and pair again.";
        }
        timer.Tick += (_, _) => Tick();
        Tick();
        timer.Start();
        dialog.Closed += (_, _) => timer.Stop();
        Modal.Show(dialog);
    }

    private static BitmapImage QrCode(string value)
    {
        using var qr = QRCodeGenerator.GenerateQrCode(value, QRCodeGenerator.ECCLevel.M);
        using var png = new PngByteQRCode(qr);
        using var stream = new MemoryStream(png.GetGraphic(5));
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static Button CopyButton(DesktopIO io, string value, string label)
    {
        var copy = new Button { Content = label, Padding = new Thickness(8) };
        copy.Click += async (_, _) =>
        {
            try
            {
                await io.CopyConcealedAsync(new Content("text", value));
                copy.Content = "Copied. It clears from the clipboard in 60 seconds.";
            }
            catch (Exception ex) { copy.Content = "Copy failed. " + ex.Message; }
        };
        return copy;
    }
}

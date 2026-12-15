using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using QRCoder;

namespace Draupnir;

// Small modal dialogs. Every one goes through Modal, so the hotkey can bring it forward.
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
        var (dialog, stack) = Dialog(owner, "Draupnir Paste", false);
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

    private static (Window, StackPanel) Dialog(Window? owner, string title, bool protect)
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
        if (protect) Protect(new WindowInteropHelper(dialog).EnsureHandle());
        return (dialog, stack);
    }

    internal static string? Input(Window? owner, string title, string initial, bool protect = false)
    {
        var (dialog, stack) = Dialog(owner, title, protect);
        var box = new TextBox { Text = initial, Padding = new Thickness(6), IsUndoEnabled = !protect };
        var password = new PasswordBox { Padding = new Thickness(6), MaxLength = 8192 };
        Control field = protect ? password : box;
        stack.Children.Add(field);
        var accept = new Button { Content = "Confirm", IsDefault = true, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(6) };
        accept.Click += (_, _) => dialog.DialogResult = true;
        stack.Children.Add(accept);
        dialog.Loaded += (_, _) => { field.Focus(); box.SelectAll(); };
        if (Modal.Show(dialog) != true) return null;
        return protect ? password.Password : box.Text;
    }

    internal static void Transfer(Window? owner, DesktopIO io, string id, string value, bool pairing)
    {
        var (dialog, stack) = Dialog(owner, pairing ? "Private pairing code" : "Operator enrollment", true);
        stack.Children.Add(new TextBlock
        {
            Text = pairing ? "Scan only with the device you are adding. The code grants access to your history."
                : "On your Worker, run npm run enroll -- followed by the device ID below. Supply the enrollment fingerprint on standard input, then enable sync.",
            TextWrapping = TextWrapping.Wrap
        });
        stack.Children.Add(new TextBox { Text = id, IsReadOnly = true, Margin = new Thickness(0, 12, 0, 12) });
        if (!pairing)
            stack.Children.Add(new TextBox { Text = value, IsReadOnly = true, Margin = new Thickness(0, 0, 0, 12) });
        if (pairing)
        {
            using var qr = QRCodeGenerator.GenerateQrCode(value, QRCodeGenerator.ECCLevel.M);
            using var png = new PngByteQRCode(qr);
            using var stream = new MemoryStream(png.GetGraphic(5));
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            stack.Children.Add(new Image { Source = image, Height = 360 });
        }
        var copy = new Button
        {
            Content = pairing ? "Copy private pairing code for 60 seconds" : "Copy enrollment fingerprint for 60 seconds",
            Padding = new Thickness(8)
        };
        copy.Click += async (_, _) =>
        {
            if (!Confirm(dialog, "Put this value on the local clipboard? Other apps may read or transmit it before it clears.")) return;
            try
            {
                await io.CopyConcealedAsync(new Content("text", value));
                copy.Content = "Copied. Paste into the trusted destination now.";
            }
            catch (Exception ex) { copy.Content = "Copy failed. " + ex.Message; }
        };
        stack.Children.Add(copy);
        Modal.Show(dialog);
    }
}

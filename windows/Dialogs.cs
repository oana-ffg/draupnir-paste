using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using QRCoder;

namespace Draupnir;

internal static class Dialogs
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);

    internal static void Protect(nint handle)
    {
        if (!SetWindowDisplayAffinity(handle, 0x11))
            throw new InvalidOperationException("Screen capture exclusion failed. Protected content will remain locked.");
    }

    internal static bool Confirm(string message) =>
        MessageBox.Show(message, "Draupnir Paste", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes;

    private static (Window, StackPanel) Dialog(string title, bool protect)
    {
        var stack = new StackPanel { Margin = new Thickness(18) };
        var dialog = new Window
        {
            Title = title, Width = 480, ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true, Content = stack
        };
        if (protect) Protect(new WindowInteropHelper(dialog).EnsureHandle());
        return (dialog, stack);
    }

    internal static string? Input(string title, string initial, bool protect = false)
    {
        var (dialog, stack) = Dialog(title, protect);
        var box = new TextBox { Text = initial, Padding = new Thickness(6), IsUndoEnabled = !protect };
        var password = new PasswordBox { Padding = new Thickness(6), MaxLength = 8192 };
        Control field = protect ? password : box;
        stack.Children.Add(field);
        var accept = new Button { Content = "Confirm", IsDefault = true, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(6) };
        accept.Click += (_, _) => dialog.DialogResult = true;
        stack.Children.Add(accept);
        dialog.Loaded += (_, _) => { field.Focus(); box.SelectAll(); };
        if (dialog.ShowDialog() != true) return null;
        return protect ? password.Password : box.Text;
    }

    internal static void Transfer(DesktopIO io, string id, string value, bool pairing)
    {
        var (dialog, stack) = Dialog(pairing ? "Private pairing code" : "Operator enrollment", true);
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
            if (!Confirm("Put this value on the local clipboard? Other apps may read or transmit it before it clears.")) return;
            try
            {
                await io.CopySensitiveAsync(value);
                copy.Content = "Copied. Paste into the trusted destination now.";
            }
            catch (Exception ex) { App.Report("Secure copy failed. " + ex.GetType().Name); }
        };
        stack.Children.Add(copy);
        dialog.ShowDialog();
    }
}

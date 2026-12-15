using System;
using System.IO;
using System.Threading;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QRCoder;

namespace Draupnir;

// All blocking dialogs go through Modal. Protected content requires display affinity.
// Non-secret confirmations and recovery actions remain usable when Windows refuses it.
internal static class Dialogs
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);

    // WDA_EXCLUDEFROMCAPTURE is required before displaying sensitive content.
    internal static void Protect(nint handle)
    {
        if (!SetWindowDisplayAffinity(handle, 0x11u))
            throw new InvalidOperationException("Screen capture exclusion failed. Protected content will remain locked.");
    }

    internal static nint Handle(Window? window) =>
        window is { IsVisible: true } ? new WindowInteropHelper(window).Handle : 0;

    // Independent of Explorer, notifications and foreground permission. Only non-secret
    // instructions belong here. Never start a nested modal loop or take the paste target.
    [DllImport("user32", SetLastError = true)]
    private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);

    internal static void Attention(string text, bool shelf = false)
    {
        var note = new Window
        {
            Title = "Draupnir Paste", ShowActivated = false, ShowInTaskbar = false, Topmost = true,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Width = 420,
            SizeToContent = SizeToContent.Height, Background = Brushes.MidnightBlue,
            Left = SystemParameters.WorkArea.Left + 18, Top = SystemParameters.WorkArea.Top + 18,
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.White, Margin = new Thickness(16) }
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
        timer.Tick += (_, _) => note.Close();
        note.Closed += (_, _) => { timer.Stop(); App.Overlay.Closed(note.Close); };
        note.MouseLeftButtonDown += (_, _) => note.Close();
        // Let WPF finish initial sizing before Win32 places it in physical
        // coordinates on a monitor that may have a different DPI.
        try
        {
            App.Overlay.Show(note.Close, shelf ? text : null);
            note.Show();
        }
        catch
        {
            App.Overlay.Closed(note.Close);
            throw;
        }
        try
        {
            var (work, scale) = DrawerPlacement.PointerMonitor();
            var (x, y) = DrawerPlacement.AttentionOrigin(work, scale);
            var handle = new WindowInteropHelper(note).Handle;
            if (!SetWindowPos(handle, -1, x, y, 0, 0, 0x0011)) // HWND_TOPMOST, no activate or resize
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            App.Problems.Clear("attention-position");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            App.Problems.Report("attention-position", CoreCode.Error,
                "Draupnir is showing notices on the primary display. " + ex.Message, App.Problems.Dismiss("attention-position"));
        }
        if (note.IsVisible) timer.Start();
    }

    internal static bool Confirm(Window? owner, string message, string accept = "Yes", string cancel = "No")
    {
        var (dialog, stack) = Dialog(owner, "Draupnir Paste", sensitive: false);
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

    private static (Window, StackPanel) Dialog(Window? owner, string title, bool sensitive = true)
    {
        var stack = new StackPanel { Margin = new Thickness(18) };
        var dialog = new Window
        {
            Title = title, Width = 480, ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.Height,
            MaxHeight = SystemParameters.WorkArea.Height * 0.9,
            Topmost = true, Content = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
        };
        if (owner is { IsVisible: true })
        {
            dialog.Owner = owner;
            dialog.ShowInTaskbar = false;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        try
        {
            if (Disclosure.Check(sensitive, () => Protect(new WindowInteropHelper(dialog).EnsureHandle())) is { } warning)
                App.Problems.Report("dialog-exclusion", CoreCode.Error, "Confirmations may appear in screenshots. " + warning,
                    App.Problems.Dismiss("dialog-exclusion"));
            else App.Problems.Clear("dialog-exclusion");
        }
        catch { dialog.Close(); throw; }
        return (dialog, stack);
    }

    internal static string? PairingInput(Window owner)
    {
        var (dialog, stack) = Dialog(owner, "Paste the pairing code from your other device");
        var password = new PasswordBox { Padding = new Thickness(6), MaxLength = 8192 };
        stack.Children.Add(password);
        dialog.Loaded += (_, _) => password.Focus();
        try { return Form(dialog, stack, "Confirm", () => null) ? password.Password : null; }
        finally { password.Clear(); }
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
    internal static void Enrollment(Window? owner, DesktopIO io, string id, string digest, CancellationToken session)
    {
        var (dialog, stack) = Dialog(owner, "Operator enrollment", sensitive: false);
        stack.Children.Add(new TextBlock
        {
            Text = "On your Worker, run npm run enroll -- followed by the device ID below. Supply the enrollment fingerprint on standard input, then turn on sync.",
            TextWrapping = TextWrapping.Wrap
        });
        stack.Children.Add(new TextBox { Text = id, IsReadOnly = true, Margin = new Thickness(0, 12, 0, 12) });
        stack.Children.Add(new TextBox { Text = digest, IsReadOnly = true, Margin = new Thickness(0, 0, 0, 12) });
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(session);
        var copy = CopyButton(io, digest, "Copy enrollment fingerprint", lifetime.Token);
        stack.Children.Add(copy);
        try { session.ThrowIfCancellationRequested(); Modal.Show(dialog); }
        finally { lifetime.Cancel(); copy.Tag = null; }
    }

    // A one-time pairing code as a QR code only (never as selectable text), with the time left
    // until it expires. Copy puts it on the clipboard concealed, cleared after 60 seconds.
    internal static void Pairing(Window? owner, DesktopIO io, string code, DateTimeOffset expires, CancellationToken session)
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
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(session);
        using var close = session.Register(() => dialog.Dispatcher.InvokeAsync(() => { if (dialog.IsVisible) dialog.Close(); }));
        var copy = CopyButton(io, code, "Copy pairing code", lifetime.Token, expires);
        code = "";
        stack.Children.Add(picture);
        stack.Children.Add(left);
        stack.Children.Add(copy);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        void Clear()
        {
            timer.Stop();
            lifetime.Cancel();
            picture.Source = null;
            copy.Tag = null;
            copy.IsEnabled = false;
        }
        void Tick()
        {
            var remaining = expires - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                left.Text = $"Expires in {(int)remaining.TotalMinutes}:{remaining.Seconds:00}";
                return;
            }
            Clear();
            picture.Visibility = Visibility.Collapsed;
            left.Text = "This pairing code expired. Close this window and pair again.";
        }
        timer.Tick += (_, _) => Tick();
        timer.Start();
        Tick();
        try { session.ThrowIfCancellationRequested(); Modal.Show(dialog); }
        finally { Clear(); }
    }

    private static BitmapImage QrCode(string value)
    {
        using var qr = QRCodeGenerator.GenerateQrCode(value, QRCodeGenerator.ECCLevel.M);
        using var png = new PngByteQRCode(qr);
        byte[] bytes = png.GetGraphic(5);
        try
        {
            using var stream = new MemoryStream(bytes);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static Button CopyButton(DesktopIO io, string value, string label, CancellationToken token, DateTimeOffset? expires = null)
    {
        var copy = new Button { Content = label, Tag = value, Padding = new Thickness(8) };
        copy.Click += async (_, _) =>
        {
            try
            {
                if (copy.Tag is not string text || expires <= DateTimeOffset.UtcNow) return;
                await io.CopyConcealedAsync(new Content("text", text), token, expires);
                if (token.IsCancellationRequested) return;
                copy.Content = expires == null ? "Copied. It clears from the clipboard in 60 seconds." :
                    "Copied. It clears in 60 seconds or when the code expires, whichever comes first.";
            }
            catch (Exception ex) { copy.Content = "Copy failed. " + ex.Message; }
        };
        return copy;
    }
}

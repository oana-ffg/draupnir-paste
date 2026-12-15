using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace Draupnir;

internal static class Identity
{
    private static readonly string FileName = Path.Combine(AppContext.BaseDirectory, "Draupnir.Identity.msix");
    internal static bool Available => File.Exists(FileName);

    [DllImport("kernel32")]
    private static extern int GetCurrentPackageFullName(ref uint length, nint name);

    internal static bool HasIdentity()
    {
        uint length = 0;
        return GetCurrentPackageFullName(ref length, 0) == 122; // ERROR_INSUFFICIENT_BUFFER
    }

    // The sparse package binds the external EXE to its identity. Newly launched
    // OCR workers acquire it immediately, even before restarting the tray app.
    internal static Task RegisterAsync()
    {
        if (Available && !HasIdentity()) return RegisterPackageAsync();
        App.Problems.Clear("ocr-identity");
        return Task.CompletedTask;
    }

    // Keep the WinRT types out of the unsigned tray process.
    private static async Task RegisterPackageAsync()
    {
        try
        {
            var options = new AddPackageOptions { ExternalLocationUri = new Uri(AppContext.BaseDirectory) };
            var result = await new PackageManager().AddPackageByUriAsync(new Uri(FileName), options);
            if (result.ExtendedErrorCode != null) throw result.ExtendedErrorCode;
            App.Problems.Clear("ocr-identity");
        }
        catch (Exception ex)
        {
            App.Problems.Report("ocr-identity", CoreCode.Error,
                $"Windows OCR is unavailable because its app identity could not be registered (0x{ex.HResult:X8}). Local OCR is used instead.",
                App.Problems.Dismiss("ocr-identity"));
        }
    }

    internal static void Remove()
    {
        if (!Available || !HasIdentity() || Package.Current.Id.Name != "Draupnir.Paste") return;
        var result = new PackageManager().RemovePackageAsync(Package.Current.Id.FullName).AsTask().GetAwaiter().GetResult();
        if (result.ExtendedErrorCode != null) throw result.ExtendedErrorCode;
    }
}

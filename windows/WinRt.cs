using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

internal static class WinRt
{
    internal const string Library = "draupnir_windows";
    internal const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;

    // WinRT UserConsentVerifierAvailability. Only the three explicit
    // "not configured" states may offer password enrollment.
    private enum Hello { Available = 0, DeviceNotPresent = 1, NotConfiguredForUser = 2, DisabledByPolicy = 3, DeviceBusy = 4 }

    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int hello_availability();

    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int register_identity(string file, string folder);

    [DefaultDllImportSearchPaths(Search)]
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int remove_identity();

    // Keep blocking WinRT waits off the WPF dispatcher.
    internal static Task<int> AvailabilityAsync(CancellationToken token) => Task.Run(hello_availability, token);

    internal static bool UseHello(int status, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Marshal.ThrowExceptionForHR(status);
        return (Hello)status switch
        {
            Hello.Available => true,
            Hello.DeviceNotPresent or Hello.NotConfiguredForUser or Hello.DisabledByPolicy => false,
            _ => throw new InvalidOperationException($"Windows Hello is unavailable ({(Hello)status}).")
        };
    }

    // Match C#/WinRT's Uri marshaler. Let WinRT interpret the original
    // Windows paths, including spaces and non-ASCII characters.
    internal static Task RegisterAsync(Uri file, Uri folder) =>
        Task.Run(() => Marshal.ThrowExceptionForHR(register_identity(file.OriginalString, folder.OriginalString)));

    internal static void Remove() =>
        Task.Run(() => Marshal.ThrowExceptionForHR(remove_identity())).GetAwaiter().GetResult();
}

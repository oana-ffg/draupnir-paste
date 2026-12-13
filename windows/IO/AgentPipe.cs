using Microsoft.Win32.SafeHandles;
using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

internal static class AgentPipe
{
    internal static async Task ListenAsync(DesktopIO desktop, CancellationToken stop)
    {
        try
        {
            using var pipe = CreatePipe();
            while (!stop.IsCancellationRequested)
            {
                await pipe.WaitForConnectionAsync(stop);
                using var expiry = CancellationTokenSource.CreateLinkedTokenSource(stop);
                expiry.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    var reply = await RespondAsync(desktop, pipe, expiry.Token);
                    if (Content.Utf8.GetByteCount(reply) >= Framing.Limit) reply = Abort("Response exceeds IPC limit.");
                    await pipe.WriteAsync(Content.Utf8.GetBytes(reply + "\n"), expiry.Token);
                    // DisconnectNamedPipe discards unread data. Wait for the
                    // client to close, with the same bounded deadline.
                    if (await pipe.ReadAsync(new byte[1], expiry.Token) != 0)
                        App.Report("Unexpected extra data on a local agent connection.");
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (OperationCanceledException) { App.Report("Local agent connection timed out."); }
                catch (IOException) { App.Report("Local agent disconnected before receiving its reply."); }
                finally { pipe.Disconnect(); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        catch (Exception ex) { App.Report($"Agent pipe unavailable ({ex.GetType().Name})."); }
    }

    private static string Abort(string error) => JsonSerializer.Serialize(new { ok = false, status = "aborted", error });

    private static async Task<string> RespondAsync(DesktopIO desktop, Stream pipe, CancellationToken token)
    {
        try
        {
            var request = await Framing.ReadLineAsync(pipe, token);
            using var input = JsonDocument.Parse(request);
            if (input.RootElement.GetProperty("op").GetString() == "target")
                return JsonSerializer.Serialize(new { ok = true, target = WindowTarget.Foreground().Id });

            // Never route pipe input to draupnir_call. The injection envelope
            // stays in-process even on validation or delivery failures.
            var reply = await Core.AgentAsync(request).WaitAsync(token);
            using var output = JsonDocument.Parse(reply);
            var result = output.RootElement;
            if (!result.TryGetProperty("inject", out var inject))
            {
                if (result.GetProperty("ok").GetBoolean()) App.Refresh();
                return reply;
            }
            if (!result.GetProperty("ok").GetBoolean() || !inject.GetBoolean()) return Abort("Injection refused.");
            var target = WindowTarget.Foreground();
            if (result.GetProperty("target").GetString() != target.Id) return Abort("Target lost focus.");
            var clip = new Content("text", result.GetProperty("text").GetString()!);
            var status = await desktop.PasteAsync(target, clip, false, token);
            App.Refresh();
            return JsonSerializer.Serialize(new { ok = true, status, delivery = "delivery_unverified" });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (ex is InvalidOperationException) App.Report("Agent paste refused. Verify target focus and integrity level.");
            return Abort("Invalid request or unsafe paste target. Check clipboard formats, focus and elevation.");
        }
    }

    // Equivalent to CurrentUserOnly plus explicit owner for CLI verification,
    // exclusive first instance, and PIPE_REJECT_REMOTE_CLIENTS even for this SID.
    private static NamedPipeServerStream CreatePipe()
    {
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ?? throw new InvalidOperationException("Missing user SID.");
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW($"O:{sid}D:P(A;;GA;;;{sid})", 1, out var descriptor, 0))
            throw new IOException("Cannot secure agent pipe.");
        try
        {
            var attrs = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            var handle = CreateNamedPipeW(@"\\.\pipe\Draupnir.Paste.v1." + sid, 0x40080003, 0x08,
                1, 8192, 8192, 5000, ref attrs);
            if (handle.IsInvalid) throw new IOException("Cannot own agent pipe.");
            return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
        }
        finally { LocalFree(descriptor); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Size; public nint Descriptor; public int Inherit; }
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint mode, uint flags, uint count,
        uint outputSize, uint inputSize, uint timeout, ref SecurityAttributes attributes);
    [DllImport("advapi32", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string value,
        uint revision, out nint descriptor, nint length);
    [DllImport("kernel32")] private static extern nint LocalFree(nint handle);
}

using Microsoft.Win32.SafeHandles;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// The local agent endpoint (docs/agent.md): one request and one reply per connection. A supervisor
// recreates the pipe with backoff whenever it fails, and shows a problem until it works again.
[SupportedOSPlatform("windows")]
internal sealed class AgentPipe : IDisposable
{
    internal const string Problem = "agent-pipe", ConnectionProblem = "agent-connection";
    private static readonly TimeSpan Transfer = TimeSpan.FromSeconds(5), FirstRetry = TimeSpan.FromSeconds(1),
        LastRetry = TimeSpan.FromSeconds(30);
    private readonly string name;
    private readonly Func<string, CancellationToken, Task<string>> respond;
    private readonly Problems problems;
    private readonly CancellationTokenSource stop = new();
    private readonly Task listener;

    // respond answers one request; its token cancels on shutdown, timeout or disconnect.
    internal AgentPipe(string name, Func<string, CancellationToken, Task<string>> respond, Problems problems)
    {
        this.name = name;
        this.respond = respond;
        this.problems = problems;
        listener = Task.Run(SuperviseAsync);
    }

    // The pipe name for the current user.
    internal static string UserPipe()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return "Draupnir.Paste.v1." + (identity.User?.Value ?? throw new InvalidOperationException("Windows did not report the user SID."));
    }

    private async Task SuperviseAsync()
    {
        var delay = FirstRetry;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = CreatePipe(name);
                problems.Clear(Problem);
                delay = FirstRetry;
                while (true) await ServeAsync(pipe);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                problems.Report(Problem, CoreCode.Error, $"Agents cannot reach Draupnir ({ex.Message}). Draupnir keeps retrying.");
            }
            try { await Task.Delay(delay, stop.Token); }
            catch (OperationCanceledException) { return; }
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, LastRetry.Ticks));
        }
    }

    // Answer one connection. Failures of a single connection are counted, and the pipe stays up.
    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        await pipe.WaitForConnectionAsync(stop.Token);
        try
        {
            using var self = Process.GetCurrentProcess();
            if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint session))
                throw new IOException("Windows could not identify the client session.", new Win32Exception(Marshal.GetLastPInvokeError()));
            if (session != self.SessionId) throw new InvalidDataException("The agent is in another Windows session.");
            string request;
            using (var reading = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
            {
                reading.CancelAfter(Transfer);
                request = await Framing.ReadLineAsync(pipe, reading.Token);
            }
            using var watching = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            var peer = pipe.ReadAsync(new byte[1].AsMemory(), watching.Token).AsTask();
            try
            {
                string reply = await AgentConnection.RespondAsync(peer, token => AnswerAsync(request, token), stop.Token);
                if (Content.Utf8.GetByteCount(reply) >= Framing.Limit)
                    reply = AgentBroker.Failure(CoreCode.TooLarge, "The reply exceeds the agent message limit.");
                watching.CancelAfter(Transfer);
                await pipe.WriteAsync(Content.Utf8.GetBytes(reply + "\n"), watching.Token);
                // DisconnectNamedPipe discards unread data: wait until the client closes its end.
                if (await peer != 0) throw new InvalidDataException("An agent sent more than one request on a connection.");
            }
            finally
            {
                // A read from this connection must never consume the next client's request.
                watching.Cancel();
                if (!peer.IsCompleted)
                {
                    try { await peer; }
                    catch (OperationCanceledException) when (watching.IsCancellationRequested)
                    {
                        // This connection's read has stopped.
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { Failed("An agent connection timed out."); }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { Failed("An agent connection failed. " + ex.Message); }
        finally { pipe.Disconnect(); }
    }

    private async Task<string> AnswerAsync(string request, CancellationToken token)
    {
        try { return await respond(request, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Failed($"Draupnir failed to answer an agent request ({ex.GetType().Name}).");
            return AgentBroker.Failure(CoreCode.Error, "Draupnir failed to handle the request.");
        }
    }

    private void Failed(string message) =>
        problems.Tally(ConnectionProblem, CoreCode.Error, count => count == 1 ? message : $"{message} ({count} agent connections failed.)");

    // Owner-only access, first instance only and no remote clients, even for this user's SID.
    private static NamedPipeServerStream CreatePipe(string name)
    {
        using var identity = WindowsIdentity.GetCurrent();
        string sid = identity.User?.Value ?? throw new InvalidOperationException("Windows did not report the user SID.");
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW($"O:{sid}D:P(A;;GA;;;{sid})", 1, out var descriptor, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var attributes = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            // PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE; PIPE_REJECT_REMOTE_CLIENTS.
            var handle = CreateNamedPipeW(@"\\.\pipe\" + name, 0x40080003, 0x08, 1, 8192, 8192, 5000, ref attributes);
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            return new NamedPipeServerStream(PipeDirection.InOut, true, false, handle);
        }
        finally { LocalFree(descriptor); }
    }

    // Stop listening and wait for the listener, so a new pipe can take the name.
    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
        if (!listener.Wait(TimeSpan.FromSeconds(3)))
            problems.Report(Problem, CoreCode.Error, "The agent endpoint did not stop in time. Restart Draupnir if agents cannot connect.",
                problems.Dismiss(Problem));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Size; public nint Descriptor; public int Inherit; }
    [DllImport("kernel32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name, uint mode, uint flags, uint count,
        uint outputSize, uint inputSize, uint timeout, ref SecurityAttributes attributes);
    [DllImport("advapi32", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string value,
        uint revision, out nint descriptor, nint length);
    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);
    [DllImport("kernel32")] private static extern nint LocalFree(nint handle);
}

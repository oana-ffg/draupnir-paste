using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

internal static class ImageProcessTests
{
    private enum Launch { Success, AttachFailure, Stop }
    private enum Phase { Finish, Read, Write, Timeout, Failure }

    internal static async Task RunAsync()
    {
        foreach (var launch in Enum.GetValues<Launch>())
            await TestRun.Portable($"worker attachment {launch}", () => AttachmentAsync(launch));
        foreach (var phase in Enum.GetValues<Phase>())
            await TestRun.Portable($"image worker {phase}", () => InterruptAsync(phase));
    }

    private static async Task AttachmentAsync(Launch launch)
    {
        using var stop = new CancellationTokenSource();
        // This stand-in cannot stop the child. Disposing it cannot mask a missing Kill.
        using var handle = new MemoryStream();
        using var child = TestRun.StartChild(launch == Launch.Success ? "--image-failed" : "--image-blocked");
        using var observer = Process.GetProcessById(child.Id);
        var exited = observer.WaitForExitAsync();
        try
        {
            Check(await child.StandardOutput.ReadLineAsync().Bounded("worker ready") == "ready", "worker is alive before attachment");
            ImageProcess Attach() => ImageProcess.Attach(child, ex => throw new Exception("worker termination failed", ex), stop.Token, _ =>
            {
                if (launch == Launch.AttachFailure) throw new IOException("job rejected");
                if (launch == Launch.Stop) stop.Cancel();
                return handle;
            });

            if (launch == Launch.Success)
            {
                using (Attach())
                {
                    Check(handle.CanRead && child.Id == observer.Id, "the running worker owns both resources");
                    child.StandardInput.Close();
                    await exited.Bounded("worker finished");
                }
            }
            else if (launch == Launch.AttachFailure)
                Throws<IOException>(() => Attach(), "job attachment failed");
            else
                Throws<OperationCanceledException>(() => Attach(), "a stop during job attachment cancels launch");

            Throws<InvalidOperationException>(() => _ = child.Id, "the process object was disposed");
            Check(handle.CanRead == (launch == Launch.AttachFailure), "only an acquired job handle is closed");
            await exited.Bounded($"worker terminated after {launch}");
        }
        finally
        {
            if (!observer.HasExited) observer.Kill();
            await exited.Bounded("worker cleanup");
        }
    }

    private static async Task InterruptAsync(Phase phase)
    {
        using var stop = new CancellationTokenSource();
        var child = TestRun.StartChild(phase == Phase.Failure ? "--image-failed" : "--image-blocked");
        using var worker = new ImageProcess(child, ex => throw new Exception("worker termination failed", ex), stop.Token);
        Check(await child.StandardOutput.ReadLineAsync().Bounded("image child ready") == "ready", "image helper started");
        // The blocked child consumes no input. Fill the pipe for the write case,
        // otherwise send just a small frame so the parent reaches the reply.
        var sending = worker.StartAsync(1, new("png", "", new byte[phase == Phase.Write ? 2 * 1024 * 1024 : 1]), TestRun.Limit);
        Task? pending = null;
        if (phase == Phase.Write) pending = sending;
        else
        {
            await sending.Bounded("image request");
            if (phase == Phase.Read) pending = worker.ReadAsync(1024);
        }
        Check(pending == null || !pending.IsCompleted, "the pipe operation is pending before cancellation");

        if (phase == Phase.Timeout) worker.Extend(TimeSpan.Zero);
        if (phase is Phase.Failure or Phase.Timeout) await child.WaitForExitAsync().Bounded("worker failure");
        stop.Cancel();
        await child.WaitForExitAsync().Bounded("killed worker");
        // Force HasExited before FinishAsync, exactly as with a synchronous pipe
        // that only returned EOF once the process had already died.
        if (phase == Phase.Timeout)
        {
            const string timeout = "Reading the image took too long.";
            var read = await Reject<IOException>(() => worker.ReadAsync(1024));
            var finish = await Reject<IOException>(worker.FinishAsync);
            Check(read.Message == timeout && finish.Message == timeout, "both read and finish identify the worker timeout");
            return;
        }
        if (phase == Phase.Failure)
        {
            var crash = await Reject<IOException>(worker.FinishAsync);
            Check(child.ExitCode == 3 && crash.Message.Contains("exit code 3", StringComparison.Ordinal),
                "a crash retains the child's exit code after a late stop");
            return;
        }
        try { await (pending ?? worker.FinishAsync()).Bounded("stopped worker"); }
        catch (OperationCanceledException ex) when (ex.CancellationToken == stop.Token) { return; }
        throw new Exception("Expected the original caller stop token.");
    }
}

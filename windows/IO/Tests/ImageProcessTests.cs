using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

internal static class ImageProcessTests
{
    private enum Phase { Finish, Read, Write, Timeout, Failure }

    internal static async Task RunAsync()
    {
        await TestRun.Portable(nameof(InterruptedLaunch), InterruptedLaunch);
        foreach (var phase in Enum.GetValues<Phase>())
            await TestRun.Portable($"image worker {phase}", () => InterruptAsync(phase));
    }

    private static void InterruptedLaunch()
    {
        using var stop = new CancellationTokenSource();
        using var handle = new MemoryStream();
        using var child = TestRun.StartChild("--image-blocked");
        Throws<OperationCanceledException>(() => ImageProcess.Attach(child, ex => throw new Exception("worker termination failed", ex), stop.Token, _ =>
        {
            // Stop after acquiring a job, before the worker takes ownership.
            stop.Cancel();
            return handle;
        }), "a stop during job attachment cancels launch");
        Check(!handle.CanRead, "failed launch releases the job handle");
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

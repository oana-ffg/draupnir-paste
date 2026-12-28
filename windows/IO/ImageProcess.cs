using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// One worker process. Windows process streams can block inside a synchronous pipe read even
// after cancellation, so a deadline kills the process, which releases the read. Running past the
// deadline fails with IOException; stop cancels with OperationCanceledException.
internal sealed class ImageProcess(Process process, Action<Exception> failed, CancellationToken stop, IDisposable? job = null) : IDisposable
{
    private enum Interruption { None, Stop, Timeout }
    private volatile Interruption interrupted;
    private readonly CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
    private CancellationTokenRegistration kill;

    internal static ImageProcess Attach(Process process, Action<Exception> failed, CancellationToken stop,
        Func<Process, IDisposable> attachJob)
    {
        IDisposable? handle = null;
        try
        {
            handle = attachJob(process);
            stop.ThrowIfCancellationRequested();
            return new ImageProcess(process, failed, stop, handle);
        }
        catch
        {
            using (process)
            using (handle)
                WorkerJob.Stop(process.Kill, () => process.HasExited, failed);
            throw;
        }
    }

    private void Interrupt()
    {
        // Remember why we killed the child before a broken pipe or EOF wakes
        // the reader. A later stop must not hide a crash or an OCR timeout.
        WorkerJob.Stop(() =>
        {
            if (process.HasExited) return;
            interrupted = stop.IsCancellationRequested ? Interruption.Stop : Interruption.Timeout;
            process.Kill();
        }, () => process.HasExited, failed);
    }

    private Exception? Failure(Exception error)
    {
        var reason = interrupted;
        if (error is OperationCanceledException cancelled && cancelled.CancellationToken == deadline.Token)
        {
            // The async pipe may observe cancellation before Interrupt runs.
            if (reason == Interruption.None)
                reason = stop.IsCancellationRequested ? Interruption.Stop : Interruption.Timeout;
        }
        else if (error is not IOException) return null;
        return reason switch
        {
            Interruption.Stop => new OperationCanceledException("Image processing was stopped.", error, stop),
            Interruption.Timeout => new IOException("Reading the image took too long.", error),
            _ => null
        };
    }

    internal async Task StartAsync(byte mode, Content clip, TimeSpan time)
    {
        stop.ThrowIfCancellationRequested();
        deadline.CancelAfter(time);
        kill = deadline.Token.Register(Interrupt);
        var input = process.StandardInput.BaseStream;
        var bytes = clip.Data ?? throw new InvalidDataException("The image has no data.");
        try
        {
            await input.WriteAsync(new[] { mode, ImagePolicy.KindCode(clip.Kind) }, deadline.Token);
            await input.WriteAsync(BitConverter.GetBytes(bytes.Length), deadline.Token);
            await input.WriteAsync(bytes, deadline.Token);
            process.StandardInput.Close();
        }
        catch (Exception ex) when (Failure(ex) is { } failure) { throw failure; }
    }

    // Allow more time for the next reply part.
    internal void Extend(TimeSpan time) => deadline.CancelAfter(time);

    // The next reply part. When the worker stops early, its exit code says why.
    internal async Task<byte[]> ReadAsync(int cap)
    {
        try
        {
            try { return await ReadBytesAsync(process.StandardOutput.BaseStream, cap, deadline.Token); }
            catch (EndOfStreamException)
            {
                await process.WaitForExitAsync(deadline.Token);
                throw new IOException(process.ExitCode switch
                {
                    3 => "The image is too large.",
                    4 => "The image data does not match its format.",
                    _ => $"The image could not be read (exit code {process.ExitCode})."
                });
            }
        }
        catch (Exception ex) when (Failure(ex) is { } failure) { throw failure; }
    }

    internal async Task FinishAsync()
    {
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            if (process.ExitCode != 0) throw new IOException($"The image worker failed (exit code {process.ExitCode}).");
        }
        catch (Exception ex) when (Failure(ex) is { } failure) { throw failure; }
    }

    public void Dispose()
    {
        kill.Dispose();
        if (job != null) job.Dispose();
        else if (!process.HasExited) WorkerJob.Stop(process.Kill, () => process.HasExited, failed);
        process.Dispose();
        deadline.Dispose();
    }

    internal static async Task<byte[]> ReadBytesAsync(Stream stream, int cap, CancellationToken token, int reserve = 0)
    {
        byte[] prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, token);
        int size = BitConverter.ToInt32(prefix);
        if (size < 0 || size > cap) throw new InvalidDataException("A worker message exceeds its limit.");
        byte[] data = new byte[checked(size + reserve)];
        await stream.ReadExactlyAsync(data.AsMemory(reserve), token);
        return data;
    }
}

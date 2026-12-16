using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

internal static class TransactionTests
{
    private static ClipboardData Payload() => new([(13u, new byte[] { 2 }), (0xC123u, new byte[] { 4 })]);
    private static Task<ClipboardData> PrepareCopy(CancellationToken _) => Task.FromResult(Payload());
    private static readonly PasteTimings Quick = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);

    internal sealed class Target(MemoryClipboard board) : IPasteTarget
    {
        internal Action? Focus, Prepared, VerifyAction, BeforeSend, AfterSend;
        internal bool Higher, Sent;
        internal bool Released = true;
        internal uint? Reader = FrameProcess;
        internal byte? Received;
        internal const uint FrameProcess = 42;
        public bool Elevated() => Higher;
        public Task FocusAsync(bool activate, CancellationToken token) { Focus?.Invoke(); return Task.CompletedTask; }
        public void PrepareInput() => Prepared?.Invoke();
        public void Verify() => VerifyAction?.Invoke();
        public bool SendPaste()
        {
            BeforeSend?.Invoke();
            Sent = true;
            if (Reader is { } process) Received = board.Request(process);
            AfterSend?.Invoke();
            return Released;
        }
    }

    internal sealed class Fixture : IDisposable
    {
        internal readonly MemoryClipboard Board = new();
        internal readonly ManualClock Clock = new();
        internal readonly Problems Problems;
        internal readonly ClipboardHost Host;
        internal readonly Target Target;
        internal readonly PasteFlow Flow;
        internal int Failures, Stuck;
        internal Fixture(Action<string, ClipboardHost.Placed>? trace = null)
        {
            Board.Foreign(1);
            Target = new(Board);
            Problems = new(Clock);
            Host = new(Board, Problems, Clock, _ => Failures++, () => Board.Excluded) { Trace = trace };
            Flow = new(Host, Clock, () => Stuck++);
        }
        internal Task<ClipboardSnapshot> Snapshot() => Host.SnapshotAsync(TimeSpan.FromSeconds(1), default);
        internal async Task<PasteOutcome> Run(bool sensitive = true, CancellationToken token = default, DateTimeOffset? deadline = null)
        {
            var prior = await Snapshot();
            return await new PasteSession(Host, Quick, Clock, () => Stuck++)
                .RunAsync(prior, Payload(), sensitive, Target, true, deadline ?? DateTimeOffset.MaxValue, token);
        }
        public void Dispose() { Board.Busy = false; Host.Dispose(); }
    }

    internal static async Task RunAsync()
    {
        await TestRun.Portable(nameof(FormatQueryRace), FormatQueryRace);
        await TestRun.Portable(nameof(SynthesisMismatch), SynthesisMismatch);
        await TestRun.Portable(nameof(UnverifiedPlacement), UnverifiedPlacement);
        await TestRun.Portable(nameof(RestoredConversions), RestoredConversions);
        await TestRun.Portable(nameof(ClosingGeneration), ClosingGeneration);
        await TestRun.Portable(nameof(OwnershipChanges), OwnershipChanges);
        await TestRun.Portable(nameof(Generations), Generations);
        await TestRun.Portable(nameof(Faults), Faults);
        await TestRun.Portable(nameof(ExplicitCopy), ExplicitCopy);
        await TestRun.Portable(nameof(CopyLifetime), CopyLifetime);
        await TestRun.Portable(nameof(HumanSessionAsync), HumanSessionAsync);
        await TestRun.Portable(nameof(Protection), Protection);
        await TestRun.Portable(nameof(Rendering), Rendering);
        await TestRun.Portable(nameof(RenderAll), RenderAll);
        await TestRun.Portable(nameof(FinalSettlement), FinalSettlement);
        await TestRun.Portable(nameof(PendingAtClose), PendingAtClose);
        await TestRun.Portable(nameof(Cleanup), Cleanup);
        await TestRun.Portable(nameof(Fallback), Fallback);
        await TestRun.Portable(nameof(DestructivePaste), DestructivePaste);
        await TestRun.Portable(nameof(InterruptedOffer), InterruptedOffer);
        await TestRun.Portable($"{nameof(TransactionTests)}.{nameof(StoppedClipboardAsync)}", StoppedClipboardAsync);
    }

    private static async Task StoppedClipboardAsync()
    {
        foreach (bool elevated in new[] { false, true })
        {
            using var f = new Fixture();
            f.Target.Higher = elevated;
            try
            {
                await f.Flow.PasteAsync(f.Target, Payload(), true, null, f.Board.Sequence,
                    () => { f.Host.BeginShutdown(); return Task.CompletedTask; }, default);
                throw new Exception("paste or fallback during shutdown");
            }
            catch (PasteRefusedException ex)
            {
                Check(ex.Code == CoreCode.Refused && ex.Cleanup == null && f.Board.Empties == 0 &&
                    f.Board.Text == 1 && !f.Target.Sent, "closing before a human paste or fallback does not write");
            }
        }
        using var fallback = new Fixture();
        fallback.Target.Higher = true;
        fallback.Board.Fail = (attempt, format) =>
        {
            if (attempt == 1 && format == 13) fallback.Host.BeginShutdown();
            return false;
        };
        try
        {
            await fallback.Flow.PasteAsync(fallback.Target, Payload(), true, null, fallback.Board.Sequence, () => Task.CompletedTask, default);
            throw new Exception("fallback while closing");
        }
        catch (PasteRefusedException ex)
        {
            Check(ex.Code == CoreCode.Refused && ex.Cleanup == SettleResult.Done && fallback.Board.Text == 1 &&
                fallback.Board.Empties == 2, "shutdown during fallback rolls back the partial copy");
        }

        using var delivered = new Fixture();
        delivered.Target.AfterSend = () => delivered.Board.Stopped = true;
        Check(await delivered.Run() is { Delivered: true, Status: "restore_failed" } && delivered.Target.Received == 2,
            "a pump failure after input cannot turn delivery into a refusal");
    }

    private static async Task InterruptedOffer()
    {
        foreach (bool expired in new[] { false, true })
        {
            using var f = new Fixture();
            using var cancel = new CancellationTokenSource();
            var deadline = f.Clock.Now.AddSeconds(1);
            f.Target.VerifyAction = () =>
            {
                if (expired) f.Clock.Now = deadline;
                cancel.Cancel();
                f.Board.Busy = true;
            };
            try { await f.Run(token: cancel.Token, deadline: deadline); throw new Exception("paste should stop"); }
            catch (PasteRefusedException ex)
            {
                Check(!f.Target.Sent && ex.CleanupFailed && ex.Code == (expired ? CoreCode.Expired : CoreCode.Refused),
                    "cancellation after publication keeps the cause and deferred cleanup");
            }
        }
    }

    private static async Task FormatQueryRace()
    {
        static void FailQuery(MemoryClipboard board, int error, bool replaced = false)
        {
            board.QueriedFormats = () =>
            {
                board.QueriedFormats = null;
                if (replaced) board.Foreign(9);
                else if (error == 122) board.Amend(0xC456, 3);
                throw new Win32Exception(error);
            };
        }

        using var paste = new Fixture();
        FailQuery(paste.Board, 122);
        await Reject<PasteRefusedException>(() => paste.Run());
        Check(!paste.Target.Sent && paste.Board.Text == 1 && paste.Failures == 0 &&
            paste.Problems.Current is [{ Key: ClipboardHost.RestoreProblem }],
            "a growing format list on our placement warns once and restores without a native error");

        using var copy = new Fixture();
        FailQuery(copy.Board, 122);
        await copy.Host.CopyAsync(Payload(), true, null, default);
        var warning = copy.Problems.Current.Single();
        Check(copy.Board.Text == 2 && warning.Key == ClipboardHost.RestoreProblem, "a concealed copy warns at close");
        await warning.Action!.Run().Bounded("dismiss change before expiry");
        await ExpireCopyAsync(copy);
        Check(copy.Board.Data.Count == 0 && copy.Failures == 0 && copy.Problems.Current.Count == 0,
            "expiry clears the concealed copy without repeating a dismissed warning");

        using var newer = new Fixture();
        FailQuery(newer.Board, 122, replaced: true);
        await Reject<PasteRefusedException>(() => newer.Run());
        Check(!newer.Target.Sent && newer.Board.Text == 9 && newer.Failures == 0 && newer.Problems.Current.Count == 0,
            "a new owner during the format query wins without a warning");

        using var error = new Fixture();
        FailQuery(error.Board, 5);
        await Reject<PasteRefusedException>(() => error.Run());
        Check(!error.Target.Sent && error.Board.Text == 1 && error.Failures == 1 && error.Problems.Current.Count == 0,
            "other native errors block input and are reported once");
    }

    private static async Task ExpireCopyAsync(Fixture copy)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        copy.Board.Closed = () => closed.TrySetResult();
        copy.Clock.AdvanceTo(copy.Clock.Now + ClipboardHost.ConcealedLife);
        await closed.Task.Bounded("concealed expiry after synthesis mismatch");
    }

    private static async Task SynthesisMismatch()
    {
        using var missing = new Fixture();
        missing.Board.SkipTextConversions = true;
        await Reject<PasteRefusedException>(() => missing.Run());
        Check(!missing.Target.Sent && missing.Board.Text == 1, "an unexpected zero delta cannot verify an offer");

        foreach (bool wrongDelta in new[] { true, false })
        {
            void AlterClose(MemoryClipboard board)
            {
                board.Closed = () =>
                {
                    if (board.Owner == null) return;
                    board.Closed = null;
                    if (wrongDelta) board.Amend(16, 7); // same IDs, one extra increment
                    else { board.Data.Remove(7u); board.Data[9] = [7]; } // same delta, unexpected ID
                };
            }

            using var paste = new Fixture();
            AlterClose(paste.Board);
            try { await paste.Run(); throw new Exception("unexpected paste"); }
            catch (PasteRefusedException ex)
            {
                Check(ex.Reason == PasteRefusal.ClipboardChanged && !paste.Target.Sent &&
                    ex.Cleanup == SettleResult.Done && paste.Board.Text == 1 && paste.Board.Owner is not ClipboardHost.Offer,
                    "an unverified conversion blocks input and restores the snapshot");
            }
            Check(paste.Problems.Current.Single().Key == ClipboardHost.RestoreProblem, "a conversion mismatch is visible");

            foreach (var cleanup in new[] { "lock", "expiry", "quit" })
            {
                using var copy = new Fixture();
                AlterClose(copy.Board);
                await copy.Host.CopyAsync(Payload(), true, null, default);
                Check(copy.Board.Text == 2, "the concealed bytes were placed");
                if (cleanup == "quit") copy.Host.Dispose();
                else if (cleanup == "lock") await copy.Host.RevokeAsync();
                else await ExpireCopyAsync(copy);
                Check(copy.Board.Data.Count == 0 && copy.Problems.Current.Single().Key == ClipboardHost.RestoreProblem &&
                    copy.Failures == 0, $"{cleanup} withdraws a mismatched concealed copy and reports once");
            }

            using var blocked = new Fixture();
            AlterClose(blocked.Board);
            await blocked.Host.CopyAsync(Payload(), true, null, default);
            blocked.Board.Busy = true;
            await blocked.Host.RevokeAsync();
            Check(blocked.Problems.Current.Any(p => p.Key == ClipboardHost.CleanupProblem), "an occupied clipboard defers cleanup");
            blocked.Board.Busy = false;
            Check((await blocked.Snapshot()).Data.Formats.Count == 0, "deferred revocation clears a mismatched copy");
        }
    }

    private static async Task UnverifiedPlacement()
    {
        foreach (bool quit in new[] { false, true })
        {
            using var f = new Fixture();
            var offer = f.Host.Prepare(await f.Snapshot(), Payload(), sensitive: false);
            try
            {
                f.Board.SkipTextConversions = true;
                await f.Host.PublishAsync(offer, DateTimeOffset.MaxValue, default);
                Check(offer.Unverified && offer.Generation == f.Board.Sequence && !offer.Invalidated,
                    "the zero-delta offer has matching sequence numbers but missing formats");
                Check(!f.Host.Current(offer), "the input thread independently rejects an unverified generation");
                Check(!await f.Host.ArmAsync(offer, default), "the clipboard thread refuses to arm an unverified generation");
                Check(f.Board.Request(88) == null && !offer.ReadEarly,
                    "an unverified ordinary offer cannot render even without the sensitive early-read guard");

                f.Board.SkipTextConversions = false;
                if (quit) f.Host.Dispose();
                else offer.RenderAll();
                Check(offer.Result == SettleResult.Done && f.Board.Text == 1, "final cleanup restores even an unverified ordinary offer");
                if (!quit) Check((await f.Snapshot()).Unrestorable == null,
                    "render-all verifies the restored placement after close-time conversions");
            }
            finally { offer.Release(); }
        }

        using var copy = new Fixture();
        copy.Board.SkipTextConversions = true;
        await copy.Host.CopyAsync(Payload(), true, null, default);
        Check((await copy.Snapshot()).Unrestorable != null && copy.Board.Reads.Count == 0,
            "a concealed copy without verified conversions does not bypass snapshot protection");

        using var amended = new Fixture();
        await amended.Host.CopyAsync(Payload(), true, null, default);
        Check(amended.Problems.Current.Count == 0, "the original concealed copy verified");
        amended.Board.Amend(0xC456, 3);
        await ExpireCopyAsync(amended);
        Check(amended.Board.Data.Count == 0 && amended.Problems.Current is [{ Key: ClipboardHost.RestoreProblem }],
            "expiry warns about an amendment made after a verified close");
    }

    private static async Task RestoredConversions()
    {
        foreach (var (source, alias) in new[] { (ClipboardFormats.Dib, 2u), (ClipboardFormats.EnhancedMetafile, 3u) })
        {
            uint? settling = null, rendered = null;
            using var f = new Fixture((_, placement) =>
            {
                if (placement is ClipboardHost.Offer { Armed: true, Invalidated: true, Gone: false })
                    settling = placement.Generation;
            });
            f.Board.AdvanceOnRender = true;
            f.Target.AfterSend = () => rendered = f.Board.Sequence;
            f.Board.Data.Clear();
            f.Board.Data[source] = [42];
            Check(await f.Run() is { Delivered: true, Status: "restored" }, "paste over a foreign graphic restores");
            Check(settling != null && settling == rendered, "trace observes the live rendered generation before restoration");
            Check(f.Board.Data[source] is [42] && f.Board.Data.ContainsKey(alias) &&
                f.Board.Writes.All(write => write.Format != alias) && f.Board.Text == null,
                "restore writes graphic data and Windows supplies the corresponding GDI handle");
            Check((await f.Snapshot()).Unrestorable == null && f.Problems.Current.Count == 0,
                "a verified graphic restore remains usable for the next paste");
        }
    }

    // The in-memory host runs a free opening synchronously. Use a real second
    // Write to replace the placement under the same window, including retirement.
    private static void CopyOnSameWindow(Fixture f, byte value)
    {
        var copy = f.Host.CopyAsync(new([(ClipboardFormats.Unicode, new[] { value })]), false, null, default);
        Check(copy.IsCompleted, "the second copy completed at the chosen boundary");
        copy.GetAwaiter().GetResult();
    }

    private static async Task ClosingGeneration()
    {
        foreach (bool advance in new[] { false, true })
        {
            using var f = new Fixture();
            f.Board.AdvanceOnRender = advance;
            Check(await f.Run() is { Delivered: true, Status: "restored" } && f.Target.Received == 2 && f.Board.Text == 1,
                "formats synthesized on close belong to the offer and the restored clipboard");
            var snapshot = await f.Snapshot();
            Check(snapshot.Unrestorable == null && snapshot.Sequence == f.Board.Sequence &&
                snapshot.Data.Formats.Select(x => x.Format).ToHashSet().IsSupersetOf([1u, 7u, 13u, 16u]),
                "the protected restore includes automatic text encodings and locale");
        }
        using (var reading = new Fixture())
        {
            await reading.Host.CopyAsync(Payload(), true, null, default);
            reading.Board.Closed = () =>
            {
                reading.Board.Closed = null;
                CopyOnSameWindow(reading, 7);
            };
            var snapshot = await reading.Snapshot();
            await reading.Host.RevokeAsync();
            Check(snapshot.Sequence != reading.Board.Sequence && reading.Board.Text == 7,
                "a read-only close cannot promote a later write into the snapshot or the expiring copy");
        }
        using (var bitmap = new Fixture())
        {
            await bitmap.Host.CopyAsync(new([(ClipboardFormats.DibV5, Dib.V5(1, 1, new byte[4]))]), true, null, default);
            Check((await bitmap.Snapshot()).ConcealedUntil != null, "automatic bitmap and DIB formats preserve ownership");
            await bitmap.Host.RevokeAsync();
            Check(bitmap.Board.Data.Count == 0, "lock clears the concealed bitmap after format synthesis");
        }
        foreach (var competing in new Action<Fixture>[]
        {
            f => f.Board.Foreign(7), f => CopyOnSameWindow(f, 7),
            f => f.Board.QueriedFormats = () => f.Board.Foreign(7)
        })
        {
            using var f = new Fixture();
            f.Board.Closed = () =>
            {
                if (f.Board.Owner is not ClipboardHost.Offer) return;
                f.Board.Closed = null;
                competing(f);
            };
            await Reject<PasteRefusedException>(() => f.Run());
            Check(!f.Target.Sent && f.Board.Empties == (f.Board.Owned ? 2 : 1) && f.Board.Text == 7,
                "a second copy between close and sampling cannot be adopted even on the same window");
        }
        foreach (uint format in new uint[] { 13, 0xC456 })
        {
            using var f = new Fixture();
            f.Target.VerifyAction = () => f.Board.Amend(format, 7);
            await Reject<PasteRefusedException>(() => f.Run());
            Check(!f.Target.Sent && f.Board.Text == 1 && f.Problems.Current.Single().Key == ClipboardHost.RestoreProblem,
                "adding or rewriting a format without emptying blocks input but leaves the offer ours to restore");
        }
    }

    private static async Task OwnershipChanges()
    {
        foreach (var cleanup in new[] { "lock", "expiry", "quit" })
        {
            using var f = new Fixture();
            await f.Host.CopyAsync(Payload(), true, null, default);
            var first = (ClipboardHost.Placed)f.Board.Owner!;
            f.Board.Foreign(7);
            Check(!first.Gone && f.Board.Owner == first && !f.Board.Owned,
                "the window has had no notification of the foreign write");
            if (cleanup == "lock") await f.Host.RevokeAsync();
            else if (cleanup == "expiry") await ExpireCopyAsync(f);
            else f.Host.Dispose();
            Check(f.Board.Text == 7 && f.Board.Empties == 1 && f.Problems.Current.Count == 0,
                $"live ownership protects a foreign copy at {cleanup}");

            if (cleanup == "quit") continue;
            await f.Host.CopyAsync(Payload(), true, null, default);
            var next = (ClipboardHost.Placed)f.Board.Owner!;
            Check(first.Gone && !next.Gone && f.Board.Owned, "a later write retires the old placement");
            await f.Host.RevokeAsync();
            Check(f.Board.Data.Count == 0 && f.Board.Owner == null && next.Gone, "a later concealed copy is cleared");
        }

        using var displaced = new Fixture();
        var offer = displaced.Host.Prepare(await displaced.Snapshot(), Payload(), true);
        try
        {
            await displaced.Host.PublishAsync(offer, DateTimeOffset.MaxValue, default);
            Check(await displaced.Host.ArmAsync(offer, default), "the offer is active");
            displaced.Board.Foreign(9);
            offer.Generation = displaced.Board.Sequence; // isolate owner identity even for a matching counter
            Check(!offer.Gone && !displaced.Host.Current(offer), "a foreign owner blocks input without a notification");
            Check(await displaced.Host.SettleAsync(offer, Settlement.Restore, TimeSpan.Zero) == SettleResult.Superseded &&
                displaced.Board.Text == 9, "a foreign owner blocks restoration");
        }
        finally { offer.Release(); }

        using var same = new Fixture();
        await same.Host.CopyAsync(Payload(), false, null, default);
        var previous = (ClipboardHost.Placed)same.Board.Owner!;
        same.Board.Fail = (_, format) => format == 0;
        await Reject<PasteRefusedException>(() => same.Host.CopyAsync(Payload(), false, null, default));
        Check(!previous.Gone && same.Board.Owner == previous, "a failed empty leaves the original placement alive");
        same.Board.Fail = null;
        await same.Host.CopyAsync(Payload(), true, null, default);
        var replacement = (ClipboardHost.Placed)same.Board.Owner!;
        Check(previous.Gone && !replacement.Gone, "same-window replacement retires just the original placement");

        using var partial = new Fixture();
        partial.Board.Fail = (attempt, format) => attempt is 2 or 3 && format == 13 || attempt == 4 && format == 0;
        Check((await partial.Run()).Status == "restore_failed", "the partial restoration is awaiting cleanup");
        partial.Board.Fail = null;
        Check((await partial.Snapshot()).Unrestorable == null && partial.Board.Text == 1,
            "retry recognizes the partial placement after a same-window replacement");
    }

    private static async Task Generations()
    {
        using var f = new Fixture();
        bool prepared = false;
        f.Target.Prepared = () => prepared = true;
        f.Target.Focus = () =>
        {
            Check(prepared, "the target layout key is known before waiting for key release");
            f.Board.Foreign(3);
        };
        await Reject<PasteRefusedException>(() => f.Run());
        Check(!f.Target.Sent && f.Board.Text == 3 && f.Board.Empties == 0, "a copy during focus survives");
        f.Target.Focus = null;
        f.Target.VerifyAction = () => CopyOnSameWindow(f, 5);
        await Reject<PasteRefusedException>(() => f.Run());
        Check(!f.Target.Sent && f.Board.Text == 5, "a second copy by this host blocks input and survives settlement");
        f.Target.VerifyAction = null;
        f.Target.AfterSend = () => f.Board.Foreign(7);
        Check((await f.Run()).Status == "superseded" && f.Board.Text == 7 && f.Target.Received == 2, "a copy after input wins");
        using var cancelled = new Fixture();
        using var source = new CancellationTokenSource();
        cancelled.Target.Prepared = source.Cancel;
        await Reject<OperationCanceledException>(() => cancelled.Run(token: source.Token));
        Check(cancelled.Board.Empties == 0, "cancel before publication makes zero writes");
        cancelled.Target.Prepared = () => cancelled.Clock.Now += TimeSpan.FromSeconds(2);
        await Reject<PasteRefusedException>(() => cancelled.Run(deadline: cancelled.Clock.Now.AddSeconds(1)));
        Check(cancelled.Board.Empties == 0, "expiry during key preparation makes zero writes");
    }

    private static async Task Faults()
    {
        foreach (uint point in new uint[] { 0, 0xC000, 0xC001, 0xC002, 0xC003, 13, 0xC123 })
        {
            using var f = new Fixture();
            f.Board.Fail = (attempt, format) => attempt == 1 && format == point;
            await Reject<PasteRefusedException>(() => f.Run());
            Check(!f.Target.Sent && f.Board.Text == 1 && f.Board.Writes.Select(w => w.Opening).Distinct().Count() <= 1,
                $"publication failure at {point} rolls back before close");
            Check(f.Failures > 0, "native write failure is reported");
            var rolledBack = await f.Snapshot();
            Check(rolledBack.Unrestorable == null && rolledBack.Sequence == f.Board.Sequence,
                "after a failed write only the rollback may claim the closed generation");
        }
        using var unexpected = new Fixture();
        unexpected.Target.VerifyAction = () => throw new InvalidOperationException("target failed");
        await Reject<InvalidOperationException>(() => unexpected.Run());
        Check(unexpected.Board.Text == 1, "an unexpected exception also restores");
        using var fallback = new Fixture();
        fallback.Board.Fail = (attempt, format) => attempt == 1 && format == 0xC123;
        await Reject<PasteRefusedException>(() => fallback.Host.CopyAsync(Payload(), true, fallback.Board.Sequence, default));
        Check(fallback.Board.Text == 1 && fallback.Board.Reads.Contains(13u) &&
            fallback.Board.Writes.Select(w => w.Opening).Distinct().Count() == 1,
            "a failed elevated fallback restores the previous clipboard under the same open");
        using var failed = new Fixture();
        failed.Board.Fail = (attempt, format) => attempt >= 2 && format == 13;
        Check((await failed.Run()).Status == "restore_failed" && failed.Board.Data.Count == 0 && failed.Failures == 2,
            "failure on both restoration attempts clears the partial write");
    }

    private static async Task ExplicitCopy()
    {
        foreach (bool concealed in new[] { false, true })
        {
            using var f = new Fixture();
            f.Board.Data[0xC456] = null;
            await f.Flow.CopyAsync(PrepareCopy, concealed, default);
            Check(f.Board.Reads.Count == 0 && f.Board.Text == 2, "explicit Copy never reads the previous owner's delayed formats");

            using var failed = new Fixture();
            failed.Board.Fail = (attempt, format) => attempt == 1 && format == 0xC123;
            await Reject<PasteRefusedException>(() => failed.Flow.CopyAsync(PrepareCopy, concealed, default));
            Check(failed.Board.Reads.Count == 0 && failed.Board.Data.Count == 0 && failed.Board.Empties == 2 &&
                failed.Problems.Current.Any(p => p.Key == ClipboardHost.RestoreProblem),
                "a failed explicit Copy clears partial data and reports the loss");
        }

        foreach (bool superseded in new[] { false, true })
        {
            using var busy = new Fixture();
            busy.Board.Fail = (attempt, format) => attempt == 1 ? format == 0xC123 : format == 0;
            try
            {
                await busy.Flow.CopyAsync(PrepareCopy, true, default);
                throw new Exception("expected a failed copy");
            }
            catch (PasteRefusedException ex) { Check(ex.CleanupFailed, "a blocked clear remains visible"); }
            busy.Board.Fail = null;
            if (superseded) busy.Board.Foreign(7);
            else busy.Board.Amend(0xC456, 3);
            await busy.Snapshot();
            Check(superseded ? busy.Board.Text == 7 : busy.Board.Data.Count == 0,
                "a deferred clear only removes the partial copy it owns");
        }
    }

    private static async Task HumanSessionAsync()
    {
        using var f = new Fixture();
        var sessions = new DesktopSessions();
        var human = sessions.Human;
        var agent = sessions.Agent;
        sessions.Change(leaving: true);
        Check(human.IsCancellationRequested && agent.IsCancellationRequested, "leaving interrupts both sessions");

        human = sessions.Human;
        agent = sessions.Agent;
        f.Target.Prepared = () => sessions.Change(leaving: false);
        Check((await f.Run(token: human).Bounded("human paste across unlock")).Delivered && agent.IsCancellationRequested,
            "a late unlock ends the old agent interval and preserves a human paste");
        await f.Flow.CopyAsync(ct =>
        {
            sessions.Change(leaving: false);
            return PrepareCopy(ct);
        }, true, human).Bounded("human copy across unlock");
        Check(sessions.Human == human && !human.IsCancellationRequested && f.Board.Text == 2,
            "a duplicate return leaves human copy and paste valid");
    }

    private static async Task CopyLifetime()
    {
        foreach (bool concealed in new[] { false, true })
        {
            using var f = new Fixture();
            using var cancellation = new CancellationTokenSource();
            f.Board.Fail = (attempt, format) =>
            {
                if (attempt == 1 && format == 0xC123) cancellation.Cancel();
                return false;
            };
            await Reject<OperationCanceledException>(() => f.Flow.CopyAsync(PrepareCopy, concealed, cancellation.Token));
            Check(f.Board.Data.Count == 0 && f.Board.Reads.Count == 0 &&
                f.Board.Writes.Select(w => w.Opening).Distinct().Count() == 1 &&
                f.Problems.Current.Any(p => p.Key == ClipboardHost.RestoreProblem),
                "cancellation during the final format clears the partial copy and reports the loss");
            int writes = f.Board.Empties;
            await Reject<OperationCanceledException>(() => f.Flow.CopyAsync(PrepareCopy, concealed, cancellation.Token));
            Check(f.Board.Empties == writes, "pre-cancelled copies never empty the clipboard");
        }
        using var prepared = new Fixture();
        using var source = new CancellationTokenSource();
        var converted = Payload();
        await Reject<OperationCanceledException>(() => prepared.Flow.CopyAsync(token =>
        {
            source.Cancel();
            Check(token.IsCancellationRequested, "preparation sees cancellation");
            return Task.FromResult(converted);
        }, false, source.Token));
        Check(prepared.Board.Empties == 0 && converted.Formats.Count == 0, "a late conversion is wiped without publishing");
        var now = prepared.Clock.Now;
        await Reject<PasteRefusedException>(() => prepared.Flow.CopyAsync(_ => throw new Exception("already expired"), true, default, now));
        await Reject<PasteRefusedException>(() => prepared.Flow.CopyAsync(token =>
        {
            prepared.Clock.Now = now.AddSeconds(1);
            return PrepareCopy(token);
        }, true, default, now.AddSeconds(1)));
        Check(prepared.Board.Empties == 0, "expiry at or before publication prevents even an empty");
        prepared.Board.Fail = (attempt, format) =>
        {
            if (attempt == 1 && format == 13) prepared.Clock.Now = now.AddSeconds(2);
            return false;
        };
        try
        {
            await prepared.Flow.CopyAsync(PrepareCopy, true, default, now.AddSeconds(2));
            throw new Exception("expected an expired copy");
        }
        catch (PasteRefusedException ex)
        {
            Check(ex is { Reason: PasteRefusal.Expired, Cleanup: SettleResult.Done } && prepared.Board.Data.Count == 0 &&
                prepared.Problems.Current.Any(p => p.Key == ClipboardHost.RestoreProblem),
                "expiry during Set clears the partial publication and reports the loss");
        }
        foreach (int seconds in new[] { 5, 120 })
        {
            using var timed = new Fixture();
            var until = timed.Clock.Now.AddSeconds(Math.Min(seconds, 60));
            await timed.Flow.CopyAsync(PrepareCopy, true, default, timed.Clock.Now.AddSeconds(seconds));
            Check((await timed.Snapshot()).ConcealedUntil == until, "the earlier of the pairing deadline and one minute wins");
            var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            timed.Board.Closed = () => { if (timed.Board.Data.Count == 0) cleared.TrySetResult(); };
            timed.Clock.AdvanceTo(until.AddTicks(-1));
            Check(timed.Board.Text == 2, "the copy remains available before expiry");
            timed.Clock.AdvanceTo(until);
            await cleared.Task.Bounded();
            Check(timed.Board.Data.Count == 0, "the expiry timer clears the copy itself");
        }
    }

    private static async Task Protection()
    {
        using var f = new Fixture();
        foreach (string marker in new[] { ClipboardFormats.ExcludeName, ClipboardFormats.ViewerIgnoreName,
            ClipboardFormats.InjectedName, ClipboardFormats.CloudName, ClipboardFormats.HistoryName })
        {
            f.Board.Foreign(1);
            f.Board.Data[f.Board.Register(marker)] = [0];
            Check((await f.Snapshot()).Unrestorable != null && !f.Board.Reads.Contains(13u), "protection precedes materialization");
        }
        foreach (string flag in new[] { ClipboardFormats.CloudName, ClipboardFormats.HistoryName })
        {
            foreach (var bytes in new byte[]?[] { null, [], [1], BitConverter.GetBytes(0), BitConverter.GetBytes(2), new byte[17] })
            {
                f.Board.Foreign(1);
                f.Board.Reads.Clear();
                uint id = f.Board.Register(flag);
                f.Board.Data[id] = bytes;
                Check((await f.Snapshot()).Unrestorable != null && f.Board.Reads.SequenceEqual([id]),
                    "an unreadable or non-opt-in flag blocks every content read");
                f.Board.Reads.Clear();
                f.Board.Data[f.Board.Register(ClipboardFormats.ViewerIgnoreName)] = null;
                Check((await f.Snapshot()).Unrestorable != null && f.Board.Reads.Count == 0,
                    "a presence marker takes precedence over delayed policy flags");
            }
        }
        f.Board.Foreign(1);
        f.Board.Data[f.Board.Register(ClipboardFormats.CloudName)] = BitConverter.GetBytes(1);
        Check((await f.Snapshot()).Unrestorable == null, "an explicit DWORD opt-in is accepted");
        f.Board.Reads.Clear();
        f.Board.Excluded = true;
        Check((await f.Snapshot()).Unrestorable != null && !f.Board.Reads.Contains(13u), "application exclusion precedes reads");
        f.Board.Excluded = false;
        f.Board.Data.Clear();
        f.Board.Data[0x80] = [1];
        Check((await f.Snapshot()).Unrestorable != null, "owner-only formats are not an empty clipboard");
        f.Board.Data[13] = [];
        Check((await f.Snapshot()).Unrestorable != null, "empty blocks alone cannot restore a nonempty clipboard");
        f.Board.Foreign(1);
        f.Board.Data[8] = [8];
        f.Board.Data[17] = [17];
        await f.Run();
        Check(f.Board.Data[8]![0] == 8 && f.Board.Data[17]![0] == 17, "both bitmap encodings survive");
        await f.Flow.CopyAsync(PrepareCopy, true, default);
        var expires = (await f.Snapshot()).ConcealedUntil;
        f.Clock.Now += TimeSpan.FromSeconds(5);
        await f.Run();
        var restored = await f.Snapshot();
        Check(expires != null && restored.ConcealedUntil == expires &&
            restored.Data.Formats.Select(x => x.Format).ToHashSet().SetEquals([13u, 0xC123u, 1u, 7u, 16u]),
            "restoring retains the original expiry and formats");
        Check(f.Board.Data.Keys.Take(3).SequenceEqual(new uint[] { 0xC000, 0xC001, 0xC002 }), "protection is installed before data");
        f.Target.AfterSend = () => f.Clock.Now += TimeSpan.FromMinutes(1);
        await f.Run();
        Check(f.Board.Data.Count == 0, "expired copies never come back");
    }

    private static async Task Rendering()
    {
        using var f = new Fixture();
        f.Board.AfterPublish = () => Check(f.Board.Request(88) == null, "pre-arm read gets no bytes");
        await Reject<PasteRefusedException>(() => f.Flow.AgentPasteAsync(f.Target, Payload(), f.Board.Sequence, f.Clock.Now.AddSeconds(10), default));
        Check(!f.Target.Sent && f.Board.Text == 1, "an early reader invalidates even ordinary agent text");
        f.Target.Reader = 88;
        Check((await f.Run()) is { Status: "restored", Delivery: "delivered" } &&
            f.Board.LastReader == 88 && f.Board.LastReader != Target.FrameProcess && f.Target.Received == 2 && f.Board.Text == 1,
            "a helper in a different process can read the sensitive offer after arming");
        f.Target.Reader = 0;
        f.Target.Released = false;
        Check((await f.Run()) is { Status: "restored", Delivery: "delivered" } && f.Stuck == 1 && f.Board.Text == 1,
            "an armed windowless reader is a hint and a stuck key is reported");
        f.Target.Reader = null;
        bool checkedLate = false;
        f.Board.CheckingOpen = () =>
        {
            checkedLate = true;
            Check(f.Board.Request(88) == null, "a reader during the close wait cannot obtain an expired offer");
        };
        Check((await f.Run()).Delivery == "not_requested" && checkedLate, "no request gives no timing signal");
        f.Board.CheckingOpen = null;
        using var closing = new Fixture();
        closing.Target.Reader = null;
        closing.Target.AfterSend = () =>
        {
            closing.Host.BeginShutdown();
            Check(closing.Board.Request(88) == null, "shutdown withdraws an armed offer before draining");
        };
        Check((await closing.Run()).Delivery == "not_requested" && closing.Board.Text == 1, "shutdown still settles");
        using var late = new Fixture();
        var offer = late.Host.Prepare(await late.Snapshot(), Payload(), true);
        try
        {
            await late.Host.PublishAsync(offer, DateTimeOffset.MaxValue, default);
            Check(await late.Host.ArmAsync(offer, default), "the late reader test armed");
            var waiting = offer.WaitForDeliveryAsync(TimeSpan.FromSeconds(1));
            late.Clock.Now += TimeSpan.FromSeconds(1);
            Check(late.Board.Request(88) == null, "the release deadline holds even before the timer callback runs");
            late.Clock.AdvanceTo(late.Clock.Now);
            Check(!await waiting.Bounded() && await late.Host.SettleAsync(offer, Settlement.Restore, TimeSpan.Zero) == SettleResult.Done,
                "a refused late reader does not count as delivery");
        }
        finally { offer.Release(); }
        f.Board.AfterPublish = () => f.Board.Owner!.RenderAll();
        await Reject<PasteRefusedException>(() => f.Run());
        Check(f.Board.Text == 1, "closing restores the snapshot without persisting sensitive bytes");
    }

    private static async Task RenderAll()
    {
        foreach (bool withdrawn in new[] { false, true })
        {
            using var f = new Fixture();
            var offer = f.Host.Prepare(await f.Snapshot(), Payload(), sensitive: false);
            try
            {
                await f.Host.PublishAsync(offer, DateTimeOffset.MaxValue, default);
                offer.Invalidated = withdrawn;
                offer.RenderAll();
                if (withdrawn)
                    Check(offer.Result == SettleResult.Done && f.Board.Text == 1 && !f.Board.Data.ContainsKey(0xC123),
                        "closing over a withdrawn ordinary offer restores the prior data");
                else
                    Check(f.Board.Text == 2 && f.Board.Data[0xC123] is [4] && f.Board.Empties == 1,
                        "closing renders every offered ordinary format without replacing the clipboard");
            }
            finally { offer.Release(); }
        }

        using var protectedCopy = new Fixture();
        protectedCopy.Board.Excluded = true;
        var sensitive = protectedCopy.Host.Prepare(await protectedCopy.Snapshot(), Payload(), true);
        try
        {
            await protectedCopy.Host.PublishAsync(sensitive, DateTimeOffset.MaxValue, default);
            sensitive.RenderAll();
            Check(sensitive.Result == SettleResult.Cleared && protectedCopy.Board.Owner == null && protectedCopy.Board.Data.Count == 0,
                "an unrestorable prior leaves no restored placement on the clipboard");
        }
        finally { sensitive.Release(); }

        using var displaced = new Fixture();
        var stale = displaced.Host.Prepare(await displaced.Snapshot(), Payload(), true);
        try
        {
            await displaced.Host.PublishAsync(stale, DateTimeOffset.MaxValue, default);
            displaced.Board.Foreign(7);
            displaced.Board.Busy = true;
            stale.RenderAll();
            Check(stale.Result == SettleResult.Superseded && displaced.Board.Text == 7 &&
                displaced.Failures == 0 && displaced.Problems.Current.Count == 0,
                "a busy foreign clipboard needs no cleanup or warning");
        }
        finally { stale.Release(); }
    }

    private static async Task FinalSettlement()
    {
        using var timed = new Fixture();
        await timed.Host.CopyAsync(Payload(), true, null, default);
        var overSecret = timed.Host.Prepare(await timed.Snapshot(), Payload(), true);
        try
        {
            await timed.Host.PublishAsync(overSecret, DateTimeOffset.MaxValue, default);
            Check(!overSecret.Revoked && overSecret.Prior.ConcealedUntil > timed.Clock.Now,
                "the window can close without prior revocation");
            overSecret.RenderAll();
            Check(overSecret.Result == SettleResult.Cleared && timed.Board.Data.Count == 0 && timed.Board.Owner == null,
                "a disappearing window cannot restore a timed copy that it can no longer clear");
        }
        finally { overSecret.Release(); }

        foreach (var closing in new[] { "render", "busy", "dispose" })
        {
            using var f = new Fixture();
            var offer = f.Host.Prepare(await f.Snapshot(), Payload(), true);
            byte[] secret = offer.Payload.Formats.First().Data, prior = offer.Prior.Data.Formats.First().Data;
            try
            {
                await f.Host.PublishAsync(offer, DateTimeOffset.MaxValue, default);
                f.Board.Fail = (_, format) => format == 0;
                f.Board.Busy = closing == "busy";
                if (closing == "dispose") f.Host.Dispose();
                else offer.RenderAll();
            }
            finally
            {
                f.Board.Busy = false;
                offer.Release();
            }
            Check(secret[0] == 0 && prior[0] == 0 && offer.Result == SettleResult.Failed,
                $"a failed final {closing} cannot retain either buffer");
            Check(f.Problems.Current is [{ Key: ClipboardHost.RestoreProblem }],
                $"a failed final {closing} reports a permanent problem without scheduling retries");
        }
    }

    private static async Task PendingAtClose()
    {
        foreach (var scenario in new[] { "partial", "keep", "offer", "busy", "displaced", "busy displaced", "render", "restored" })
        {
            using var f = new Fixture();
            var offer = f.Host.Prepare(await f.Snapshot(), Payload(), sensitive: scenario != "keep");
            byte[] secret = offer.Payload.Formats.First().Data, prior = offer.Prior.Data.Formats.First().Data;
            try
            {
                await f.Host.PublishAsync(offer, DateTimeOffset.MaxValue, default);
                bool partial = scenario is "partial" or "keep";
                if (partial)
                    f.Board.Fail = (attempt, format) => attempt is 2 or 3 && format == 13 || attempt == 4 && format == 0;
                else f.Board.Busy = true;
                var settlement = scenario == "keep" ? Settlement.Keep : Settlement.Restore;
                Check(await f.Host.SettleAsync(offer, settlement, TimeSpan.Zero) == SettleResult.Pending &&
                    (offer.Partial != null) == partial, "defer the expected placement before closing");
            }
            finally { offer.Release(); }
            Check(secret[0] == 2 && prior[0] == 1 && f.Problems.Current is [{ Key: ClipboardHost.CleanupProblem }],
                "the retry holds the offer and the snapshot until settlement");

            int failures = f.Failures, attempts = f.Board.Empties;
            f.Board.Busy = scenario is "busy" or "busy displaced";
            f.Board.Opening = () => { if (f.Board.Busy) f.Clock.Now += TimeSpan.FromSeconds(3); };
            f.Board.Fail = (_, format) => scenario != "restored" && format == 0;
            if (scenario is "displaced" or "busy displaced" or "render") f.Board.Foreign(7);
            if (scenario == "render") offer.RenderAll();
            else f.Host.Dispose();

            Check(secret[0] == 0 && prior[0] == 0, $"final {scenario} cleanup releases both buffers");
            if (scenario is "displaced" or "busy displaced" or "render" or "restored")
            {
                bool restored = scenario == "restored";
                Check(offer.Result == (restored ? SettleResult.Done : SettleResult.Superseded) &&
                    f.Board.Text == (restored ? 1 : 7) && f.Failures == failures && f.Problems.Current.Count == 0,
                    $"final {scenario} leaves the correct clipboard without a stale warning");
            }
            else
            {
                Check(offer.Result == SettleResult.Failed && f.Failures == failures + 1 &&
                    f.Problems.Current is [{ Key: ClipboardHost.RestoreProblem }],
                    $"final {scenario} reports one permanent failure and no retry");
                Check(f.Board.Empties - attempts == (scenario == "busy" ? 0 : 3),
                    $"final {scenario} attempts one settlement including its fallback clear");
            }
        }

        using var copy = new Fixture();
        await copy.Host.CopyAsync(Payload(), true, null, default);
        copy.Board.Busy = true;
        await copy.Host.RevokeAsync();
        copy.Board.Busy = false;
        copy.Board.Fail = (_, format) => format == 0;
        copy.Host.Dispose();
        Check(copy.Board.Empties == 2 && copy.Failures == 1 && copy.Problems.Current is [{ Key: ClipboardHost.RestoreProblem }],
            "a deferred copy gets one last clear and one final failure");
    }

    private static async Task Cleanup()
    {
        foreach (bool replaced in new[] { false, true })
        {
            using var f = new Fixture();
            f.Target.AfterSend = () => f.Board.Busy = true;
            var result = await f.Run();
            Check(result.Status == "restore_failed" && f.Problems.Current.Any(p => p.Key == ClipboardHost.CleanupProblem), "contention stays visible");
            f.Board.Busy = false;
            if (replaced) f.Board.Foreign(3);
            var prior = await f.Snapshot();
            Check(f.Board.Text == (replaced ? 3 : 1) && prior.Unrestorable == null && prior.Sequence == f.Board.Sequence &&
                !f.Problems.Current.Any(p => p.Key == ClipboardHost.CleanupProblem), "deferred cleanup holds the snapshot and honors supersession");
        }
        using var unavailable = new Fixture();
        unavailable.Target.AfterSend = () => unavailable.Board.FailedPosts = 2;
        Check((await unavailable.Run()).Status == "restore_failed" && unavailable.Board.Text == 2,
            "a rejected post after input defers settlement without changing delivery");
        var rescheduled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        unavailable.Clock.Scheduled = delay =>
        {
            if (delay == TimeSpan.FromMilliseconds(500)) rescheduled.TrySetResult();
        };
        unavailable.Problems.Changed += () =>
        {
            if (!unavailable.Problems.Current.Any(p => p.Key == ClipboardHost.CleanupProblem)) recovered.TrySetResult();
        };
        unavailable.Clock.AdvanceTo(unavailable.Clock.Now.AddMilliseconds(250));
        await rescheduled.Task.Bounded();
        Check(unavailable.Failures == 2 && unavailable.Board.Text == 2, "retry survives a second rejected post");
        unavailable.Clock.AdvanceTo(unavailable.Clock.Now.AddMilliseconds(500));
        await recovered.Task.Bounded();
        Check(unavailable.Board.Text == 1 && unavailable.Problems.Current.All(p => p.Key != ClipboardHost.CleanupProblem),
            "recovered pump restores retained buffers without another paste");
        using var repeated = new Fixture();
        repeated.Board.Fail = (attempt, format) => attempt is 2 or 3 && format == 13 || attempt == 4 && format == 0;
        Check((await repeated.Run()).Status == "restore_failed", "a failed final clear is deferred");
        repeated.Board.Fail = null;
        Check((await repeated.Snapshot()).Unrestorable == null && repeated.Board.Text == 1, "retry owns the partial placement");
        using var expiration = new Fixture();
        await expiration.Flow.CopyAsync(PrepareCopy, true, default, expiration.Clock.Now.AddSeconds(5));
        expiration.Board.FailedPosts = 1;
        var pendingExpiry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        expiration.Problems.Changed += () =>
        {
            if (expiration.Problems.Current.Any(p => p.Key == ClipboardHost.CleanupProblem)) pendingExpiry.TrySetResult();
        };
        expiration.Clock.AdvanceTo(expiration.Clock.Now.AddSeconds(5));
        await pendingExpiry.Task.Bounded();
        Check((await expiration.Snapshot()).Data.Formats.Count == 0, "a rejected expiry post is retried at the next open");
        foreach (bool newer in new[] { false, true })
        {
            using var interrupted = new Fixture();
            await interrupted.Flow.CopyAsync(PrepareCopy, true, default);
            interrupted.Board.FailedPosts = 1;
            await interrupted.Host.RevokeAsync();
            if (newer) await interrupted.Flow.CopyAsync(PrepareCopy, true, default);
            var contents = await interrupted.Snapshot();
            Check((contents.Data.Formats.Count != 0) == newer, "late lock cleanup cannot erase a later session's copy");
        }
        using (var closing = new Fixture())
        {
            closing.Board.Stopped = true;
            await Reject<ClipboardStoppedException>(() => closing.Host.RevokeAsync());
            closing.Board.Stopped = false;
            closing.Host.Dispose();
            closing.Board.Stopped = true;
            await closing.Host.RevokeAsync();
            Check(closing.Failures == 0, "a late lock callback after shutdown does not report a stopped pump");
        }
        using var revoked = new Fixture();
        var offer = revoked.Host.Prepare(await revoked.Snapshot(), Payload(), true);
        try
        {
            await revoked.Host.PublishAsync(offer, DateTimeOffset.MaxValue, default);
            Check(await revoked.Host.ArmAsync(offer, default), "the offer is armed before the lock");
            revoked.Board.FailedPosts = 1;
            await revoked.Host.RevokeAsync();
            Check(revoked.Board.Request(42) == null && !revoked.Host.Current(offer),
                "revocation blocks even an armed reader without waiting for a window message");
            Check(await revoked.Host.SettleAsync(offer, Settlement.Restore, TimeSpan.Zero) == SettleResult.Done,
                "revoked input does not prevent restoration of ordinary prior content");
        }
        finally { offer.Release(); }
        using var delayedLock = new Fixture();
        await delayedLock.Flow.CopyAsync(PrepareCopy, true, default);
        delayedLock.Target.AfterSend = () => delayedLock.Board.Busy = true;
        Check((await delayedLock.Run()).Status == "restore_failed", "the old concealed copy is waiting to be restored");
        delayedLock.Board.FailedPosts = 1;
        await delayedLock.Host.RevokeAsync();
        delayedLock.Board.Busy = false;
        Check((await delayedLock.Snapshot()).Data.Formats.Count == 0,
            "a rejected lock message cannot let an older retry resurrect a pre-lock timed copy");
        using var locked = new Fixture();
        await locked.Flow.CopyAsync(PrepareCopy, true, default);
        locked.Board.Busy = true;
        await locked.Host.RevokeAsync();
        locked.Board.Busy = false;
        Check((await locked.Snapshot()).Data.Formats.Count == 0, "a lock retries clearing a timed copy");
        await locked.Flow.CopyAsync(PrepareCopy, true, default);
        locked.Board.Fail = (_, format) => format == 0;
        await Reject<PasteRefusedException>(() => locked.Flow.CopyAsync(PrepareCopy, false, default));
        locked.Board.Fail = null;
        await locked.Host.RevokeAsync();
        Check(locked.Board.Data.Count == 0, "a failed empty cannot detach the previous timed owner");
        using var denied = new Fixture();
        denied.Target.VerifyAction = () =>
        {
            denied.Board.Busy = true;
            throw new PasteRefusedException(PasteRefusal.TargetChanged, "moved");
        };
        try { await denied.Run(); throw new Exception("expected a refusal"); }
        catch (PasteRefusedException ex) { Check(ex.CleanupFailed, "refusal and failed cleanup are both reported"); }
        Check(denied.Board.Request(42) == null, "deferred cleanup stops serving requests immediately");
    }

    private static async Task DestructivePaste()
    {
        foreach (bool sensitive in new[] { false, true })
        {
            using var f = new Fixture();
            f.Board.Excluded = true;
            var protectedSnapshot = await f.Snapshot();
            Task<PasteOutcome?> Confirmed(CancellationToken token = default) =>
                f.Flow.PasteAsync(f.Target, Payload(), sensitive, (f.Board.Sequence, protectedSnapshot.Unrestorable!), f.Board.Sequence, () => Task.CompletedTask, token);

            f.Board.Excluded = false;
            f.Board.Data.Clear();
            f.Board.Data[13u] = [];
            Check((await f.Snapshot()).Unrestorable != protectedSnapshot.Unrestorable, "reason changed without a new clipboard sequence");
            bool dismissed = false;
            await Reject<PasteRefusedException>(() => f.Flow.PasteAsync(f.Target, Payload(), sensitive,
                (protectedSnapshot.Sequence, protectedSnapshot.Unrestorable!), f.Board.Sequence, () => { dismissed = true; return Task.CompletedTask; }, default));
            Check(!dismissed && !f.Target.Sent, "a different reason requires fresh consent before dismissal");
            f.Board.Foreign(1);
            f.Board.Excluded = true;

            var blocked = new PasteRefusedException(PasteRefusal.InputBlocked, "Blocked input.");
            f.Target.BeforeSend = () => throw blocked;
            try { await Confirmed(); throw new Exception("expected input refusal"); }
            catch (PasteRefusedException ex)
            {
                Check(!f.Target.Sent && f.Board.Data.Count == 0 && ex.Reason == PasteRefusal.InputBlocked &&
                    !ex.CleanupFailed && ex.Cleanup == SettleResult.Cleared && ex.Message != blocked.Message,
                    "an aborted destructive paste clears its offer and tells the user the clipboard was emptied");
            }

            f.Board.Foreign(3);
            f.Target.BeforeSend = () => { f.Board.Foreign(7); throw blocked; };
            try { await Confirmed(); throw new Exception("expected input refusal after replacement"); }
            catch (PasteRefusedException ex)
            {
                Check(f.Board.Text == 7 && ex.Cleanup == SettleResult.Superseded && ex.Message == blocked.Message,
                    "a newer copy survives and the refusal does not claim the clipboard was emptied");
            }

            f.Target.BeforeSend = () =>
            {
                int failures = 2;
                f.Board.Fail = (_, format) => format == 0 && failures-- > 0;
                throw blocked;
            };
            try { await Confirmed(); throw new Exception("expected input refusal with a retried clear"); }
            catch (PasteRefusedException ex)
            {
                Check(ex.Cleanup == SettleResult.Cleared && f.Board.Data.Count == 0,
                    "the last successful clear is reported even after two failures");
            }

            f.Board.Foreign(6);
            f.Target.BeforeSend = () =>
            {
                f.Board.Fail = (_, format) => format == 0;
                throw blocked;
            };
            try { await Confirmed(); throw new Exception("expected input refusal with a blocked clear"); }
            catch (PasteRefusedException ex)
            {
                Check(ex.CleanupFailed && ex.Cleanup == SettleResult.Pending && ex.Message == blocked.Message,
                    "a pending cleanup never claims the clipboard is empty");
            }
            f.Board.Fail = null;
            await f.Snapshot();
            Check(f.Board.Data.Count == 0, "delayed cleanup removes the aborted offer");

            f.Board.Foreign(5);
            f.Target.BeforeSend = null;
            using var cancel = new CancellationTokenSource();
            f.Target.VerifyAction = cancel.Cancel;
            try { await Confirmed(cancel.Token); throw new Exception("expected cancelled paste"); }
            catch (PasteRefusedException ex)
            {
                Check(!f.Target.Sent && f.Board.Data.Count == 0 &&
                    ex is { Reason: PasteRefusal.Cancelled, Cleanup: SettleResult.Cleared },
                    "cancellation after replacing unrestorable data also surfaces the empty clipboard");
            }

            f.Target.VerifyAction = null;
            f.Board.Foreign(4);
            var outcome = await f.Run(sensitive);
            Check(f.Target.Sent && f.Target.Received == 2 &&
                (sensitive ? outcome.Status == "cleared" && f.Board.Data.Count == 0 : outcome.Status == "kept" && f.Board.Text == 2),
                "after input, only the ordinary confirmed clip remains as a copy");
        }
    }

    private static async Task Fallback()
    {
        using var f = new Fixture();
        Task<PasteOutcome?> Paste(IPasteTarget? target, (uint, string)? consent = null, Action? dismiss = null) =>
            f.Flow.PasteAsync(target, Payload(), true, consent, f.Board.Sequence, () => { dismiss?.Invoke(); return Task.CompletedTask; }, default);
        await Reject<PasteRefusedException>(() => Paste(null));
        Check(f.Board.Text == 1, "no target never copies");
        uint start = f.Board.Sequence;
        f.Board.Foreign(4);
        await Reject<PasteRefusedException>(() => f.Flow.PasteAsync(f.Target, Payload(), true, null, start, () => Task.CompletedTask, default));
        Check(f.Board.Text == 4 && !f.Target.Sent, "a copy during image conversion invalidates intent");
        f.Target.Higher = true;
        await Reject<PasteRefusedException>(() => Paste(f.Target, dismiss: () => f.Board.Foreign(3)));
        Check(f.Board.Text == 3, "the elevated fallback cannot overwrite a newer copy");
        f.Board.Data[f.Board.Register(ClipboardFormats.ExcludeName)] = [];
        uint old = f.Board.Sequence;
        string reason = (await f.Snapshot()).Unrestorable!;
        f.Board.Foreign(5);
        f.Board.Data[f.Board.Register(ClipboardFormats.ExcludeName)] = [];
        await Reject<PasteRefusedException>(() => Paste(f.Target, (old, reason)));
        Check(f.Board.Text == 5, "destructive consent cannot travel to a newer clipboard");
        await Reject<PasteRefusedException>(() => Paste(f.Target, (f.Board.Sequence, reason)));
        Check(f.Board.Text == 5 && !f.Target.Sent, "consent to a single paste cannot authorize a timed copy over protected content");
        f.Board.Foreign(6);
        await Reject<PasteRefusedException>(() => Paste(f.Target, dismiss: () => f.Board.Excluded = true));
        Check(f.Board.Text == 6, "a newly excluded clipboard cannot be overwritten by fallback");
        f.Board.Excluded = false;
        Check(await Paste(f.Target) == null && f.Board.Text == 2 && (await f.Snapshot()).ConcealedUntil != null,
            "only a verified elevated target can receive a timed fallback copy");
    }
}

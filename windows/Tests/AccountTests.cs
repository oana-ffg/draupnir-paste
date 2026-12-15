using System;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using static Draupnir.Bridge.Checks;

namespace Draupnir.Bridge;

internal static class AccountTests
{
    internal sealed class Protector : IDataProtector
    {
        public byte[] Protect(byte[] data) => [.. data];
        public byte[] Unprotect(byte[] data) => [.. data];
    }

    private sealed class WriteFault : IDataProtector
    {
        internal string? Refuse;
        public byte[] Protect(byte[] data)
        {
            using var json = JsonDocument.Parse(data);
            if (Refuse != null && json.RootElement.TryGetProperty(Refuse, out _)) throw new IOException("Synthetic write fault");
            return [.. data];
        }
        public byte[] Unprotect(byte[] data) => [.. data];
    }

    private static async Task FailedWritesAsync(string root)
    {
        var fault = new WriteFault();
        var profile = new ProfileStore(root, fault);
        var paired = profile.SaveSettings(Paired() with { SyncEnabled = false });
        AccountCoordinator Open() => new(profile, request =>
            JsonSerializer.SerializeToElement(request).Text("op") == "forgetAccount"
                ? Task.FromResult(JsonSerializer.SerializeToElement(new { }))
                : throw new CoreException(CoreCode.Unauthorized, "Revoked."), TimeProvider.System);
        var live = Open();
        await live.SetEnabledAsync(true, live.Generation);
        live = Open();
        Require(live.Active, "Enabling a legacy pairing must establish the account journal");
        fault.Refuse = nameof(Preferences.SyncEnabled);
        try { await live.SetEnabledAsync(false, live.Generation); throw new Exception("Opt-out write did not fail"); }
        catch (IOException) { Require(!live.Active, "Write error does not reopen admission"); }
        fault.Refuse = null;
        live = Open();
        Require(!live.Active && !live.Value.SyncEnabled, "An old enabled preference cannot undo opt-out after a write error");
        await live.SetEnabledAsync(true, live.Generation);
        live = Open();
        Require(live.Active, "Explicit re-enable supersedes a durable opt-out");
        fault.Refuse = nameof(AccountLedger.Revoked);
        try { await live.RequestAsync("pair", live.Generation); throw new Exception("Revocation write did not fail"); }
        catch (IOException) { Require(live.Interrupted && !live.Active, "Revocation failure remains visible"); }
        fault.Refuse = null;
        live = Open();
        Require(live.Interrupted && !live.Active && !live.MaintenanceAllowed, "Fall back to settings if account records cannot be written");
        await live.ForgetAsync(live.Generation);
        live = Open();
        Require(!live.Interrupted && live.Value.SyncConfig == null, "Local Forget clears the interrupted state");
        var extra = paired with { SyncConfig = paired.SyncConfig!.Replace("{", "{\"ticket\":\"invalid\",") };
        Require(!SyncAccount.Valid(extra), "A pairing ticket mixed into stored config cannot enable the relay");
    }

    private static Preferences Paired()
    {
        string deviceId = Guid.NewGuid().ToString();
        return new()
        {
            DeviceId = deviceId, SyncEnabled = true, SyncConfig = JsonSerializer.Serialize(new
            {
                url = "https://relay.example", root = RandomNumberGenerator.GetBytes(32),
                token = RandomNumberGenerator.GetBytes(32), deviceId
            })
        };
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task TransitionsAsync(ProfileStore profile, Preferences paired)
    {
        var clock = new Clock();
        var schedule = new SyncSchedule(clock);
        Require(schedule.Start() && schedule.Failed("rate_limited") == TimeSpan.Zero && schedule.Failures == 0,
            "Queued throttle uses the account floor alone, without failure backoff");
        var wake = new SyncWake(clock);
        Require(wake.Request(TimeSpan.FromSeconds(2), default) == TimeSpan.FromSeconds(2), "Schedule a local change");
        clock.Now += TimeSpan.FromMilliseconds(1500);
        Require(wake.Request(TimeSpan.FromSeconds(2), default) == TimeSpan.FromMilliseconds(500), "Continuous changes cannot postpone sync");
        var floor = clock.Now.AddMinutes(4);
        Require(wake.Remaining(floor) == TimeSpan.FromMinutes(4), "Stale timer checks the floor before starting");
        Require(!Retention.Shorter(30, 60) && Retention.Shorter(0, 60) && !Retention.Shorter(60, 0), "Retention uses the current committed value");
        var active = Paired();
        profile.SaveSettings(active);
        var hold = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        int dispatched = 0;
        Task<JsonElement> Send(object request) { dispatched++; return hold.Task; }
        var state = new AccountCoordinator(profile, Send, clock);
        var beforeUpdate = state.Generation;
        state.SetDesktopStopped(true);
        Require(!state.MaintenanceAllowed && !state.Active &&
            await FailureCode(() => state.RequestAsync("sync", state.Generation)) == CoreCode.Refused && dispatched == 0,
            "No new work while verifying a staged update");
        state.SetDesktopStopped(false);
        Require(state.MaintenanceAllowed && state.Active && state.Generation != beforeUpdate, "Failed update resumes with fresh admission");
        var stale = state.Generation;
        var started = state.RequestAsync("sync", stale);
        var devices = state.RequestAsync("devices", stale);
        var off = state.SetEnabledAsync(false, stale);
        Require(!state.Active && !off.IsCompleted && dispatched == 1, "Disable fences and drains");
        hold.SetResult(JsonSerializer.SerializeToElement(new { retryAfter = 300 }));
        await off;
        Require(await FailureCode(() => started) == CoreCode.Refused && await FailureCode(() => devices) == CoreCode.Refused &&
            dispatched == 1, "Queued traffic cancelled and obsolete reply discarded");
        var restarted = new AccountCoordinator(profile, Send, clock);
        Require(await FailureCode(() => restarted.RequestAsync("devices", restarted.Generation)) == CoreCode.Refused, "Off survives restart");
        await restarted.SetEnabledAsync(true, restarted.Generation);
        Require(await FailureCode(() => restarted.RequestAsync("sync", restarted.Generation)) == "rate_limited" && dispatched == 1,
            "Retry-After survives stale completion, off and restart");
        clock.Now += TimeSpan.FromMinutes(5);
        var rollback = new AccountCoordinator(profile, _ =>
        {
            clock.Now -= TimeSpan.FromMinutes(3);
            return Task.FromResult(JsonSerializer.SerializeToElement(new { retryAfter = 10 }));
        }, clock);
        var previous = rollback.NotBefore;
        await rollback.RequestAsync("sync", rollback.Generation);
        Require(new AccountCoordinator(profile, Send, clock).NotBefore == previous,
            "Clock rollback during a request cannot shorten a recorded floor");
        clock.Now += TimeSpan.FromMinutes(3);
        await restarted.RequestAsync("sync", restarted.Generation);
        Require(dispatched == 2, "Floor released");
        var failing = new AccountCoordinator(profile, _ => throw new IOException("Synthetic interruption"), clock);
        try { await failing.ForgetAsync(failing.Generation); throw new Exception("Forget unexpectedly succeeded"); }
        catch (IOException ex) when (ex.Message == "Synthetic interruption") { Require(failing.Interrupted, "Failure was fenced"); }
        var recovered = new AccountCoordinator(profile, Send, clock);
        Require(!recovered.Active && recovered.Interrupted && !recovered.MaintenanceAllowed, "Interrupted forget remains fenced");
        await recovered.ForgetAsync(recovered.Generation);
        recovered.ConfirmReview();
        Require(!recovered.Active && recovered.Value.SyncConfig == null, "Explicit local recovery");
        var enrollment = new AccountCoordinator(profile, _ => Task.FromResult(JsonSerializer.SerializeToElement(new
        {
            config = paired.SyncConfig, deviceId = paired.DeviceId
        })), clock);
        await enrollment.EnrollAsync("synthetic", true, enrollment.Generation);
        Require(enrollment.Value.SyncConfig == paired.SyncConfig && !enrollment.Active, "Join saves returned credential only, disabled");
        await enrollment.SetEnabledAsync(true, enrollment.Generation);
        var broken = new AccountCoordinator(profile, _ =>
        {
            // Reserve the settings destination after the remote operation succeeds.
            File.Move(Path.Combine(profile.Root, "settings.dat"), Path.Combine(profile.Root, "old"));
            Directory.CreateDirectory(Path.Combine(profile.Root, "settings.dat"));
            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        }, clock);
        try { await broken.ForgetAsync(broken.Generation, paired.DeviceId); throw new Exception("Save unexpectedly succeeded"); }
        catch (IOException) { Require(!broken.Active && broken.Interrupted, "Remote success and failed settings commit stays fenced"); }
        var blocked = new AccountCoordinator(profile, Send, clock);
        Require(blocked.Interrupted && !blocked.Active, "Failed self-revoke save cannot re-enable traffic after restart");
    }

    private static async Task EnrollmentAsync(string folder)
    {
        var profile = new ProfileStore(folder, new Protector());
        var first = Paired();
        string digest = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        bool accepted = false;
        AccountCoordinator Open() => new(profile, request =>
        {
            if (JsonSerializer.SerializeToElement(request).Text("op") == "bootstrap")
                return Task.FromResult(JsonSerializer.SerializeToElement(new { config = first.SyncConfig, deviceId = first.DeviceId, digest }));
            if (!accepted) throw new CoreException(CoreCode.Unauthorized, "Rejected.");
            return Task.FromResult(JsonSerializer.SerializeToElement(new { items = Array.Empty<string>() }));
        }, TimeProvider.System);
        var account = Open();
        await account.EnrollAsync("https://example.test", false, account.Generation);
        await account.SetEnabledAsync(true, account.Generation);
        string code = await FailureCode(() => account.RequestAsync("sync", account.Generation));
        account = Open();
        Require(!account.Revoked && !account.Active && !account.Value.SyncEnabled && account.Value.EnrollmentDigest == digest &&
            code == "not_enrolled", "A premature enable must leave the fingerprint and re-enable action available");
        await account.SetEnabledAsync(true, account.Generation);
        accepted = true;
        await account.RequestAsync("devices", account.Generation);
        accepted = false;
        account = Open();
        Require(await FailureCode(() => account.RequestAsync("sync", account.Generation)) == CoreCode.Unauthorized &&
            Open().Revoked, "Only a previously accepted first-device credential is revoked");
    }

    private static async Task StopsAsync(DirectoryInfo root)
    {
        foreach (var code in new[] { "account_key_mismatch", "account_mismatch", "update_required", CoreCode.Invalid, "worker_outdated" })
        {
            var profile = new ProfileStore(root.CreateSubdirectory(code).FullName, new Protector());
            profile.SaveSettings(Paired());
            int calls = 0;
            AccountCoordinator Open() => new(profile, _ => { calls++; throw new CoreException(code, "Synthetic rejection"); }, TimeProvider.System);
            var active = Open();
            Require(await FailureCode(() => active.RequestAsync("sync", active.Generation)) == code, "Sync failure stays specific");
            var restart = Open();
            if (code == "worker_outdated")
            {
                Require(active.Active && restart.Active, "An older Worker is transient during cutover");
                continue;
            }
            Require(!active.Active && !restart.Active && restart.PreservePending && restart.StopCode == code &&
                await FailureCode(() => restart.RequestAsync("devices", restart.Generation)) == CoreCode.Refused && calls == 1,
                "Terminal sync failure must stop subsequent traffic across restart and preserve pending history");
            await restart.SetEnabledAsync(true, restart.Generation);
            Require(Open().Active, "An explicit enable lifts the stop");
        }
    }

    private static void HelloRecovery(string root)
    {
        var profile = new ProfileStore(root, new Protector());
        AccountCoordinator Open() => new(profile, _ => throw new Exception("Unexpected relay contact"), TimeProvider.System);
        var account = Open();
        var id = Guid.NewGuid();
        account.Save(account.Value with { RetryHello = id });
        account = Open();
        Require(account.TakeHelloRetry(id) && !Open().TakeHelloRetry(id), "A normal Hello retry is consumed once");

        string primary = Path.Combine(root, "settings.dat");
        string backup = primary + ".bak";
        File.WriteAllText(primary, "[");
        byte[] intact = File.ReadAllBytes(backup);
        Require(profile.LoadSettings().Value.RetryHello == id, "The backup contains the consumed permission");
        account = Open();
        Require(account.Review && !account.TakeHelloRetry(id), "Recovery cannot replay a Hello prompt");
        void Unchanged() => Require(File.ReadAllText(primary) == "[" && File.ReadAllBytes(backup).AsSpan().SequenceEqual(intact)
            && Open().RecoveryNote == account.RecoveryNote, "Startup must preserve the damaged settings, intact backup and recovery diagnostic");
        Unchanged();
        var committed = new StoragePaths(Path.Combine(root, "committed"), null);
        account.SetStorage(committed);
        Require(account.Value.Blobs == committed.Blobs, "Review shows the authoritative folders immediately");
        Unchanged();
        try { account.Save(account.Value with { RetryHello = id }); throw new Exception("Scheduled a Hello retry during review"); }
        catch (InvalidOperationException) { Require(account.Value.RetryHello == null, "Rejected retry never enters the live settings"); }
        Unchanged();
        account.ConfirmReview();
        account = Open();
        Require(!account.Review && account.Value.RetryHello == null && account.Value.Blobs == committed.Blobs,
            "Review commits the active paths without restoring the previous Hello permission");
        account.Save(account.Value with { RetryHello = id });
        Require(Open().TakeHelloRetry(id), "A new retry is available after review");
        account = Open();
        account.Save(account.Value with { RetryHello = id });
        Require(!Open().TakeHelloRetry(Guid.NewGuid()) && Open().Value.RetryHello == null,
            "A different key cannot inherit or defer the retry");
    }

    internal static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("Account-");
        try
        {
            HelloRecovery(root.CreateSubdirectory("hello").FullName);
            var damaged = new ProfileStore(root.CreateSubdirectory("ledger").FullName, new Protector());
            damaged.SaveSettings(Paired() with { HasAccountLedger = true });
            File.WriteAllText(damaged.Accounts.Current, "[");
            AccountCoordinator ReadDamaged() => new(damaged, request =>
            {
                Require(JsonSerializer.SerializeToElement(request).Text("op") == "forgetAccount", "No relay during repair");
                return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
            }, TimeProvider.System);
            var repair = ReadDamaged();
            Require(repair.Interrupted && repair.Value.SyncConfig == null, "Damaged ledger fences the credential");
            await repair.ForgetAsync(repair.Generation);
            File.WriteAllText(Path.Combine(damaged.Root, "settings.dat"), "[");
            Require(ReadDamaged().Value.SyncConfig == null, "A backup cannot restore a pairing forgotten after ledger damage");
            await StopsAsync(root);
            await EnrollmentAsync(root.CreateSubdirectory("enrollment").FullName);
            await FailedWritesAsync(root.CreateSubdirectory("write-faults").FullName);
            var profile = new ProfileStore(root.FullName, new Protector());
            var paired = profile.SaveSettings(Paired());
            var saved = profile.SaveSettings(paired with { Paused = true, SyncEnabled = false });
            string primary = Path.Combine(root.FullName, "settings.dat");
            File.WriteAllText(primary, "damaged");
            int calls = 0;
            Task<JsonElement> Fake(object request)
            {
                calls++;
                return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
            }
            AccountCoordinator Open() => new(profile, Fake, TimeProvider.System);
            var account = Open();
            Require(account.Review && account.Value.Paused && !account.Active && !account.MaintenanceAllowed,
                "Backup cannot restore capture, sync or maintenance");
            bool refused = false;
            try { account.Save(account.Value with { Updates = true }); }
            catch (InvalidOperationException) { refused = true; }
            Require(refused && !account.Value.Updates && !Open().Value.Updates, "Automatic updates require review");
            account.Save(account.Value with { Device = "Changed" });
            account = Open();
            Require(account.Review && !account.Active, "Saving an unrelated preference cannot bypass review");
            Require(await FailureCode(() => account.RequestAsync("devices", account.Generation)) == CoreCode.Refused && calls == 0,
                "No account request during recovery");
            account.ConfirmReview();
            Require(!account.Review && account.MaintenanceAllowed && account.Value.Paused && !account.Active,
                "Confirmation keeps capture and relay off until explicitly resumed");
            await account.ForgetAsync(account.Generation);
            profile.SaveSettings(paired);
            account = Open();
            Require(!account.Active && account.Value.SyncConfig == null, "Old settings cannot resurrect a forgotten credential");
            profile.SaveSettings(Paired());
            var revoked = new AccountCoordinator(profile, _ => throw new CoreException(CoreCode.Unauthorized, "Revoked."), TimeProvider.System);
            Require(await FailureCode(() => revoked.RequestAsync("devices", revoked.Generation)) == CoreCode.Unauthorized, "401 propagated");
            account = Open();
            Require(account.Revoked && !account.Active && account.PreservePending, "Revocation survives restart without sacrificing pending history");
            await TransitionsAsync(profile, paired);
            Require((saved with { Device = null!, Denylist = null!, Shortcut = null!, SyncConfig = "[]" })
                .Validated(profile.Images).Problems.Count == 4, "Malformed fields isolated");
        }
        finally { root.Delete(true); }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Draupnir;

// Stored separately from settings backups. Each irreversible transition leaves a durable
// fence before dispatch. Recovery is local and explicit, never a replay of a network request.
internal sealed record AccountLedger
{
    public HashSet<string> Forgotten { get; init; } = [];
    public HashSet<string> Revoked { get; init; } = [];
    public Dictionary<string, DateTimeOffset> Retry { get; init; } = [];
    public string? Accepted { get; init; }
    public string? StopCode { get; init; }
    public string? Disabled { get; init; }
    public string? Pending { get; init; }
}

// The dispatcher owns state. Every operation checks its captured generation again after
// acquiring the queue. Closing admission is synchronous, then the active core call drains.
internal sealed class AccountCoordinator
{
    private readonly ProfileStore store;
    private readonly DurableFile journal;
    private readonly Func<object, Task<JsonElement>> call;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim queue = new(1, 1);
    private AccountLedger ledger;
    private bool closing;
    private string? credential;
    private string? account;
    internal Preferences Value { get; private set; }
    internal long Generation { get; private set; }
    internal bool Review => Value.ReviewRequired;
    internal bool Revoked => credential != null && ledger.Revoked.Contains(credential);
    internal string? StopCode => credential != null && ledger.Disabled == credential ? ledger.StopCode : null;
    internal bool Enrolling => Value.EnrollmentDigest != null && credential != ledger.Accepted && !Revoked;
    internal bool Interrupted => ledger.Pending != null;
    internal bool DesktopStopped { get; private set; }

    internal void SetDesktopStopped(bool stopped)
    {
        if (DesktopStopped == stopped) return;
        DesktopStopped = stopped;
        Generation++;
    }

    internal bool MaintenanceAllowed => !DesktopStopped && !Review && !Interrupted && !closing;
    internal bool Active => MaintenanceAllowed && !Revoked && Value.SyncEnabled && credential != null;
    internal bool PreservePending => Value.SyncEnabled || Revoked || StopCode != null;
    internal DateTimeOffset NotBefore => account == null ? default : ledger.Retry.GetValueOrDefault(account);
    internal string RecoveryNote { get; }
    internal event Action? Changed;

    internal AccountCoordinator(ProfileStore store, Func<object, Task<JsonElement>> call, TimeProvider clock)
    {
        this.store = store;
        this.call = call;
        this.clock = clock;
        journal = store.Accounts;
        var load = store.LoadSettings();
        var value = load.Value;
        var notes = new List<string>(load.Notes);
        if (load.Source != null && load.State == SettingsState.Recovered) notes.Add("Loaded " + load.Source + ".");
        ledger = new();
        if (journal.Copies().Count > 0 || value.HasAccountLedger)
        {
            var current = File.Exists(journal.Current) ? journal.Read(journal.Current, JsonSerializerFromBytes) : null;
            if (current is { Forgotten: not null, Revoked: not null, Retry: not null }) ledger = current;
            else
            {
                ledger = new() { Pending = "damaged account records" };
                // Keep only the digest for local Forget. A later settings rollback
                // must not resurrect the credential we are fencing here.
                if (SyncAccount.Valid(value)) ledger.Forgotten.Add(SyncAccount.Digest(value.SyncConfig!));
                notes.Add("Account records are unreadable. Forget the local pairing before pairing again.");
                value = value.WithoutAccount();
            }
        }
        if (value.AccountRepairRequired) ledger = ledger with { Pending = "account record write failed" };
        if (value.SyncConfig != null)
        {
            if (!SyncAccount.Valid(value))
            {
                notes.Add("The saved pairing was incomplete. Its credential will not be used.");
                value = value.WithoutAccount();
                ledger = ledger with { Pending = "invalid pairing" };
            }
            else if (ledger.Forgotten.Contains(SyncAccount.Digest(value.SyncConfig)))
            {
                notes.Add("This pairing was already forgotten. The old credential was ignored.");
                value = value.WithoutAccount();
            }
            else if (ledger.Disabled == SyncAccount.Digest(value.SyncConfig)) value = value with { SyncEnabled = false };
        }
        if (ledger.Pending != null) notes.Add("An account change did not finish (" + ledger.Pending + ").");
        if (load.State == SettingsState.Recovered || notes.Count != 0)
        {
            // A backup may predate the use of this one-launch permission. Drop it
            // in memory so startup never promotes a recovered settings file.
            value = value with { ReviewRequired = true, Paused = true, SyncEnabled = false, Updates = false, RetryHello = null };
        }
        if (load.State == SettingsState.New && !value.ReviewRequired) value = store.SaveSettings(value);
        Value = value;
        Identify();
        RecoveryNote = string.Join(" ", notes);
    }

    private static AccountLedger JsonSerializerFromBytes(byte[] bytes) =>
        JsonSerializer.Deserialize<AccountLedger>(bytes) ?? throw new InvalidDataException("Empty account records.");

    private void Identify()
    {
        credential = Value.SyncConfig == null ? null : SyncAccount.Digest(Value.SyncConfig);
        account = Value.SyncConfig == null ? null : SyncAccount.Digest(Value.SyncConfig, "root");
    }

    private void Record(AccountLedger next)
    {
        ledger = next;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(ledger);
        try { journal.Write(bytes, keepBackup: false); }
        catch (Exception journalError)
        {
            // If only the journal is unwritable, prevent an older credential from
            // becoming active on restart. The only exit is explicit local Forget.
            ledger = next with { Pending = "account record write failed" };
            Value = Value with { AccountRepairRequired = true, SyncEnabled = false };
            try { Value = store.SaveSettings(Value); }
            catch (Exception settingsError)
            {
                throw new AggregateException("Unable to persist the sync stop. Before restarting, fix storage and forget the pairing.",
                    journalError, settingsError);
            }
            finally { Changed?.Invoke(); }
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private bool storageDirty;

    internal void SetStorage(StoragePaths paths)
    {
        // Persist the core's exact spelling even if the previous hint identifies the
        // same directory. This is a serialization check, not a storage move decision.
        storageDirty |= Value.Blobs != paths.Blobs || Value.Archive != paths.Archive;
        if (!storageDirty) return;
        // A failed preference write must never roll back the displayed database paths.
        Value = Value with { Blobs = paths.Blobs, Archive = paths.Archive };
        if (Review) return; // ConfirmReview saves these paths with the reviewed preferences.
        Value = store.SaveSettings(Value);
        storageDirty = false;
    }

    internal bool TakeHelloRetry(Guid id)
    {
        if (Review || Value.RetryHello is not Guid requested) return false;
        Save(Value with { RetryHello = null });
        return requested == id;
    }

    internal void Save(Preferences value)
    {
        if (Review && value.RetryHello != null)
            throw new InvalidOperationException("Review recovered settings before checking Windows Hello again.");
        if (value.SyncConfig != Value.SyncConfig || value.SyncEnabled != Value.SyncEnabled ||
            value.ReviewRequired != Review || (Review && (!value.Paused || value.Updates)))
            throw new InvalidOperationException("Review recovered settings before resuming capture, enabling updates or changing the pairing.");
        Value = store.SaveSettings(value);
    }

    internal void ConfirmReview()
    {
        if (Interrupted) throw new InvalidOperationException("Forget the interrupted pairing first.");
        Value = store.SaveSettings(Value with { ReviewRequired = false, Paused = true, SyncEnabled = false });
        storageDirty = false;
        Generation++;
        Changed?.Invoke();
    }

    private static CoreException Refused() => new(CoreCode.Refused, "This account action is no longer available. Check the current sync settings.");

    internal async Task<T> SerializedAsync<T>(Func<Task<T>> work)
    {
        await queue.WaitAsync();
        try { return await work(); }
        finally { queue.Release(); }
    }

    private void StopSync(string token, string code)
    {
        Generation++;
        Value = Value with { SyncEnabled = false };
        Record(ledger with { Disabled = token, StopCode = code });
        try { Value = store.SaveSettings(Value with { HasAccountLedger = true }); }
        finally { Changed?.Invoke(); }
    }

    internal Task<JsonElement> RequestAsync(string op, long generation, string? deviceId = null, CancellationToken session = default) =>
        SerializedAsync(async () =>
        {
            session.ThrowIfCancellationRequested();
            if (!Active || generation != Generation || op is not ("sync" or "devices" or "pair" or "revoke")) throw Refused();
            if (clock.GetUtcNow() < NotBefore) throw new CoreException("rate_limited", $"The relay asked to wait until {NotBefore.LocalDateTime:g}.");
            string token = credential!, root = account!;
            JsonElement reply;
            try { reply = await call(new { op, config = Value.SyncConfig, deviceId }); }
            catch (CoreException ex) when (op == "sync" &&
                ex.Code is "account_key_mismatch" or "account_mismatch" or "update_required" or CoreCode.Invalid)
            {
                StopSync(token, ex.Code);
                throw;
            }
            catch (CoreException ex) when (ex.Code == CoreCode.Unauthorized)
            {
                if (Enrolling)
                {
                    StopSync(token, "not_enrolled");
                    throw new CoreException("not_enrolled", "Enroll the device ID and fingerprint on the Worker, then enable sync again.");
                }
                ledger.Revoked.Add(token);
                Generation++;
                Record(ledger);
                Changed?.Invoke();
                throw;
            }
            // A throttled pull may not have reached authentication. A server
            // timestamp proves the pull succeeded before a subsequent throttle.
            if (Enrolling && (op != "sync" || reply.Number("serverTime") > 0 || SyncReport.RetryAfter(reply) == null))
                Record(ledger with { Accepted = token });
            // Even a superseded request can carry a server restriction for this account.
            if (SyncReport.RetryAfter(reply) is { } wait)
            {
                var deadline = clock.GetUtcNow() + wait;
                if (deadline > ledger.Retry.GetValueOrDefault(root))
                {
                    ledger.Retry[root] = deadline;
                    Record(ledger);
                }
            }
            if (generation != Generation || !Active) throw Refused();
            return reply;
        });

    internal async Task SetEnabledAsync(bool enabled, long generation)
    {
        if (closing || Review || Interrupted || Revoked || generation != Generation || credential == null) throw Refused();
        closing = true;
        Generation++;
        try
        {
            // Persist an opt-out immediately, even while the last admitted request drains.
            Value = Value with { SyncEnabled = false };
            if (ledger.Disabled != credential) Record(ledger with { Disabled = credential, StopCode = null });
            var saved = store.SaveSettings(Value with { SyncEnabled = enabled, HasAccountLedger = true });
            if (enabled) Record(ledger with { Disabled = null, StopCode = null });
            Value = saved;
        }
        finally
        {
            await queue.WaitAsync();
            queue.Release();
            closing = false;
            Changed?.Invoke();
        }
    }

    internal Task EnrollAsync(string input, bool join, long generation, CancellationToken session = default) => SerializedAsync(async () =>
    {
        session.ThrowIfCancellationRequested();
        if (closing || Review || Interrupted || credential != null || generation != Generation) throw Refused();
        Record(ledger with { Pending = join ? "joining" : "enrollment" });
        try
        {
            JsonElement reply;
            try { reply = await call(join ? new { op = "join", config = input } : new { op = "bootstrap", url = input }); }
            catch (CoreException ex) when (ex.Code is "invalid" or "invalid_pairing" or "account_mismatch" or "account_unverified" or "worker_outdated")
            {
                Record(ledger with { Pending = null });
                throw;
            }
            var next = Value with { SyncConfig = reply.Text("config"), DeviceId = reply.Text("deviceId"),
                EnrollmentDigest = join ? null : reply.Text("digest"), SyncEnabled = false, HasAccountLedger = true };
            if (!SyncAccount.Valid(next)) throw new InvalidDataException("The new pairing is incomplete.");
            string token = SyncAccount.Digest(next.SyncConfig!);
            if (ledger.Revoked.Contains(token)) throw new InvalidOperationException("That device was revoked. Create a fresh pairing code.");
            Value = store.SaveSettings(next);
            Identify();
            ledger.Forgotten.Remove(token);
            Record(ledger with { Pending = null });
            return true;
        }
        finally { Generation++; Changed?.Invoke(); }
    });

    internal async Task ForgetAsync(long generation, string? revokeSelf = null, CancellationToken session = default)
    {
        if (closing || generation != Generation || (revokeSelf != null && (!Active ||
            !string.Equals(revokeSelf, Value.DeviceId, StringComparison.OrdinalIgnoreCase)))) throw Refused();
        closing = true;
        Generation++;
        try
        {
            await SerializedAsync(async () =>
            {
                session.ThrowIfCancellationRequested();
                if (revokeSelf != null && (Revoked || Interrupted || clock.GetUtcNow() < NotBefore)) throw Refused();
                if (credential != null) ledger.Forgotten.Add(credential);
                Record(ledger with { Pending = revokeSelf == null ? "forgetting" : "revoking this device" });
                if (revokeSelf == null) await call(new { op = "forgetAccount" });
                else
                {
                    try { await call(new { op = "revoke", config = Value.SyncConfig, deviceId = revokeSelf }); }
                    catch (CoreException ex) when (ex.Code == CoreCode.Unauthorized)
                    {
                        ledger.Revoked.Add(credential!);
                        Record(ledger);
                        throw;
                    }
                }
                Value = store.SaveSettings(Value.WithoutAccount() with { HasAccountLedger = true, AccountRepairRequired = false });
                Identify();
                Record(ledger with { Pending = null });
                return true;
            });
        }
        finally { closing = false; Changed?.Invoke(); }
    }
}

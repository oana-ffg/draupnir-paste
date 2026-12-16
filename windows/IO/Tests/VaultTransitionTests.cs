using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using static Draupnir.Tests.Expect;

namespace Draupnir.Tests;

// AR-W1 and AR-W11: the order of a vault setup or reset, with the core and the key provider faked.
internal static class VaultTransitionTests
{
    private sealed class Setup(long entries) : IVaultSetup
    {
        internal readonly List<string> Calls = [];
        internal readonly List<Guid> Deleted = [];
        internal VaultPlan? Asked;
        internal bool Accept = true;
        internal Exception? Fail;
        internal TaskCompletionSource? Hold;
        internal long Entries = entries;
        internal byte[]? Bound;
        internal Guid? Created;

        public async Task<long> CountAsync()
        {
            Calls.Add("count");
            if (Hold != null) await Hold.Task.Bounded();
            return Entries;
        }

        public bool Confirm(VaultPlan plan)
        {
            Calls.Add("confirm");
            Asked = plan;
            return Accept;
        }

        public Task<(VaultKey Private, byte[] Public)> KeypairAsync()
        {
            Calls.Add("keypair");
            return Task.FromResult((VaultKey.Take(RandomNumberGenerator.GetBytes(32)), RandomNumberGenerator.GetBytes(32)));
        }

        public Task<WrappedKey> WrapAsync(VaultKey key)
        {
            Calls.Add("wrap");
            var wrapped = Fixtures.Hello();
            Created = wrapped.HelloId;
            return Task.FromResult(wrapped);
        }

        public Task CommitAsync(long expectedEntries, byte[] publicKey, VaultKey key)
        {
            Calls.Add("commit");
            // The core binds the new key before an IOException, which stands for the app stopping
            // after the core acknowledged.
            if (Fail is IOException) Bound = publicKey;
            if (Fail != null) throw Fail;
            if (expectedEntries != Entries) throw new VaultChangedException(Entries);
            Bound = publicKey;
            return Task.CompletedTask;
        }

        public void DeleteProviderKey(Guid id)
        {
            Calls.Add("delete");
            Deleted.Add(id);
        }
    }

    internal static async Task RunAsync()
    {
        var protector = new FakeProtector();
        await Fixtures.InFolderAsync("Draupnir-Vault-", root => FirstSetup(root, protector));
        await Fixtures.InFolderAsync("Draupnir-Lost-", root => LostNeedsConsent(root, protector));
        await Fixtures.InFolderAsync("Draupnir-Reset-", root => Reset(root, protector));
        await Fixtures.InFolderAsync("Draupnir-Refused-", root => Refused(root, protector));
        await Fixtures.InFolderAsync("Draupnir-Stopped-", root => StoppedAfterCommit(root, protector));
        await Fixtures.InFolderAsync("Draupnir-Twice-", root => OneAtATime(root, protector));
        Keypair();
    }

    // Nothing to lose: no consent, and the new keys are current in both copies.
    private static async Task FirstSetup(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        var keys = store.Keys.Create(Fixtures.HistoryOnly());
        var setup = new Setup(0);
        var next = await new VaultTransition(store.Keys).RunAsync(keys, VaultState.NotSetUp, setup) ?? throw new Exception("the setup returned no keys");
        Check(setup.Calls.SequenceEqual(["count", "keypair", "wrap", "commit"]), "a first setup asks nothing and deletes nothing");
        Check(next is { Generation: 2, Vault: not null } && next.PublicKey!.SequenceEqual(setup.Bound!), "the new keys are those the core bound");
        var selected = await store.Keys.SelectAsync(Fixtures.Database(keys.Key, setup.Bound));
        Check(selected.Source == store.Keys.Path && KeyStore.Same(selected.Keys!, next), "the new keys are current");
        File.WriteAllText(store.Keys.Path, "damaged");
        Check(KeyStore.Same((await store.Keys.SelectAsync(Fixtures.Database(keys.Key, setup.Bound))).Keys!, next), "and backed up");
        Check(!Directory.EnumerateFiles(root, "keys.dat.staged-*").Any(), "no staged copy is left");
    }

    // AR-W1: a history bound to a vault this device has no key for is never "first-time setup",
    // even with no entries; declining changes nothing and creates no key.
    private static async Task LostNeedsConsent(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        var keys = store.Keys.Create(Fixtures.HistoryOnly());
        var before = Fixtures.Snapshot(root);
        var setup = new Setup(0) { Accept = false };
        Check(await new VaultTransition(store.Keys).RunAsync(keys, VaultState.Lost, setup) == null, "declining returns no keys");
        Check(setup.Asked == new VaultPlan(VaultState.Lost, 0) && setup.Calls.SequenceEqual(["count", "confirm"]),
            "a lost vault asks before any key is made");
        Check(Fixtures.Unchanged(before, root), "declining changes nothing");

        var withEntries = new Setup(3) { Accept = false };
        await new VaultTransition(store.Keys).RunAsync(keys, VaultState.NotSetUp, withEntries);
        Check(withEntries.Asked is { Entries: 3, Destructive: true }, "entries always need consent that names them");
    }

    // A reset of a working vault: the old Windows Hello key goes only after the new keys are current.
    private static async Task Reset(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        var keys = store.Keys.Create(Fixtures.WithVault(Fixtures.HistoryOnly()));
        var setup = new Setup(5);
        var next = await new VaultTransition(store.Keys).RunAsync(keys, VaultState.Ready, setup);
        Check(setup.Asked == new VaultPlan(VaultState.Ready, 5), "the consent names the 5 entries lost");
        Check(setup.Calls.SequenceEqual(["count", "confirm", "keypair", "wrap", "commit", "delete"]) &&
            setup.Deleted.SequenceEqual([keys.Vault!.HelloId!.Value]), "the old key is deleted last");
        Check(KeyStore.Same((await store.Keys.SelectAsync(Fixtures.Database(keys.Key, setup.Bound))).Keys!, next!), "the reset keys are current");
    }

    // The core refused, or the vault changed while the user read the prompt: nothing changed, and
    // the new Windows Hello key and staged file are removed.
    private static async Task Refused(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        var keys = store.Keys.Create(Fixtures.WithVault(Fixtures.HistoryOnly()));
        var before = Fixtures.Snapshot(root);
        var refused = new Setup(2) { Fail = new CoreException(CoreCode.Error, "Synthetic refusal.") };
        var changed = new Setup(2);
        foreach (var (setup, run) in new[] { (refused, (IVaultSetup)refused), (changed, new Changing(changed)) })
        {
            var thrown = await Catch(new VaultTransition(store.Keys).RunAsync(keys, VaultState.Ready, run));
            Check(thrown is CoreException or VaultChangedException { Entries: 3 }, "the failure reaches the caller");
            Check(setup.Deleted.SequenceEqual([setup.Created!.Value]), "only the unused new key is deleted");
            Check(Fixtures.Unchanged(before, root), "the key files are as before");
        }
    }

    // An entry is deposited between the consent and the commit.
    private sealed class Changing(Setup inner) : IVaultSetup
    {
        public Task<long> CountAsync() => inner.CountAsync();
        public bool Confirm(VaultPlan plan)
        {
            inner.Entries++;
            return inner.Confirm(plan);
        }
        public Task<(VaultKey Private, byte[] Public)> KeypairAsync() => inner.KeypairAsync();
        public Task<WrappedKey> WrapAsync(VaultKey key) => inner.WrapAsync(key);
        public Task CommitAsync(long expectedEntries, byte[] publicKey, VaultKey key) => inner.CommitAsync(expectedEntries, publicKey, key);
        public void DeleteProviderKey(Guid id) => inner.DeleteProviderKey(id);
    }

    // AR-W10: the core bound the new key and the app stopped before the key file became current.
    // The next start follows the database binding to the staged generation.
    private static async Task StoppedAfterCommit(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        var keys = store.Keys.Create(Fixtures.WithVault(Fixtures.HistoryOnly()));
        var setup = new Setup(1) { Fail = new IOException("Synthetic stop.") };
        Check(await Catch(new VaultTransition(store.Keys).RunAsync(keys, VaultState.Ready, setup)) is VaultCommitUncertainException { InnerException: IOException }, "a failure after binding triggers reconciliation");
        Check(setup.Deleted.Count == 0, "no Windows Hello key is deleted when the outcome is unknown");
        var selection = await store.Keys.SelectAsync(Fixtures.Database(keys.Key, setup.Bound));
        Check(selection.Fit == KeyFit.Fits && selection.Keys!.Vault!.HelloId == setup.Created && selection.Source!.Contains(".staged-", StringComparison.Ordinal),
            "the staged generation the core bound is chosen");
        store.Keys.Commit(selection);
        Check((await store.Keys.SelectAsync(Fixtures.Database(keys.Key, setup.Bound))).Source == store.Keys.Path, "and becomes current");
    }

    private static async Task OneAtATime(string root, FakeProtector protector)
    {
        var store = new ProfileStore(root, protector);
        var keys = store.Keys.Create(Fixtures.HistoryOnly());
        var transition = new VaultTransition(store.Keys);
        var first = new Setup(0) { Hold = new TaskCompletionSource() };
        var running = transition.RunAsync(keys, VaultState.NotSetUp, first);
        await Reject<InvalidOperationException>(() => transition.RunAsync(keys, VaultState.NotSetUp, new Setup(0)));
        first.Hold.SetResult();
        Check(await running.Bounded() != null, "the first change finishes");
    }

    private static async Task<Exception?> Catch(Task task)
    {
        try { await task.Bounded(); }
        catch (Exception ex) when (ex is not TestTimeoutException) { return ex; }
        return null;
    }

    // The keypair reply is parsed into the pinned key without an intermediate string.
    private static void Keypair()
    {
        byte[] secret = RandomNumberGenerator.GetBytes(32), publicKey = RandomNumberGenerator.GetBytes(32);
        byte[] Reply(string privateKey) => System.Text.Encoding.UTF8.GetBytes(
            $$"""{"ok":true,"privateKey":"{{privateKey}}","publicKey":"{{Convert.ToBase64String(publicKey)}}"}""");
        var (key, parsed) = Core.ParseKeypair(Reply(Convert.ToBase64String(secret)));
        using (key) Check(key.Bytes.SequenceEqual(secret) && parsed.SequenceEqual(publicKey), "a key pair reply is read");
        foreach (var invalid in new[] { Convert.ToBase64String(secret[..31]), Convert.ToBase64String([.. secret, 0]), "\\u0041" + Convert.ToBase64String(secret)[1..] })
            Throws<CoreException>(() => Core.ParseKeypair(Reply(invalid)), "an invalid private key is refused");
        Throws<CoreException>(() => Core.ParseKeypair("""{"ok":false,"code":"busy","error":"Synthetic."}"""u8), "a failure is the core's");
    }
}

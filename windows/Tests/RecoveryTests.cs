using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using static Draupnir.Bridge.Checks;

namespace Draupnir.Bridge;

internal static class RecoveryTests
{
    private sealed class Broken : IDataProtector
    {
        public byte[] Protect(byte[] data) => [0];
        public byte[] Unprotect(byte[] data) => [.. data];
    }

    private static void Refuses(Action check, string reason)
    {
        try { check(); }
        catch (FormatException) { return; }
        throw new Exception(reason);
    }

    private static void Storage()
    {
        var old = new StoragePaths("/work/images", null);
        var move = new StorageMove(old, new("/work/elsewhere", null));
        Require(move.ImagesChanged && !move.Disabling && move.After.Archive == null, "Image destination change with archive already off");
        var archive = new StorageMove(new("/work/images", "/work/archive"), old);
        Require(archive.Disabling && !archive.ImagesChanged && !archive.MayDisable(new([new("active", 1, default)], []))
            && !archive.MayDisable(new([], [(CoreCode.StorageUnavailable, "offline")])) && archive.MayDisable(new([], [])),
            "Only a verified empty archive can be disabled");
        foreach (var invalid in new[] { "/work/images/inside", "/work/IMAGES", "/work", "/profile/data" })
            Refuses(() => new StorageMove(old, new(old.Blobs, invalid)).Validate("/profile"), "Overlapping move allowed");
        move.Validate("/profile");
        var committed = new StoragePaths(@"\\?\C:\Users\Runner Account\Images", null);
        string resolved = StorageFolder.LocalName(@"C:\Users\RUNNER~1\Images", committed.Blobs,
            path => path.Replace("RUNNER~1", "Runner Account", StringComparison.Ordinal));
        Require(StorageFolder.Display(resolved) == @"C:\Users\Runner Account\Images" && StorageFolder.Same(committed.Blobs, resolved),
            "Use the final long name from the selected directory handle");
        Require(StorageFolder.Display(@"\\?\UNC\server\folder") == @"\\server\folder" &&
            StorageFolder.Display(@"\\?\Volume{abc}\dir") == @"\\?\Volume{abc}\dir", "Display UNC and preserve volume namespaces");
        foreach (var invalid in new[] { @"\\?\D:\data", @"\\?\UNC\server\folder", @"\\?\S:\elsewhere" })
            Refuses(() => StorageFolder.LocalName(@"S:\data", invalid, path => path), "Redirected drive allowed");
        var direct = new StoragePaths(@"C:\Users\Runner Account\images\", null);
        Require(committed.SameFolders(direct) && !new StorageMove(committed, direct).ImagesChanged, "Verbatim and direct names identify the same image folder");
        foreach (var nested in new[] { @"C:\Users\Runner Account\Images\archive", @"C:\Profile\inside" })
            Refuses(() => new StorageMove(committed, committed with { Archive = nested }).Validate(@"\\?\C:\Profile"),
                "Verbatim parent allowed a nested archive");
        new StorageMove(committed, committed with { Archive = @"C:\Users\Runner Account\Images2" }).Validate(@"C:\Profile");
        var preferences = Directory.CreateTempSubdirectory("Storage-");
        try
        {
            var profile = new ProfileStore(preferences.FullName, new AccountTests.Protector());
            var active = new AccountCoordinator(profile, _ => throw new Exception("relay contact"), TimeProvider.System);
            var saved = new StoragePaths(profile.Images, null);
            var hint = new StoragePaths(profile.Images + Path.DirectorySeparatorChar, null);
            Require(hint.SameFolders(saved), "Equivalent storage hint");
            active.SetStorage(hint);
            active.SetStorage(saved);
            Require(profile.LoadSettings().Value.Blobs == saved.Blobs, "Persist the exact core name even for an equivalent hint");
        }
        finally { preferences.Delete(true); }
    }

    internal static async Task RunAsync()
    {
        var reader = new StorageReader();
        var first = new TaskCompletionSource<StoragePaths>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<StoragePaths>(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmed = reader.RefreshAsync(() => first.Task, _ => { });
        var failed = reader.RefreshAsync(() => second.Task, _ => { });
        first.SetResult(new("/first", null));
        Require(await confirmed == null, "First read succeeded");
        second.SetException(new IOException("Synthetic read fault"));
        Require(await failed != null && !reader.Known, "Failed concurrent read cannot inherit earlier confirmation");
        Require(await reader.RefreshAsync(() => first.Task, _ => throw new IOException("Synthetic save fault")) != null &&
            reader.Known, "Preference failure keeps confirmed paths visible");
        const string folder = @"C:\Tools";
        static bool BrokenPath() => PathList.Contains("\"unclosed", folder, s => s);
        var lookup = PathList.Lookup(() => false, BrokenPath);
        Require(!lookup.Found && lookup.MachineError != null && PathList.Add("A", folder, s => s) == "A;" + folder,
            "An unreadable machine PATH is advisory for a user PATH edit");
        Require(PathList.Lookup(() => true, BrokenPath).Found, "Already listed in user PATH");
        try { PathList.Lookup(BrokenPath, () => true); throw new Exception("Invalid user PATH accepted"); }
        catch (IOException ex) { Require(ex.Message.Length != 0, "User PATH errors are surfaced"); }
        Storage();
        var moved = new StoragePaths("/work/elsewhere", null);
        string[] names = ["history.sqlite", "history.sqlite-wal", "history.sqlite-shm", "keys.dat.bak",
            "settings.dat", "profile.dat", "accounts.dat", "history.sqlite.spool", "images"];
        for (int stop = 1; stop <= names.Length; stop++)
        {
            var root = Directory.CreateTempSubdirectory("Recovery-");
            try
            {
                ProfileStore Open() => new(root.FullName, new AccountTests.Protector());
                var store = Open();
                var broken = new ProfileStore(root.CreateSubdirectory("broken").FullName, new Broken());
                try { broken.Keys.Stage(new(new byte[32], null, null)); throw new Exception("Staged corrupt key"); }
                catch (IOException) { Require(broken.Keys.Scan().Intact.Count == 0, "Verify staged bytes before a reset"); }
                Require(broken.MissingDatabase, "Even a key-only profile cannot silently open an empty history");
                using var owner = store.Lock();
                try { using var other = Open().Lock(); throw new Exception("Second writer admitted"); }
                catch (IOException) { Require(owner.CanWrite, "One owner across sessions"); }
                var when = new DateTime(2026, 3, 4, 5, 6, 7);
                var occupied = Directory.CreateDirectory(Path.Combine(store.Root, "unreadable-20260304-050607"));
                names[^2] = stop % 2 == 0 ? "history.sqlite.spool" : "history.sqlite.SPOOL";
                names[^1] = stop % 2 == 0 ? "images" : "Images";
                Directory.CreateDirectory(Path.Combine(store.Root, names[^2]));
                foreach (string name in names[..^2]) File.WriteAllText(Path.Combine(store.Root, name), "synthetic");
                Directory.CreateDirectory(Path.Combine(store.Root, names[^1]));
                var extra = Path.Combine(store.Root, "history.sqlite2");
                File.WriteAllText(extra, "unrelated");
                int step = 0;
                try
                {
                    store.MoveAside(when, path => Directory.CreateDirectory(path), () =>
                    {
                        if (++step == stop) throw new IOException("injected");
                    });
                    throw new Exception("Interruption missed");
                }
                catch (IOException ex) when (ex.Message == "injected") { Require(step == stop, "Interrupted at requested step"); }
                var restart = Open();
                string? aside = restart.ResumeMove();
                Require(aside != null && aside != occupied.FullName && names.All(name => Path.Exists(Path.Combine(aside, name))) &&
                    File.Exists(Path.Combine(aside!, "manifest.dat")) && File.Exists(extra), "Resume moves only listed profile files");
                var fresh = new AccountCoordinator(restart, _ => throw new Exception("relay contact"), TimeProvider.System);
                Require(!fresh.Active && fresh.Value.SyncConfig == null && fresh.Value.Paused && fresh.Review && !restart.HasHistory &&
                    restart.ResumeMove() == null, "Old account stays parked after interrupted recovery");
                fresh.ConfirmReview();
                File.Move(Path.Combine(store.Root, "settings.dat"), Path.Combine(store.Root, "prior"));
                Directory.CreateDirectory(Path.Combine(store.Root, "settings.dat"));
                try { fresh.SetStorage(moved); throw new Exception("Could not simulate failed preferences write"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Require(fresh.Value.Blobs == moved.Blobs, "Display reflects committed folders on preference failure"); }
                File.WriteAllText(restart.Database + "-wal", "orphan");
                Require(restart.HasHistory && restart.MissingDatabase, "Orphan sidecars block fresh history creation");
            }
            finally { root.Delete(true); }
        }
    }
}

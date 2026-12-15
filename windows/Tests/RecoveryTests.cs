using System;
using System.IO;
using System.Linq;
using static Draupnir.Bridge.Checks;

namespace Draupnir.Bridge;

internal static class RecoveryTests
{
    private sealed class Broken : IDataProtector
    {
        public byte[] Protect(byte[] data) => [0];
        public byte[] Unprotect(byte[] data) => [.. data];
    }

    internal static void Run()
    {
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
                using var owner = store.Lock();
                try { using var other = Open().Lock(); throw new Exception("Second writer admitted"); }
                catch (IOException) { Require(owner.CanWrite, "One owner across sessions"); }
                var when = new DateTime(2026, 3, 4, 5, 6, 7);
                var occupied = Directory.CreateDirectory(Path.Combine(store.Root, "unreadable-20260304-050607"));
                Directory.CreateDirectory(store.Database + ".spool");
                foreach (string name in names[..^2]) File.WriteAllText(Path.Combine(store.Root, name), "synthetic");
                Directory.CreateDirectory(store.Images);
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
                File.WriteAllText(restart.Database + "-wal", "orphan");
                Require(restart.HasHistory && restart.MissingDatabase, "Orphan sidecars block fresh history creation");
            }
            finally { root.Delete(true); }
        }
    }
}

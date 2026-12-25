using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace Sextant.Store.Tests;

/// <summary>
/// Two readers open at the same time must never share one SQLite handle. Microsoft.Data.Sqlite before 10.0.13 marked a
/// pooled connection active before it recorded its owner, so an open that ran in between took the connection for a leaked
/// one and handed it out again (dotnet/efcore#39008). In the service that failed catalog reads with "cannot start a
/// transaction within a transaction" and "SQL logic error".
/// </summary>
[TestClass]
public class ReadConnectionPoolTests
{
    private string _dbPath = null!;
    private IndexDatabase _db = null!;

    [TestInitialize]
    public void Setup()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"sextant_read_pool_{Guid.NewGuid():N}.db");
        _db = new IndexDatabase(_dbPath);
        _db.RunMigrations();
    }

    [TestCleanup]
    public void Cleanup() => SqliteTestDatabase.Delete(_dbPath, _db);

    // The race below only fails most of the time on an affected driver; this guard fails every time.
    [TestMethod]
    public void Driver_IsNotOlderThanThePoolOwnershipFix()
    {
        var version = typeof(SqliteConnection).Assembly.GetName().Version!;
        Assert.IsTrue(version >= new Version(10, 0, 13),
            $"Microsoft.Data.Sqlite {version} can hand one pooled connection to two openers (dotnet/efcore#39008).");
    }

    [TestMethod]
    public void ConcurrentReaders_NeverShareAHandle()
    {
        const int readers = 16;
        var stopwatch = Stopwatch.StartNew();
        using var wave = new Barrier(readers + 1);
        var open = new SqliteConnection?[readers];
        var stop = false;
        var threads = Enumerable.Range(0, readers).Select(i => new Thread(() =>
        {
            while (true)
            {
                wave.SignalAndWait();
                if (Volatile.Read(ref stop))
                    return;
                try { open[i] = _db.OpenReadConnection(); }
                catch (SqliteException) { open[i] = null; }
                wave.SignalAndWait();
            }
        }) { IsBackground = true }).ToArray();
        foreach (var thread in threads)
            thread.Start();

        var waves = 0;
        var shared = 0;
        var failed = 0;
        while (shared == 0 && failed == 0 && stopwatch.Elapsed < TimeSpan.FromSeconds(5))
        {
            // The race needs a pool that grows, so every wave starts from an empty one.
            using (var pool = _db.OpenReadConnection())
                SqliteConnection.ClearPool(pool);
            wave.SignalAndWait();
            wave.SignalAndWait();
            waves++;
            var opened = open.OfType<SqliteConnection>().ToList();
            failed = readers - opened.Count;
            shared = opened.Count - opened.Select(c => c.Handle!.DangerousGetHandle()).Distinct().Count();
            foreach (var connection in opened)
                connection.Dispose();
        }
        Volatile.Write(ref stop, true);
        wave.SignalAndWait();
        foreach (var thread in threads)
            thread.Join();

        Assert.AreEqual(0, shared + failed, $"{shared} shared handle(s), {failed} failed open(s) in wave {waves} ({stopwatch.Elapsed.TotalSeconds:0.0} s).");
    }
}

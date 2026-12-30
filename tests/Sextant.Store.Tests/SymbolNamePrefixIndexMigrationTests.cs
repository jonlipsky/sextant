using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Sextant.Store.Tests;

/// <summary>
/// Issue #196: migration 025 adds the search indexes and is identity-neutral. It advances the database schema
/// (<see cref="IndexDatabase.LatestSchemaVersion"/>) but not the schema folded into snapshot identities
/// (<see cref="IndexDatabase.SnapshotSchemaVersion"/>), so upgrading re-indexes nothing.
/// </summary>
[TestClass]
public class SymbolNamePrefixIndexMigrationTests
{
    private string _dbPath = null!;

    [TestInitialize]
    public void TestInitialize() =>
        _dbPath = Path.Combine(Path.GetTempPath(), $"sextant_test_{Guid.NewGuid():N}.db");

    [TestCleanup]
    public void TestCleanup() => SqliteTestDatabase.Delete(_dbPath);

    [TestMethod]
    public void Migration025_CreatesTheNoCaseSearchIndexes()
    {
        using var db = new IndexDatabase(_dbPath);
        db.RunMigrations();

        Assert.AreEqual("project_id|display_name:NOCASE", IndexColumns(db.GetConnection(), "ix_symbols_project_name_nocase"));
        Assert.AreEqual("remote_url:NOCASE", IndexColumns(db.GetConnection(), "ix_repositories_remote_url_nocase"));
    }

    [TestMethod]
    public void Migration025_UpgradesASchema24Database_KeepingItsRowsAndItsRunLedger()
    {
        using (var db = new IndexDatabase(_dbPath))
        {
            db.RunMigrations();
            var conn = db.GetConnection();
            Exec(conn, "DROP INDEX ix_repositories_key; DROP INDEX ix_snapshot_jobs_snapshot_branch; ALTER TABLE repositories DROP COLUMN repository_key; " +
                "ALTER TABLE snapshot_jobs DROP COLUMN replaced_by_admission_id; " +
                "DROP TABLE branch_intents; " +
                "DROP TABLE pending_refreshes; DROP TABLE queued_ensures; DROP TABLE writer_run_state; DROP TABLE retired_branch_heads; DROP TABLE branch_advance_handovers; DROP TABLE snapshot_job_timings; " +
                "DROP TABLE completed_refresh_admissions; " +
                "DROP INDEX ix_symbols_project_name_nocase; DROP INDEX ix_repositories_remote_url_nocase; " +
                "DROP INDEX ix_snapshot_jobs_completed_at; ALTER TABLE symbols DROP COLUMN declaration; " +
                "DELETE FROM schema_version WHERE version >= 25;");
            var runs = new IndexRunStore(conn);
            Assert.AreEqual(1, runs.MarkComplete(runs.BeginRun("full", 1), 2, 1));
            Assert.AreEqual(24, db.CurrentSchemaVersion);
        }

        using (var db = new IndexDatabase(_dbPath))
        {
            db.RunMigrations();
            Assert.AreEqual(IndexDatabase.LatestSchemaVersion, db.CurrentSchemaVersion);
            Assert.IsNotNull(new IndexRunStore(db.GetConnection()).GetLastCompleteRun(), "an index-only migration keeps index_runs");
            Assert.IsNotNull(IndexColumns(db.GetConnection(), "ix_symbols_project_name_nocase"));
        }
    }

    [TestMethod]
    public void SnapshotSchemaVersion_IsTheLatestMigrationThatIsNotIdentityNeutral()
    {
        var versions = Migrations().Select(m => m.Version).ToList();

        Assert.AreEqual(versions.Max(), IndexDatabase.LatestSchemaVersion);
        Assert.AreEqual(versions.Where(v => !IndexDatabase.IdentityNeutralMigrations.Contains(v)).Max(), IndexDatabase.SnapshotSchemaVersion);
        Assert.Contains(25, IndexDatabase.IdentityNeutralMigrations);
        Assert.Contains(27, IndexDatabase.IdentityNeutralMigrations);
        Assert.Contains(28, IndexDatabase.IdentityNeutralMigrations);
        Assert.Contains(31, IndexDatabase.IdentityNeutralMigrations);
        Assert.Contains(35, IndexDatabase.IdentityNeutralMigrations);
        Assert.Contains(42, IndexDatabase.IdentityNeutralMigrations);
        Assert.Contains(43, IndexDatabase.IdentityNeutralMigrations);
        Assert.Contains(44, IndexDatabase.IdentityNeutralMigrations);
        Assert.Contains(45, IndexDatabase.IdentityNeutralMigrations);
        Assert.Contains("pending_refreshes", IndexDatabase.ServiceJobTables);
        Assert.Contains("completed_refresh_admissions", IndexDatabase.ServiceJobTables);
        Assert.Contains("branch_intents", IndexDatabase.ServiceJobTables);
        Assert.Contains("snapshot_jobs", IndexDatabase.ServiceJobTables);
        // Adding 025 left every snapshot identity (and so every published snapshot's reuse) as it was at 24.
    }

    [TestMethod]
    public void IdentityNeutralMigrations_OnlyChangeIndexesOrOptionalMetadata()
    {
        // An identity-neutral migration may only change indexes or metadata tables that the indexer never reads or writes.
        // Migration 035 clears queued_ensures; migration 042 adds nullable coalescing status metadata to service tables.
        var telemetry = string.Join("|", IndexDatabase.ServiceJobTables.Select(Regex.Escape));
        var migrations = Migrations().ToDictionary(m => m.Version, m => m.Sql);
        foreach (var version in IndexDatabase.IdentityNeutralMigrations)
        {
            Assert.IsTrue(migrations.TryGetValue(version, out var sql), $"migration {version} exists");
            var statements = Regex.Replace(sql, "--[^\n]*", "")
                .Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            Assert.IsNotEmpty(statements, $"migration {version} has statements");
            foreach (var statement in statements)
                Assert.IsTrue(
                    Regex.IsMatch(statement, @"^(CREATE\s+(UNIQUE\s+)?INDEX|DROP\s+INDEX)\s", RegexOptions.IgnoreCase)
                    || Regex.IsMatch(statement, $@"^CREATE\s+TABLE\s+({telemetry})\s*\(", RegexOptions.IgnoreCase)
                    || (version == 35 && Regex.IsMatch(statement, @"^DELETE\s+FROM\s+queued_ensures$", RegexOptions.IgnoreCase))
                    || (version == 43 && statement.StartsWith("CREATE TABLE IF NOT EXISTS snapshot_project_inputs (", StringComparison.Ordinal))
                    // 044 rebuilds snapshot_dependencies to widen its unique key, copying every row unchanged.
                    || (version == 44 && (statement == "ALTER TABLE snapshot_dependencies RENAME TO old_snapshot_dependencies"
                        || statement.StartsWith("CREATE TABLE snapshot_dependencies (", StringComparison.Ordinal)
                        || statement == "INSERT INTO snapshot_dependencies SELECT * FROM old_snapshot_dependencies"
                        || statement == "DROP TABLE old_snapshot_dependencies"))
                    || (version == 42 && Regex.IsMatch(statement,
                        @"^ALTER\s+TABLE\s+(branch_intents|snapshot_jobs)\s+ADD\s+COLUMN\s+replaced_by_admission_id\s+TEXT$",
                        RegexOptions.IgnoreCase)),
                    $"migration {version} changes data outside identity-neutral service metadata: {statement}");
        }
    }

    private static IEnumerable<(int Version, string Sql)> Migrations()
    {
        var assembly = typeof(IndexDatabase).Assembly;
        foreach (var name in assembly.GetManifestResourceNames())
        {
            var match = Regex.Match(name, @"^Sextant\.Store\.Migrations\.(\d{3})_.*\.sql$");
            if (!match.Success)
                continue;
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            yield return (int.Parse(match.Groups[1].Value), reader.ReadToEnd());
        }
    }

    // "column[:COLLATION]|…" for the index's key columns, or null if there is no such index.
    private static string? IndexColumns(SqliteConnection conn, string index)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name, coll FROM pragma_index_xinfo(@index) WHERE key = 1 ORDER BY seqno;";
        cmd.Parameters.AddWithValue("@index", index);
        var columns = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var collation = reader.GetString(1);
            columns.Add(collation == "BINARY" ? reader.GetString(0) : $"{reader.GetString(0)}:{collation}");
        }
        return columns.Count == 0 ? null : string.Join("|", columns);
    }

    private static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}

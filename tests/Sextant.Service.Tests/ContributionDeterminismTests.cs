using System.Text;
using Microsoft.Data.Sqlite;
using Sextant.Core;
using Sextant.Core.Platform;
using Sextant.Service.Contributions;

namespace Sextant.Service.Tests;

/// <summary>
/// Issue #507: contribution artifacts are deterministic for identical committed inputs. The canonical
/// digest excludes producer provenance (clock, worker identity, CLI/SDK/toolchain versions, workloads,
/// execution provenance, signature) and is insensitive to SQLite page layout / row insertion order; the
/// canonical payload rewrite also yields identical artifact bytes when provenance is held fixed.
/// </summary>
[TestClass]
public class ContributionDeterminismTests
{
    private const string Repo = "https://github.com/octo/app";
    private const string Commit = "cafebabecafebabecafebabecafebabecafebabe";
    private const string Cap = "linux-x64|net8.0|sdk-8.0.400";

    private static readonly PayloadProjectSpec[] Projects =
        [new("src/App/App.csproj", "net8.0", 3), new("src/Lib/Lib.csproj", "net8.0", 2)];

    [TestMethod]
    public void Canonical_digest_is_equal_for_different_clock_and_producer()
    {
        var reference = ContributionTestFixtures.BuildArtifact(Repo, Commit, Cap, Projects);
        var other = ContributionTestFixtures.BuildArtifact(
            Repo, Commit, Cap, Projects,
            payloadNowUnixMs: ContributionTestFixtures.DefaultNowUnixMs + 86_400_000,
            manifestCreatedAtUnixMs: ContributionTestFixtures.DefaultNowUnixMs + 999_999_999,
            provenance: new ContributionProvenance
            {
                Tenant = "octo",
                Producer = "different-worker",
                CliVersion = "9.8.7",
                ExecutionProvenance = "ci-run-456",
                Workloads = ["android", "maui"]
            });

        Assert.AreEqual(reference.ContentAddress, other.ContentAddress,
            "the canonical digest must be identical across producer identity and clock differences");
        Assert.AreEqual(reference.Manifest.ManifestHash, other.Manifest.ManifestHash);
        CollectionAssert.AreEqual(reference.Manifest.CanonicalContentBytes(), other.Manifest.CanonicalContentBytes());
        Assert.AreNotEqual(reference.WireHash, other.WireHash,
            "provenance stays on the wire as documentation/attestation, outside the canonical digest");
    }

    [TestMethod]
    public void Artifact_bytes_are_identical_for_identical_inputs_and_matching_provenance()
    {
        var a = ContributionTestFixtures.BuildArtifact(Repo, Commit, Cap, Projects);
        var b = ContributionTestFixtures.BuildArtifact(Repo, Commit, Cap, Projects);

        Assert.AreEqual(a.WireHash, b.WireHash);
        CollectionAssert.AreEqual(a.ToArray(), b.ToArray());
        Assert.AreEqual(a.ContentAddress, b.ContentAddress);
    }

    [TestMethod]
    public void Canonical_digest_changes_when_semantic_content_changes()
    {
        var baseline = ContributionTestFixtures.BuildArtifact(Repo, Commit, Cap, Projects);

        var differentCommit = ContributionTestFixtures.BuildArtifact(Repo, Commit + "0", Cap, Projects);
        var differentTenant = ContributionTestFixtures.BuildArtifact(Repo, Commit, Cap, Projects, tenant: "other");
        var differentCapability = ContributionTestFixtures.BuildArtifact(Repo, Commit, "win-x64|net8.0", Projects);
        var differentSymbols = ContributionTestFixtures.BuildArtifact(Repo, Commit, Cap,
            [new PayloadProjectSpec("src/App/App.csproj", "net8.0", 4)]);
        var dirty = ContributionTestFixtures.BuildArtifact(Repo, Commit, Cap, Projects, workingTreeDirty: true);

        foreach (var (name, other) in new[]
                 {
                     ("commit", differentCommit), ("tenant", differentTenant),
                     ("capability", differentCapability), ("payload", differentSymbols), ("dirty", dirty)
                 })
            Assert.AreNotEqual(baseline.ContentAddress, other.ContentAddress, $"{name} must change the canonical digest");
    }

    [TestMethod]
    public void Provenance_fields_are_excluded_from_the_canonical_digest()
    {
        var baseline = ContributionTestFixtures.BuildArtifact(Repo, Commit, Cap, Projects);

        var annotated = ContributionTestFixtures.BuildArtifact(Repo, Commit, Cap, Projects,
            mutateManifest: m => m with
            {
                CliVersion = "different-cli",
                RoslynVersion = "different-roslyn",
                MsBuildVersion = "different-msbuild",
                SdkVersion = "different-sdk",
                ToolchainFingerprint = "os=Windows;arch=X64;framework=.NET 10.0",
                Workloads = ["ios", "android"],
                Producer = "another-machine",
                ExecutionProvenance = "pipeline/42",
                CreatedAtUnixMs = m.CreatedAtUnixMs + 123_456,
                Signature = "attestation-abc"
            });

        Assert.AreEqual(baseline.ContentAddress, annotated.ContentAddress);
        Assert.AreEqual(baseline.Manifest.ManifestHash, annotated.Manifest.ManifestHash);
        Assert.AreNotEqual(baseline.Manifest.CanonicalBytes(), annotated.Manifest.CanonicalBytes(),
            "the full wire manifest still carries provenance outside the canonical digest");
        Assert.AreNotEqual(baseline.WireHash, annotated.WireHash);
    }

    [TestMethod]
    public void Payload_digest_ignores_row_insertion_order_and_sqlite_layout()
    {
        var a = CreateSimpleSqlite("INSERT INTO t(a, b) VALUES (1, 'x'), (2, 'y');");
        var b = CreateSimpleSqlite("INSERT INTO t(a, b) VALUES (2, 'y'), (1, 'x');");
        var c = CreateSimpleSqlite("INSERT INTO t(a, b) VALUES (1, 'x'), (2, 'z');");

        Assert.AreNotEqual(a, b, "SQLite page bytes differ with insertion order");
        Assert.AreEqual(
            ContributionPayloadCanonicalizer.ComputeDigest(a),
            ContributionPayloadCanonicalizer.ComputeDigest(b),
            "the canonical payload digest depends on the row SET, not rowids or page layout");
        Assert.AreNotEqual(
            ContributionPayloadCanonicalizer.ComputeDigest(a),
            ContributionPayloadCanonicalizer.ComputeDigest(c),
            "a semantic row change must change the canonical payload digest");
    }

    [TestMethod]
    public void Payload_digest_ignores_volatile_columns_and_producer_paths()
    {
        var artifact = ContributionTestFixtures.BuildArtifact(Repo, Commit, Cap, Projects);
        var baselineDigest = ContributionPayloadCanonicalizer.ComputeDigest(artifact.Payload);
        var mutatedPath = Path.Combine(Path.GetTempPath(), $"sextant_mutate_{Guid.NewGuid():N}.db");
        try
        {
            File.WriteAllBytes(mutatedPath, artifact.Payload.ToArray());
            using (var conn = new SqliteConnection($"Data Source={mutatedPath};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    UPDATE projects SET disk_path = '/some/other/machine/App.csproj', last_indexed_at = 42;
                    UPDATE index_runs SET started_at = 99, final_db_bytes = 123456;
                    """;
                cmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();

            Assert.AreNotEqual(artifact.WireHash, HashFile(mutatedPath));
            Assert.AreEqual(baselineDigest, ContributionPayloadCanonicalizer.ComputeDigest(File.ReadAllBytes(mutatedPath)),
                "volatile timing/size columns and producer-local absolute paths sit outside the canonical digest");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(mutatedPath);
        }
    }

    [TestMethod]
    public void CanonicalizeFile_normalizes_paths_and_timestamps_without_losing_semantics()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sextant_canonical_{Guid.NewGuid():N}.db");
        try
        {
            using (var db = new Sextant.Store.IndexDatabase(path))
            {
                db.RunMigrations();
                var conn = db.GetConnection();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = """
                        INSERT INTO repositories (remote_url, created_at) VALUES (@repo, 1234);
                        INSERT INTO solutions (file_path, name, last_indexed_at) VALUES (@sol, 'App', 1234);
                        INSERT INTO projects (canonical_id, git_remote_url, repo_relative_path, disk_path, last_indexed_at)
                        VALUES ('c1', @repo, 'src/App/App.csproj', '/producer/checkout/src/App/App.csproj', 1234);
                        """;
                    cmd.Parameters.AddWithValue("@repo", Repo);
                    cmd.Parameters.AddWithValue("@sol", "/producer/checkout/src/App.slnx");
                    cmd.ExecuteNonQuery();
                }
            }
            SqliteConnection.ClearAllPools();

            ContributionPayloadCanonicalizer.CanonicalizeFile(path);

            using var check = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
            check.Open();
            using var c = check.CreateCommand();
            c.CommandText = "SELECT disk_path, last_indexed_at FROM projects;";
            using (var r = c.ExecuteReader())
            {
                Assert.IsTrue(r.Read());
                Assert.IsTrue(r.IsDBNull(0), "producer-local project disk_path is cleared");
                Assert.AreEqual(0L, r.GetInt64(1), "timestamps are normalized to zero");
            }
            c.CommandText = "SELECT file_path, last_indexed_at FROM solutions;";
            using (var r = c.ExecuteReader())
            {
                Assert.IsTrue(r.Read());
                Assert.AreEqual("/src/App.slnx", r.GetString(0), "solution path is checkout-relative but keeps the suffix importer matches");
                Assert.AreEqual(0L, r.GetInt64(1));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
        }
    }

    [TestMethod]
    public void Version_1_artifacts_remain_readable_and_version_3_without_provider_sections_is_rejected()
    {
        var v1 = ContributionTestFixtures.BuildArtifact(Repo, Commit, Cap, Projects,
            mutateManifest: m => m with { Version = "1" });
        var parsed = ContributionArtifact.ReadFrom(v1.ToArray(), long.MaxValue);

        Assert.AreEqual("1", parsed.Manifest.Version);
        Assert.AreEqual(v1.ContentAddress, parsed.ContentAddress);

        var v3 = ContributionTestFixtures.BuildArtifact(Repo, Commit, Cap, Projects,
            mutateManifest: m => m with { Version = "3" });
        Assert.ThrowsExactly<ContributionFormatException>(
            () => ContributionArtifact.ReadFrom(v3.ToArray(), long.MaxValue));
    }

    private static byte[] CreateSimpleSqlite(string inserts)
    {
        var path = Path.Combine(Path.GetTempPath(), $"sextant_simple_{Guid.NewGuid():N}.db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT NOT NULL); {inserts}";
                cmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();
            return File.ReadAllBytes(path);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDelete(path);
        }
    }

    private static string HashFile(string path) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    private static void TryDelete(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try { if (File.Exists(path + suffix)) File.Delete(path + suffix); } catch { /* best effort */ }
        }
    }
}

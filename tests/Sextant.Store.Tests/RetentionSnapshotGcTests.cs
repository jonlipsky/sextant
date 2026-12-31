using Microsoft.Data.Sqlite;
using Sextant.Core;
using Sextant.Store;

namespace Sextant.Store.Tests;

/// <summary>
/// Service-owned retention/GC of immutable snapshot DATA (issues #46/#37/#54). Phase 9 only added
/// BranchPointerProtection and DEFERRED snapshot-data GC to the service. Now that the service owns the
/// durable catalog + retention endpoint, retention reclaims the semantic rows owned by snapshots that no
/// RETAINED generation, branch pointer, or retained consumer still references — while sparing:
/// <list type="bullet">
///   <item>a provider referenced by ANY retained consumer generation, not just branch-pointed heads (#54);</item>
///   <item>a branch-pointed snapshot (Phase-9 BranchPointerProtection);</item>
///   <item>source blobs still referenced by a surviving snapshot's symbols, with a BOUNDED prune (#37).</item>
/// </list>
/// </summary>
[TestClass]
public class RetentionSnapshotGcTests
{
    private string _dbPath = null!;
    private IndexDatabase _db = null!;
    private SqliteConnection _conn = null!;
    private SnapshotStore _snapshots = null!;
    private long _now;

    private long _consumerNew, _consumerOld, _providerShared, _providerOrphan, _branchPointed;
    private long _cnBlob, _coBlob, _psBlob, _poBlob, _bpBlob;

    [TestInitialize]
    public void TestInitialize()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"sextant_snapgc_{Guid.NewGuid():N}.db");
        _db = new IndexDatabase(_dbPath);
        _db.RunMigrations();
        _conn = _db.GetConnection();
        _snapshots = new SnapshotStore(_conn);
        _now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var appRepo = _snapshots.EnsureRepository("https://github.com/org/app", _now);
        var libRepo = _snapshots.EnsureRepository("https://github.com/org/lib", _now);

        // Three generations, each isolated so branch-pointer protection of one does not spare another:
        //   runData   — superseded consumer + its providers (no branch pointer, not servable ⇒ deletable)
        //   runBranch — the branch-pointed snapshot (protected by BranchPointerProtection)
        //   runNew    — newest complete ⇒ servable, holds the retained consumer
        var runData = CompleteRun(1);
        var runBranch = CompleteRun(2);
        var runNew = CompleteRun(3);

        // Retained consumer on the servable generation.
        _consumerNew = Snapshot(appRepo, runNew, "commit-new");
        var cnProj = ProjectRow(_consumerNew, "cn");
        _cnBlob = SymbolWithBlob(cnProj, "cn");

        // Superseded consumer on the deletable generation (data-GC eligible).
        _consumerOld = Snapshot(appRepo, runData, "commit-old");
        var coProj = ProjectRow(_consumerOld, "co");
        _coBlob = SymbolWithBlob(coProj, "co");

        // Provider shared by BOTH consumers — must survive because a RETAINED consumer references it (#54).
        _providerShared = Snapshot(libRepo, runData, "prov-shared", isProvider: true);
        var psProj = ProjectRow(_providerShared, "ps");
        _psBlob = SymbolWithBlob(psProj, "ps");
        Dep(_consumerNew, cnProj, _providerShared, psProj, libRepo);
        Dep(_consumerOld, coProj, _providerShared, psProj, libRepo);

        // Provider referenced ONLY by the superseded consumer — orphaned, must be GC'd.
        _providerOrphan = Snapshot(libRepo, runData, "prov-orphan", isProvider: true);
        var poProj = ProjectRow(_providerOrphan, "po");
        _poBlob = SymbolWithBlob(poProj, "po");
        Dep(_consumerOld, coProj, _providerOrphan, poProj, libRepo);

        // Branch-pointed snapshot on its own generation — always spared (BranchPointerProtection).
        _branchPointed = Snapshot(appRepo, runBranch, "branch-head");
        var bpProj = ProjectRow(_branchPointed, "bp");
        _bpBlob = SymbolWithBlob(bpProj, "bp");
        var branchId = _snapshots.EnsureBranch(appRepo, "release/1.0", false, _now);
        _snapshots.SetBranchPointer(branchId, _branchPointed, _now);
    }

    [TestCleanup]
    public void TestCleanup() => SqliteTestDatabase.Delete(_dbPath, _db);

    // keep=0 forces every non-servable generation deletable regardless of GetAllRuns ordering, so the
    // classification is deterministic: runOld's superseded snapshots are the only data-GC candidates.
    private RetentionPolicy Policy() =>
        new() { KeepCompleteGenerations = 0, ApiSnapshotKeepCommits = 0, PruneSupersededSourceBlobs = true };

    [TestMethod]
    public void EarlyLedgerBatchDeletesUnreferencedRunWhileSnapshotBacklogRemains()
    {
        var unused = CompleteRun(40);
        CompleteRun(41);
        var store = new RetentionService(_conn, Policy());
        var plan = store.CreatePlan();
        var before = plan.RemainingSnapshots;
        Assert.IsTrue(before > 0);
        var batch = store.ExecuteBatch(plan, tailOnly: true);
        Assert.IsTrue(batch.Deleted.Any(run => run.Id == unused));
        Assert.AreEqual(before, plan.RemainingSnapshots);
        Assert.IsNotNull(_snapshots.GetById(_consumerOld));
    }

    [TestMethod]
    public void MappingAddedAfterPlanningProtectsTheProjectAndItsSource()
    {
        var pid = ScalarLong($"SELECT id FROM projects WHERE snapshot_id = {_consumerOld}");
        _snapshots.MapProject(_consumerOld, pid);
        var retention = new RetentionService(_conn, Policy()) { ProjectChunkRowLimit = 1 };
        var plan = retention.CreatePlan();
        _snapshots.MapProject(_consumerNew, pid);
        while (plan.RemainingSnapshots > 0)
            Assert.IsNull(retention.ExecuteBatch(plan).StopReason);
        Assert.IsNull(_snapshots.GetById(_consumerOld));
        Assert.AreEqual(1L, BlobCount(_coBlob));
        Assert.AreEqual(1L, ScalarLong($"SELECT COUNT(*) FROM symbols WHERE project_id = {pid}"));
        Assert.AreEqual(_consumerNew, ScalarLong($"SELECT snapshot_id FROM projects WHERE id = {pid}"));

        CompleteRun(50);
        new RetentionService(_conn, Policy()).Execute();
        Assert.AreEqual(0L, BlobCount(_coBlob));
        Assert.AreEqual(0L, ScalarLong($"SELECT COUNT(*) FROM projects WHERE id = {pid}"));
    }

    [TestMethod]
    public void Plan_DoesNotModify_ButReportsOrphanedSnapshotData()
    {
        var before = ScalarLong("SELECT COUNT(*) FROM snapshots;");
        var report = new RetentionService(_conn, Policy()).Plan();

        Assert.IsTrue(report.DryRun);
        Assert.AreEqual(2, report.SnapshotsDeleted, "consumerOld + providerOrphan are reported orphaned");
        Assert.AreEqual(2, report.SnapshotProjectVersionsDeleted, "their project-version rows are reported reclaimable");
        Assert.AreEqual(before, ScalarLong("SELECT COUNT(*) FROM snapshots;"), "Plan must not delete snapshots");
    }

    [TestMethod]
    public void Execute_GcsOrphanedSnapshotData_SparesRetainedProvidersAndBranchHeads()
    {
        var report = new RetentionService(_conn, Policy()).Execute();

        Assert.AreEqual(2, report.SnapshotsDeleted);
        Assert.AreEqual(2, report.SnapshotProjectVersionsDeleted);

        // Orphaned snapshots and their data are gone.
        Assert.IsNull(_snapshots.GetById(_consumerOld), "superseded consumer snapshot GC'd (#46)");
        Assert.IsNull(_snapshots.GetById(_providerOrphan), "provider referenced only by a superseded consumer GC'd (#46)");
        Assert.AreEqual(0, ProjectCount(_consumerOld), "superseded consumer's project rows cascade-deleted");
        Assert.AreEqual(0, ProjectCount(_providerOrphan), "orphan provider's project rows cascade-deleted");

        // #54: the shared provider survives because a RETAINED consumer still references it.
        Assert.IsNotNull(_snapshots.GetById(_providerShared), "provider referenced by a retained consumer is spared (#54)");
        Assert.IsTrue(ProjectCount(_providerShared) > 0, "shared provider's project-version rows are preserved");

        // Retained + branch-pointed snapshots untouched.
        Assert.IsNotNull(_snapshots.GetById(_consumerNew), "servable consumer snapshot preserved");
        Assert.IsNotNull(_snapshots.GetById(_branchPointed), "branch-pointed snapshot preserved (BranchPointerProtection)");

        // #37: source blobs newly orphaned by the snapshot GC are pruned; still-referenced blobs survive.
        Assert.AreEqual(0, BlobCount(_coBlob), "superseded consumer's blob pruned (#37)");
        Assert.AreEqual(0, BlobCount(_poBlob), "orphan provider's blob pruned (#37)");
        Assert.AreEqual(1, BlobCount(_cnBlob), "servable consumer's blob retained");
        Assert.AreEqual(1, BlobCount(_psBlob), "shared provider's blob retained (#54)");
        Assert.AreEqual(1, BlobCount(_bpBlob), "branch-pointed snapshot's blob retained");
    }

    [TestMethod]
    public void Execute_GcdSnapshot_CascadesItsCoverageRow_RetainedSnapshotKeepsIt()
    {
        var coverage = new SnapshotCoverageStore(_conn);
        var partial = new SnapshotCoverage { Verdict = SnapshotCoverageVerdict.Partial, Reasons = ["gap"] };
        coverage.Record(_consumerOld, partial, _now);
        coverage.Record(_consumerNew, partial, _now);

        new RetentionService(_conn, Policy()).Execute();

        Assert.IsNull(_snapshots.GetById(_consumerOld));
        Assert.AreEqual(0, ScalarLong($"SELECT COUNT(*) FROM snapshot_coverage WHERE snapshot_id = {_consumerOld};"),
            "a GC'd snapshot's coverage row cascades with it (#119)");
        Assert.IsNotNull(coverage.Get(_consumerNew), "a retained snapshot keeps its coverage");
    }

    [TestMethod]
    [DataRow(SnapshotStatus.Pending)]
    [DataRow(SnapshotStatus.Failed)]
    [DataRow(SnapshotStatus.Partial)]
    public void RetriedSnapshot_RebindsToPublishingRun_StaysInWindowThenExpires(string status)
    {
        var runs = new IndexRunStore(_conn);
        var first = runs.BeginRun("full", _now + 10, "retry", IndexProfiles.Deep, (long)IndexFeature.Deep);
        var repo = _snapshots.EnsureRepository("https://github.com/org/retry", _now);
        var retry = Snapshot(repo, first, "retry");
        ProjectRow(retry, "retry");
        _snapshots.MarkStatus(retry, status);
        runs.AbandonRun(first, _now + 11);
        var second = runs.BeginRun("full", _now + 20, "retry", IndexProfiles.Deep, (long)IndexFeature.Deep);
        Exec("BEGIN IMMEDIATE;");
        _snapshots.RestageForRun(retry, second);
        Assert.AreEqual(second, _snapshots.GetById(retry)!.RunId);
        Assert.AreEqual(SnapshotStatus.Pending, _snapshots.GetById(retry)!.Status);
        _snapshots.MarkComplete(retry, _now + 21);
        runs.MarkComplete(second, _now + 21, 1);
        Exec("COMMIT;");
        var newer = CompleteRun(30);

        new RetentionService(_conn, new RetentionPolicy { KeepCompleteGenerations = 2 }).Execute();
        Assert.IsNotNull(_snapshots.GetById(retry), "retry's publishing generation is inside the keep window");
        Assert.AreEqual(second, _snapshots.GetById(retry)!.RunId);
        Assert.IsNull(runs.GetAllRuns().SingleOrDefault(r => r.Id == first), "abandoned original run is collected");

        new RetentionService(_conn, new RetentionPolicy { KeepCompleteGenerations = 1 }).Execute();
        Assert.IsNull(_snapshots.GetById(retry), "unprotected retry expires only when its actual publishing run ages out");
        Assert.AreEqual(newer, runs.GetLastCompleteRun()!.Id);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void LegacyRetry_AbandonedOrNullRunPointer_IsConservativelyProtected(bool removeRun)
    {
        var runs = new IndexRunStore(_conn);
        var abandoned = runs.BeginRun("full", _now, "legacy", IndexProfiles.Deep, (long)IndexFeature.Deep);
        var repo = _snapshots.EnsureRepository("https://github.com/org/legacy", _now);
        var retry = Snapshot(repo, abandoned, "legacy");
        var project = ProjectRow(retry, "legacy");
        SymbolWithBlob(project, "legacy");
        runs.AbandonRun(abandoned, _now + 1);
        if (removeRun) runs.DeleteRun(abandoned);
        CompleteRun(30);

        new RetentionService(_conn, Policy()).Execute();
        Assert.IsNotNull(_snapshots.GetById(retry), "an old broken ownership pointer cannot justify data deletion");
        Assert.AreEqual(1L, ProjectCount(retry));
    }

    [TestMethod]
    public void NextBatch_RevalidatesBranchPointerAndPendingRetry()
    {
        var retention = new RetentionService(_conn, Policy());
        var plan = retention.Plan();
        Assert.AreEqual(2, plan.SnapshotsDeleted);
        retention.ExecuteBatch();

        // Between batches an ensure re-selects the remaining formerly-orphaned provider.
        var repo = _snapshots.GetById(_providerOrphan)!.RepositoryId;
        var branch = _snapshots.EnsureBranch(repo, "restored", false, _now);
        _snapshots.SetBranchPointer(branch, _providerOrphan, _now);
        var report = retention.Execute();
        Assert.IsFalse(report.MoreRemaining);
        Assert.IsNotNull(_snapshots.GetById(_providerOrphan));
        Assert.AreEqual(1L, ProjectCount(_providerOrphan));
    }

    [TestMethod]
    public void PendingRetryAndItsProvider_AreNeverEligible()
    {
        _snapshots.MarkStatus(_consumerOld, SnapshotStatus.Pending);
        new RetentionService(_conn, Policy()).Execute();
        Assert.IsNotNull(_snapshots.GetById(_consumerOld));
        Assert.IsNotNull(_snapshots.GetById(_providerOrphan), "pending consumers protect their provider closure");
    }

    [TestMethod]
    public void MultiProjectGc_WithdrawsPublicationBeforeYield_AndRetryStopsFurtherCollection()
    {
        ProjectRow(_consumerOld, "second-project");
        var retention = new RetentionService(_conn, Policy());
        var batch = retention.ExecuteBatch();
        Assert.AreEqual(1, batch.SnapshotProjectVersionsDeleted);
        var collecting = _snapshots.GetById(_consumerOld)!;
        Assert.AreEqual(SnapshotStatus.Failed, collecting.Status, "partially collected data is no longer publishable");
        Assert.IsNull(collecting.RunId, "tombstone does not inherit keep-window protection");
        Assert.IsNull(collecting.PublishedAt);
        Assert.IsFalse(_snapshots.IsReselectable(_consumerOld), "an ensure must rebuild, not resurrect incomplete data");

        var runs = new IndexRunStore(_conn);
        var retry = runs.BeginRun("full", _now + 100);
        _snapshots.RestageForRun(_consumerOld, retry);
        retention.Execute();
        Assert.AreEqual(1L, ProjectCount(_consumerOld), "pending retry ownership stops subsequent GC");
    }

    [TestMethod]
    public void MultiProjectGc_ContinuesAcrossBatchesWithoutResurrectingQuotaVictim()
    {
        ProjectRow(_consumerOld, "second-project");
        var retention = new RetentionService(_conn, Policy());
        var total = retention.Execute();
        Assert.IsFalse(total.MoreRemaining);
        Assert.AreEqual(3, total.SnapshotProjectVersionsDeleted);
        Assert.AreEqual(2, total.SnapshotsDeleted);
        Assert.IsNull(_snapshots.GetById(_consumerOld));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ProviderCollectedFirst_WithdrawsEveryAffectedConsumerBeforeYield(bool cycle)
    {
        new RetentionService(_conn, Policy()).Execute();
        var repo = _snapshots.EnsureRepository("https://github.com/org/provider-first", _now);
        var oldRun = CompleteRun(40);
        var provider = Snapshot(repo, oldRun, "provider-first", isProvider: true);
        var providerProject = ProjectRow(provider, "provider-first");
        SymbolWithBlob(providerProject, "provider-first");
        var consumer = Snapshot(repo, oldRun, "consumer-second");
        var consumerProject = ProjectRow(consumer, "consumer-second");
        var consumerFile = SymbolWithBlob(consumerProject, "consumer-second");
        var downstream = Snapshot(repo, oldRun, "downstream-third");
        var downstreamProject = ProjectRow(downstream, "downstream-third");
        SymbolWithBlob(downstreamProject, "downstream-third");
        Dep(consumer, consumerProject, provider, providerProject, repo);
        Dep(downstream, downstreamProject, consumer, consumerProject, repo);
        if (cycle) Dep(provider, providerProject, downstream, downstreamProject, repo);
        CompleteRun(41);
        using (var occurrence = _conn.CreateCommand())
        {
            occurrence.CommandText = """
                INSERT INTO occurrences (in_project_id, target_symbol_id, file_version_id, line, col, kind, flags)
                SELECT @consumer, id, @file, 1, 1, 0, 0 FROM symbols WHERE project_id = @provider;
                """;
            occurrence.Parameters.AddWithValue("@consumer", consumerProject);
            occurrence.Parameters.AddWithValue("@file", consumerFile);
            occurrence.Parameters.AddWithValue("@provider", providerProject);
            occurrence.ExecuteNonQuery();
        }

        var retention = new RetentionService(_conn, Policy());
        // The earlier fixture's formerly-servable consumer may expire first. Stop at the provider's batch.
        for (var i = 0; _snapshots.GetById(provider) != null && i < 20; i++)
            Assert.IsNull(retention.ExecuteBatch().StopReason);
        Assert.IsNull(_snapshots.GetById(provider));
        Assert.AreEqual(0L, ScalarLong($"SELECT COUNT(*) FROM occurrences WHERE in_project_id = {consumerProject};"),
            "the provider-symbol cascade has removed the consumer's occurrence");
        foreach (var affected in new[] { consumer, downstream })
        {
            Assert.IsNotNull(_snapshots.GetById(affected), "the consumer still has data when the writer yields");
            Assert.AreEqual(SnapshotStatus.Failed, _snapshots.GetById(affected)!.Status);
            Assert.IsNull(_snapshots.GetById(affected)!.PublishedAt);
            Assert.IsFalse(_snapshots.IsReselectable(affected), "lost edges cannot let damaged data be reselected");
        }
        Assert.IsFalse(retention.Execute().MoreRemaining, "cycle-safe withdrawal still converges");
    }

    [TestMethod]
    public void RetainedProvider_KeepsItsLedgerOwnership_ThenExpiresWithItsLastConsumer()
    {
        new RetentionService(_conn, Policy()).Execute();
        var repo = _snapshots.EnsureRepository("https://github.com/org/ledger", _now);
        var providerRun = CompleteRun(40);
        var provider = Snapshot(repo, providerRun, "ledger-provider", isProvider: true);
        var providerProject = ProjectRow(provider, "ledger-provider");
        var consumerRun = CompleteRun(41);
        var consumer = Snapshot(repo, consumerRun, "ledger-consumer");
        var consumerProject = ProjectRow(consumer, "ledger-consumer");
        Dep(consumer, consumerProject, provider, providerProject, repo);
        CompleteRun(42);
        var runs = new IndexRunStore(_conn);

        var report = new RetentionService(_conn, new RetentionPolicy { KeepCompleteGenerations = 2 }).Execute();
        Assert.IsFalse(report.MoreRemaining);
        Assert.AreEqual(providerRun, _snapshots.GetById(provider)!.RunId, "GC never manufactures unknown ownership");
        Assert.IsNotNull(runs.GetById(providerRun), "retained dependency ownership keeps the expired ledger row");
        Assert.IsTrue(report.Protected.Any(g => g.Id == providerRun));

        Assert.IsFalse(new RetentionService(_conn, new RetentionPolicy { KeepCompleteGenerations = 1 }).Execute().MoreRemaining);
        Assert.IsNull(_snapshots.GetById(consumer));
        Assert.IsNull(_snapshots.GetById(provider), "healthy provider expires instead of becoming permanently protected");
        Assert.IsNull(runs.GetById(providerRun));
        Assert.IsNull(runs.GetById(consumerRun));
    }

    [TestMethod]
    public void DeletionBatch_CarriesNoTailWork_SoASlowTailCannotRollItBack()
    {
        var retention = new RetentionService(_conn, Policy());
        var plan = retention.CreatePlan();
        var first = retention.ExecuteBatch(plan);
        Assert.IsTrue(first.SnapshotProjectVersionsDeleted > 0);
        Assert.AreEqual(0, first.ApiSnapshotsDeleted);
        Assert.AreEqual(0, first.FileVersionsDeleted);
        Assert.AreEqual(0, first.Deleted.Count);
    }

    [TestMethod]
    public void Batches_MakeMonotonicProgress_MatchUnboundedPass_AndNeverDeleteProtected()
    {
        var retention = new RetentionService(_conn, Policy());
        var plan = retention.CreatePlan();
        var total = new RetentionReport { DryRun = false };
        var batches = 0;
        long lastSnapshots = ScalarLong("SELECT COUNT(*) FROM snapshots;");
        do
        {
            var batch = retention.ExecuteBatch(plan);
            Assert.IsNull(batch.StopReason);
            total = RetentionService.Combine(total, batch);
            var snapshots = ScalarLong("SELECT COUNT(*) FROM snapshots;");
            Assert.IsTrue(snapshots <= lastSnapshots, "a batch never un-deletes or re-adds");
            lastSnapshots = snapshots;
            Assert.IsTrue(++batches < 100);
        } while (total.MoreRemaining);

        Assert.AreEqual(2, total.SnapshotsDeleted);
        Assert.IsNull(_snapshots.GetById(_consumerOld));
        Assert.IsNull(_snapshots.GetById(_providerOrphan));
        Assert.IsNotNull(_snapshots.GetById(_consumerNew));
        Assert.IsNotNull(_snapshots.GetById(_providerShared));
        Assert.IsNotNull(_snapshots.GetById(_branchPointed));
        Assert.AreEqual(1L, ProjectCount(_consumerNew));
    }

    [TestMethod]
    public async Task LargeProject_ResumesAfterWriterContention_AndReleasesBetweenChunks()
    {
        var project = ScalarLong($"SELECT id FROM projects WHERE snapshot_id = {_consumerOld};");
        Exec($"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 50000)
            INSERT INTO occurrences (in_project_id, target_symbol_id, file_version_id, line, col, kind, flags, last_indexed_at)
            SELECT {project}, (SELECT id FROM symbols WHERE project_id = {project} LIMIT 1),
                   {_coBlob}, i, 1, 0, 0, {_now} FROM n;
            """);
        using var other = new SqliteConnection($"Data Source={_dbPath};Pooling=False");
        other.Open();
        using var writer = other.CreateCommand();
        writer.CommandText = "BEGIN IMMEDIATE;";
        writer.ExecuteNonQuery();
        using var reader = _db.OpenReadConnection();
        var plan = new RetentionService(reader, Policy()).CreatePlan();
        Assert.AreEqual(2, plan.RemainingSnapshots);
        var store = new RetentionService(_conn, Policy());
        var release = Task.Run(async () =>
        {
            await Task.Delay(200);
            writer.CommandText = "COMMIT;";
            writer.ExecuteNonQuery();
        });
        var total = new RetentionReport { DryRun = false };
        while (plan.RemainingSnapshots > 0)
        {
            var batch = store.ExecuteBatch(plan);
            await release;
            Assert.IsNull(batch.StopReason);
            Assert.IsTrue(batch.RowsDeleted > 0);
            Assert.IsTrue(batch.ProjectChunkRowsDeleted <= 512);
            Assert.IsTrue(batch.MaxBatchWriterHoldMs < 3000, $"hold: {batch.MaxBatchWriterHoldMs} ms");
            total = RetentionService.Combine(total, batch);
            writer.CommandText = "BEGIN IMMEDIATE; COMMIT;";
            writer.ExecuteNonQuery();
            Assert.IsTrue(total.Batches < 200);
        }
        Assert.IsTrue(total.Batches >= 98);
        Assert.AreEqual(2, total.SnapshotsDeleted);
        Assert.IsTrue(total.ReclaimedBytes > 0);
    }

    [TestMethod]
    public void ChunkedProjectDelete_MatchesUnboundedCascade_AndNeverExceedsChunkPerBatch()
    {
        var coProj = ScalarLong($"SELECT id FROM projects WHERE snapshot_id = {_consumerOld};");
        var fv = _coBlob;
        Exec($"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 40)
            INSERT INTO symbols (project_id, symbol_key, fully_qualified_name, display_name, kind, accessibility,
                                 file_version_id, line_start, line_end, last_indexed_at)
            SELECT {coProj}, 'global::co.X' || i, 'global::co.X' || i, 'X' || i, 0, 0, {fv}, 1, 2, {_now} FROM n;
            """);
        Exec($"""
            INSERT INTO occurrences (in_project_id, target_symbol_id, source_symbol_id, file_version_id, line, col, kind, flags, last_indexed_at)
            SELECT {coProj}, s.id, CASE WHEN s.id % 2 = 0 THEN s.id END, {fv}, s.id, 1, 0, 0, {_now}
            FROM symbols s WHERE s.project_id = {coProj};
            """);
        var retainedOccurrences = ScalarLong("SELECT COUNT(*) FROM occurrences;") - ScalarLong($"SELECT COUNT(*) FROM occurrences WHERE in_project_id = {coProj};");
        var retainedSymbols = ScalarLong($"SELECT COUNT(*) FROM symbols WHERE project_id IN (SELECT id FROM projects WHERE snapshot_id IN ({_consumerNew}, {_providerShared}, {_branchPointed}));");
        Assert.IsTrue(ScalarLong($"SELECT COUNT(*) FROM occurrences WHERE in_project_id = {coProj};") >= 41);

        const int chunk = 7;
        var retention = new RetentionService(_conn, Policy()) { ProjectChunkRowLimit = chunk };
        var plan = retention.CreatePlan();
        var total = new RetentionReport { DryRun = false };
        var batches = 0;
        do
        {
            long rowsBefore = ScalarLong("SELECT (SELECT COUNT(*) FROM occurrences) + (SELECT COUNT(*) FROM symbols);");
            var batch = retention.ExecuteBatch(plan);
            long rowsAfter = ScalarLong("SELECT (SELECT COUNT(*) FROM occurrences) + (SELECT COUNT(*) FROM symbols);");
            Assert.IsNull(batch.StopReason);
            Assert.IsTrue(batch.ProjectChunkRowsDeleted <= chunk, $"batch deleted {batch.ProjectChunkRowsDeleted} chunk rows");
            Assert.IsTrue(rowsBefore - rowsAfter <= chunk, $"batch removed {rowsBefore - rowsAfter} symbol/occurrence rows");
            total = RetentionService.Combine(total, batch);
            Assert.IsTrue(++batches < 500);
        } while (total.MoreRemaining);

        Assert.IsTrue(batches > 5, "the project needed several bounded transactions");
        Assert.AreEqual(2, total.SnapshotsDeleted);
        Assert.AreEqual(0L, ScalarLong($"SELECT COUNT(*) FROM occurrences WHERE in_project_id = {coProj};"));
        Assert.AreEqual(0L, ScalarLong($"SELECT COUNT(*) FROM symbols WHERE project_id = {coProj};"));
        Assert.AreEqual(0L, ScalarLong($"SELECT COUNT(*) FROM files WHERE project_id = {coProj};"));
        Assert.AreEqual(0, ProjectCount(_consumerOld));
        Assert.AreEqual(retainedOccurrences, ScalarLong("SELECT COUNT(*) FROM occurrences;"));
        Assert.AreEqual(retainedSymbols, ScalarLong("SELECT COUNT(*) FROM symbols;"));
        Assert.IsNotNull(_snapshots.GetById(_consumerNew));
        Assert.IsNotNull(_snapshots.GetById(_providerShared));
    }

    [TestMethod]
    public void ChunkedProjectDelete_StopsMidProject_WhenTheProjectBecomesProtected_ThenLeavesTheRest()
    {
        var coProj = ScalarLong($"SELECT id FROM projects WHERE snapshot_id = {_consumerOld};");
        Exec($"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 30)
            INSERT INTO symbols (project_id, symbol_key, fully_qualified_name, display_name, kind, accessibility,
                                 file_version_id, line_start, line_end, last_indexed_at)
            SELECT {coProj}, 'global::co.Y' || i, 'global::co.Y' || i, 'Y' || i, 0, 0, {_coBlob}, 1, 2, {_now} FROM n;
            """);
        var retention = new RetentionService(_conn, Policy()) { ProjectChunkRowLimit = 4 };
        var plan = retention.CreatePlan();
        var first = retention.ExecuteBatch(plan);
        Assert.IsTrue(first.MoreRemaining);
        Assert.AreEqual(0, first.SnapshotsDeleted, "a partly deleted project does not complete its snapshot");

        // The snapshot becomes branch-pointed before the next chunk: the re-verification stops the deletion.
        var branch = _snapshots.EnsureBranch(_snapshots.GetById(_consumerOld)!.RepositoryId, "late", false, _now);
        _snapshots.SetBranchPointer(branch, _consumerOld, _now);
        var rest = retention.ExecuteBatch(plan);
        Assert.AreEqual(0, rest.ProjectChunkRowsDeleted);
        Assert.IsNotNull(_snapshots.GetById(_consumerOld));
    }

    [TestMethod]
    public void ProjectOrSnapshotDeletedInBatch_IsFalseForChunkOnlyBatches_TrueWhenAProjectRowGoes()
    {
        var coProj = ScalarLong($"SELECT id FROM projects WHERE snapshot_id = {_consumerOld};");
        Exec($"""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 30)
            INSERT INTO symbols (project_id, symbol_key, fully_qualified_name, display_name, kind, accessibility,
                                 file_version_id, line_start, line_end, last_indexed_at)
            SELECT {coProj}, 'global::co.Z' || i, 'global::co.Z' || i, 'Z' || i, 0, 0, {_coBlob}, 1, 2, {_now} FROM n;
            """);
        var retention = new RetentionService(_conn, Policy()) { ProjectChunkRowLimit = 4 };
        var plan = retention.CreatePlan();
        var sawChunkOnly = false;
        var sawDeletion = false;
        var guard = 0;
        RetentionReport batch;
        do
        {
            var deleted = false;
            batch = retention.ExecuteBatch(plan, beforeCommit: () => deleted = retention.ProjectOrSnapshotDeletedInBatch);
            if (batch.ProjectChunkRowsDeleted > 0 && batch.SnapshotProjectVersionsDeleted == 0 && batch.SnapshotsDeleted == 0)
            {
                Assert.IsFalse(deleted, "a chunk of rows alone is not a project/snapshot deletion");
                sawChunkOnly = true;
            }
            if (batch.SnapshotProjectVersionsDeleted > 0 || batch.SnapshotsDeleted > 0)
            {
                Assert.IsTrue(deleted);
                sawDeletion = true;
            }
        } while (batch.MoreRemaining && ++guard < 500);
        Assert.IsTrue(sawChunkOnly);
        Assert.IsTrue(sawDeletion);
    }

    private void Exec(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // === seeding helpers =========================================================================

    private long CompleteRun(long ord)
    {
        var runStore = new IndexRunStore(_conn);
        var id = runStore.BeginRun("full", _now + ord,
            IndexProfileDescriptor.Full.ConfigurationHash, IndexProfiles.Deep, (long)IndexFeature.Deep);
        runStore.MarkComplete(id, _now + ord, 1);
        return id;
    }

    private long Snapshot(long repoId, long runId, string commit, bool isProvider = false)
    {
        var identity = new SnapshotIdentity
        {
            RepositoryRemoteUrl = $"repo-{repoId}",
            CommitSha = commit,
            SchemaVersion = IndexDatabase.SnapshotSchemaVersion,
            AnalyzerVersion = "test-analyzer",
            ToolchainFingerprint = "test-toolchain"
        };
        var (id, _, _) = _snapshots.BeginPending(identity, repoId, null, runId, _now, isProvider: isProvider);
        _snapshots.MarkComplete(id, _now);
        return id;
    }

    private long ProjectRow(long snapshotId, string tag)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO projects (canonical_id, git_remote_url, repo_relative_path, last_indexed_at, snapshot_id)
            VALUES (@c, @g, @p, @now, @snap) RETURNING id;
            """;
        cmd.Parameters.AddWithValue("@c", $"proj_{tag}_{snapshotId}");
        cmd.Parameters.AddWithValue("@g", "https://github.com/org/x");
        cmd.Parameters.AddWithValue("@p", $"src/{tag}/{tag}.csproj");
        cmd.Parameters.AddWithValue("@now", _now);
        cmd.Parameters.AddWithValue("@snap", snapshotId);
        return (long)cmd.ExecuteScalar()!;
    }

    private long SymbolWithBlob(long projectId, string tag)
    {
        long fileId;
        using (var f = _conn.CreateCommand())
        {
            f.CommandText = "INSERT INTO files (project_id, repo_relative_path) VALUES (@p, @path) RETURNING id;";
            f.Parameters.AddWithValue("@p", projectId);
            f.Parameters.AddWithValue("@path", $"src/{tag}/{tag}.cs");
            fileId = (long)f.ExecuteScalar()!;
        }

        long fvId;
        using (var fv = _conn.CreateCommand())
        {
            fv.CommandText =
                "INSERT INTO file_versions (file_id, content_hash, last_indexed_at) VALUES (@f, @h, @now) RETURNING id;";
            fv.Parameters.AddWithValue("@f", fileId);
            fv.Parameters.AddWithValue("@h", NewHash(projectId));
            fv.Parameters.AddWithValue("@now", _now);
            fvId = (long)fv.ExecuteScalar()!;
        }

        using var s = _conn.CreateCommand();
        s.CommandText = """
            INSERT INTO symbols
                (project_id, symbol_key, fully_qualified_name, display_name, kind, accessibility,
                 file_version_id, line_start, line_end, last_indexed_at)
            VALUES (@p, @key, @fqn, @name, 0, 0, @fv, 1, 10, @now);
            """;
        s.Parameters.AddWithValue("@p", projectId);
        s.Parameters.AddWithValue("@key", $"global::{tag}.T:{projectId}");
        s.Parameters.AddWithValue("@fqn", $"global::{tag}.T");
        s.Parameters.AddWithValue("@name", $"{tag}T");
        s.Parameters.AddWithValue("@fv", fvId);
        s.Parameters.AddWithValue("@now", _now);
        s.ExecuteNonQuery();
        return fvId;
    }

    private void Dep(long consumerSnap, long consumerProj, long providerSnap, long providerProj, long providerRepo)
    {
        new SnapshotDependencyStore(_conn).Insert(new SnapshotDependencyEdge
        {
            ConsumerSnapshotId = consumerSnap,
            ConsumerProjectId = consumerProj,
            ProviderSnapshotId = providerSnap,
            ProviderProjectId = providerProj,
            ProviderRepositoryId = providerRepo,
            ProviderCommitSha = "deadbeef",
            ReferenceKind = "call",
            CreatedAt = _now
        });
    }

    private static byte[] NewHash(long seed)
    {
        var bytes = new byte[32];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)((seed + i) & 0xFF);
        return bytes;
    }

    private long ProjectCount(long snapshotId) =>
        ScalarLong($"SELECT COUNT(*) FROM projects WHERE snapshot_id = {snapshotId};");

    private long BlobCount(long fileVersionId) =>
        ScalarLong($"SELECT COUNT(*) FROM file_versions WHERE id = {fileVersionId};");

    private long ScalarLong(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }
}

using Microsoft.Data.Sqlite;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Sextant.Core;
using Sextant.Indexer;
using Sextant.Store;

namespace Sextant.Indexer.Tests;

/// <summary>
/// Issue #119 — the orchestrator records the worker-computed coverage INSIDE the publish transaction, and
/// never backfills or rewrites it when an already-published snapshot is re-selected (immutability).
/// Drives the real <see cref="IndexOrchestrator"/> over an in-memory Roslyn solution with an explicit
/// <see cref="SnapshotContext"/>, so no git checkout or MSBuild is needed.
/// </summary>
[TestClass]
public class OrchestratorCoverageTests
{
    private string _root = null!;
    private string _dbPath = null!;
    private IndexDatabase _db = null!;

    [TestInitialize]
    public void Init()
    {
        _root = Path.Combine(Path.GetTempPath(), $"sextant_orchcov_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "index.db");
        _db = new IndexDatabase(_dbPath);
        _db.RunMigrations();
    }

    [TestCleanup]
    public void Cleanup()
    {
        SqliteTestDatabase.Delete(_dbPath, _db);
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private static readonly SnapshotCoverage PartialCoverage = new()
    {
        Verdict = SnapshotCoverageVerdict.Partial,
        Reasons = ["1 of 2 discovered solution(s) were not selected"],
        SolutionsDiscovered = 2,
        SolutionsNotSelected = 1
    };

    private static SnapshotContext Context(string commit, SnapshotCoverage? coverage) => new()
    {
        RepositoryRemoteUrl = "https://github.com/org/orchcov",
        CommitSha = commit,
        BranchName = "main",
        Coverage = coverage
    };

    [TestMethod]
    public async Task Publish_RecordsCoverage_AndReuseNeverRewritesIt()
    {
        var solution = BuildSolution();
        var orchestrator = new IndexOrchestrator(_db, useDocumentExtractor: true);

        await orchestrator.IndexSolutionAsync(solution, snapshotContext: Context("c1", PartialCoverage));

        var conn = _db.GetConnection();
        var snapshots = new SnapshotStore(conn);
        var selected = snapshots.GetSelectedSnapshotId();
        Assert.IsNotNull(selected, "the full index published and selected a snapshot");
        var recorded = new SnapshotCoverageStore(conn).Get(selected.Value);
        Assert.IsNotNull(recorded, "coverage is recorded with the publish");
        Assert.AreEqual(SnapshotCoverageVerdict.Partial, recorded.Verdict);
        Assert.AreEqual(1, recorded.SolutionsNotSelected);

        // Same identity again, now claiming complete coverage: the immutable snapshot is re-selected and its
        // recorded verdict stays authoritative (no backfill, no rewrite).
        await orchestrator.IndexSolutionAsync(BuildSolution(),
            snapshotContext: Context("c1", new SnapshotCoverage { Verdict = SnapshotCoverageVerdict.Complete }));

        Assert.AreEqual(selected, snapshots.GetSelectedSnapshotId(), "the same immutable snapshot is re-selected");
        Assert.AreEqual(SnapshotCoverageVerdict.Partial, new SnapshotCoverageStore(conn).Get(selected.Value)!.Verdict);
    }

    [TestMethod]
    [DataRow(SnapshotStatus.Pending)]
    [DataRow(SnapshotStatus.Failed)]
    [DataRow(SnapshotStatus.Partial)]
    public async Task RebuildExistingIdentity_RebindsOwnership_WhileReselectionDoesNot(string retryStatus)
    {
        var orchestrator = new IndexOrchestrator(_db, useDocumentExtractor: true);
        await orchestrator.IndexSolutionAsync(BuildSolution(), snapshotContext: Context("retry", null));
        var conn = _db.GetConnection();
        var snapshots = new SnapshotStore(conn);
        var id = snapshots.GetSelectedSnapshotId()!.Value;
        var firstRun = snapshots.GetById(id)!.RunId!.Value;
        // Shape a committed first attempt that failed after staging this identity.
        snapshots.MarkStatus(id, retryStatus);
        using (var failed = conn.CreateCommand())
        {
            failed.CommandText = "UPDATE index_runs SET status = 'abandoned' WHERE id = @id;";
            failed.Parameters.AddWithValue("@id", firstRun);
            failed.ExecuteNonQuery();
        }
        await orchestrator.IndexSolutionAsync(BuildSolution(), snapshotContext: Context("retry", null));
        var publishedRun = snapshots.GetById(id)!.RunId;
        Assert.AreNotEqual(firstRun, publishedRun);
        Assert.AreEqual(new IndexRunStore(conn).GetLastCompleteRun()!.Id, publishedRun);
        Assert.AreEqual(SnapshotStatus.Complete, snapshots.GetById(id)!.Status);

        await orchestrator.IndexSolutionAsync(BuildSolution(), snapshotContext: Context("retry", null));
        Assert.AreEqual(publishedRun, snapshots.GetById(id)!.RunId, "immutable re-selection never rebinds ownership");
    }

    [TestMethod]
    public async Task Publish_WithoutComputedCoverage_RecordsNothing()
    {
        await new IndexOrchestrator(_db, useDocumentExtractor: true)
            .IndexSolutionAsync(BuildSolution(), snapshotContext: Context("c2", coverage: null));

        var conn = _db.GetConnection();
        var selected = new SnapshotStore(conn).GetSelectedSnapshotId();
        Assert.IsNotNull(selected);
        Assert.IsNull(new SnapshotCoverageStore(conn).Get(selected.Value),
            "a local (CLI/daemon) index computes no coverage, so none is recorded");
    }

    private sealed class AutocommitProbe(SqliteConnection connection) : IProgress<IndexingProgress>
    {
        public List<string> OpenDuring { get; } = [];
        public List<string> Seen { get; } = [];

        public void Report(IndexingProgress value)
        {
            Seen.Add(value.Phase);
            // Reported synchronously on the indexing thread, right before the project is compiled and extracted
            // (symbol phase) or before the consumer's batch begins (occurrence phase). No transaction may be open.
            if (value.Phase is IndexPhaseNames.ExtractingSymbols or IndexPhaseNames.ExtractingOccurrences
                && SQLitePCL.raw.sqlite3_get_autocommit(connection.Handle) == 0)
                OpenDuring.Add(value.Phase);
        }
    }

    [TestMethod]
    public async Task NoWriteTransactionIsOpen_WhileAProjectIsCompiledOrExtracted()
    {
        var probe = new AutocommitProbe(_db.GetConnection());
        var orchestrator = new IndexOrchestrator(_db, useDocumentExtractor: true);

        await orchestrator.IndexSolutionAsync(BuildSolution(), progress: probe, snapshotContext: Context("nolock", null));

        CollectionAssert.Contains(probe.Seen, IndexPhaseNames.ExtractingSymbols);
        CollectionAssert.Contains(probe.Seen, IndexPhaseNames.ExtractingOccurrences);
        Assert.AreEqual(0, probe.OpenDuring.Count,
            "a write transaction was open at: " + string.Join(", ", probe.OpenDuring));
        Assert.IsNotNull(_db.GetConnection());
    }

    [TestMethod]
    public async Task ReuseRequiresMatchingImportsSynthesizedTextAndHealthyEvaluation()
    {
        var solution = BuildSolution();
        var project = solution.Projects.Single();
        var path = project.FilePath!;
        var props = Path.Combine(Path.GetDirectoryName(path)!, "common.props");
        File.WriteAllText(path, """<Project><Import Project="common.props" /></Project>""");
        File.WriteAllText(props, "<Project />");
        var synthesized = DocumentId.CreateNewId(project.Id);
        solution = solution.AddDocument(synthesized, "Widget.g.cs", SourceText.From("class Generated {}"),
            filePath: Path.ChangeExtension(path, ".g.cs"));
        var orchestrator = new IndexOrchestrator(_db, useDocumentExtractor: true);
        var snapshots = new SnapshotStore(_db.GetConnection());
        async Task Check(string commit, int expected, bool degraded = false)
        {
            var context = Context(commit, PartialCoverage) with
            {
                IncompleteProjects = degraded ? new HashSet<string> { path } : null
            };
            await orchestrator.IndexSolutionAsync(solution, snapshotContext: context);
            var id = snapshots.GetSelectedSnapshotId()!.Value;
            Assert.AreEqual(expected, new SnapshotCoverageStore(_db.GetConnection()).Get(id)!.ProjectsReused, commit);
        }
        await Check("a", 0);
        await Check("b", 1);
        File.WriteAllText(props, "<Project><PropertyGroup /></Project>");
        await Check("c", 0);
        solution = solution.WithDocumentText(synthesized, SourceText.From("class NewGenerated {}"));
        await Check("d", 0);
        await Check("e", 0, degraded: true);
        await Check("f", 0);
        await Check("g", 1);
        File.Delete(props);
        await Check("h", 0);
        await Check("i", 0);
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task AllSharedSnapshotCanBeReselectedAndTheSwitchForcesFreshRows()
    {
        const string key = "SEXTANT_SERVICE_PROJECT_REUSE";
        var previous = Environment.GetEnvironmentVariable(key);
        try
        {
            Environment.SetEnvironmentVariable(key, "1");
            var solution = BuildSolution();
            var orchestrator = new IndexOrchestrator(_db, useDocumentExtractor: true);
            var snapshots = new SnapshotStore(_db.GetConnection());
            var coverage = new SnapshotCoverageStore(_db.GetConnection());
            async Task<long> Index(string commit)
            {
                await orchestrator.IndexSolutionAsync(solution, snapshotContext: Context(commit, PartialCoverage));
                return snapshots.GetSelectedSnapshotId()!.Value;
            }
            var first = await Index("first");
            var next = await Index("next");
            Assert.AreEqual(1, coverage.Get(next)!.ProjectsReused);
            Assert.AreEqual(coverage.Get(first)!.Binding?.NamesExamined, coverage.Get(next)!.Binding?.NamesExamined);
            Environment.SetEnvironmentVariable(key, "0");
            var disabled = await Index("disabled");
            Assert.AreEqual(0, coverage.Get(disabled)!.ProjectsReused);
            Assert.AreEqual(1, coverage.Get(disabled)!.ProjectsIndexed);
            Assert.IsTrue(snapshots.IsReselectable(next));
        }
        finally
        {
            Environment.SetEnvironmentVariable(key, previous);
        }
    }

    private Solution BuildSolution()
    {
        var projectDir = Path.Combine(_root, "src", "App");
        Directory.CreateDirectory(projectDir);
        var projectPath = Path.Combine(projectDir, "App.csproj");
        var sourcePath = Path.Combine(projectDir, "Widget.cs");
        const string source = "namespace App { public class Widget { public int Size() => 1; } }";
        File.WriteAllText(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.WriteAllText(sourcePath, source);

        var workspace = new AdhocWorkspace();
        var projectId = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(projectId, VersionStamp.Default, "App", "App", LanguageNames.CSharp,
                filePath: projectPath,
                metadataReferences: [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]))
            .AddDocument(DocumentId.CreateNewId(projectId), "Widget.cs", SourceText.From(source), filePath: sourcePath);
        return solution;
    }
}

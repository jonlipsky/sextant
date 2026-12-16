using System.Diagnostics;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Data.Sqlite;
using Sextant.Core;
using Sextant.Indexer;
using Sextant.Store;
using static Sextant.Service.Tests.CallerAssertionHttpTests;

namespace Sextant.Service.Tests;

[TestClass]
public class ProjectReuseTests
{
    private const string Repo = "https://github.com/acme/reuse";
    private readonly string _root = Directory.CreateTempSubdirectory("sextant-reuse-").FullName;
    private const int Count = 188;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChangedCommitMatchesCleanIndexBeforeAndAfterRetention(bool changeLibrary)
    {
        IndexDatabase shared = null!;
        long added = 0;
        await using var incremental = await StartAsync(db =>
        {
            shared = db;
            var parent = Index(db, "A", false, false);
            var connection = db.GetConnection();
            var first = Rows(connection);
            var child = Index(db, "B", changeLibrary, !changeLibrary);
            added = Rows(connection) - first;
            var coverage = new SnapshotCoverageStore(connection).Get(child)!;
            var changed = changeLibrary ? 3 : 1;
            Assert.AreEqual(Count - changed, coverage.ProjectsReused);
            Assert.AreEqual(changed, coverage.ProjectsIndexed);
            Assert.AreEqual(Count - changed, Scalar(connection,
                $"SELECT COUNT(*) FROM snapshot_project_inputs WHERE snapshot_id={child} AND reused_from_snapshot_id={parent}"));
            Assert.IsTrue(Scalar(connection, "SELECT COUNT(*) FROM api_surface_snapshots WHERE git_commit='B'") > 0);
        });
        await using var clean = await StartAsync(db =>
        {
            var before = Rows(db.GetConnection());
            Index(db, "B", changeLibrary, !changeLibrary);
            var full = Rows(db.GetConnection()) - before;
            Console.WriteLine($"B added {added} rows vs {full} for a clean B");
            if (!changeLibrary) Assert.IsTrue(added * 20 <= full);
        });
        Assert.AreEqual(ApiRows(clean), ApiRows(incremental));
        var expected = await Answers(clean);
        CollectionAssert.AreEqual(expected, await Answers(incremental));
        var retention = new RetentionService(shared.GetConnection(), new RetentionPolicy { KeepCompleteGenerations = 0 });
        Assert.AreEqual(changeLibrary ? 3 : 1, retention.Plan().SnapshotProjectVersionsDeleted);
        var report = retention.Execute();
        Assert.AreEqual(1, report.SnapshotsDeleted);
        Assert.AreEqual(Count, Scalar(shared.GetConnection(), "SELECT COUNT(*) FROM projects WHERE assembly_name LIKE 'Reuse%'"));
        Assert.AreEqual(ApiRows(clean), ApiRows(incremental));
        CollectionAssert.AreEqual(expected, await Answers(incremental));
    }

    [TestMethod]
    public async Task PartialParentReusesHealthyProjectsAndPreservesAnswersAfterRetention()
    {
        IndexDatabase shared = null!;
        long parent = 0;
        await using var incremental = await StartAsync(db =>
        {
            shared = db;
            var connection = db.GetConnection();
            var snapshots = new SnapshotStore(connection);
            var coverage = new SnapshotCoverageStore(connection);
            parent = Index(db, "A", false, false, brokenProject: true);
            Assert.AreEqual(SnapshotCoverageVerdict.Partial, coverage.Get(parent)!.Verdict);
            // Binding failures affect coverage independently of the stored lifecycle status.
            snapshots.MarkStatus(parent, SnapshotStatus.Partial);
            Assert.AreEqual(0L, Scalar(connection, $"""
                SELECT COUNT(*) FROM snapshot_project_inputs i JOIN projects p ON p.id = i.project_id
                WHERE i.snapshot_id = {parent} AND p.assembly_name = 'Reuse3'
                """));

            var child = Index(db, "B", false, false, brokenProject: true);
            var summary = coverage.Get(child)!;
            Assert.AreEqual(3, summary.ProjectsReused);
            Assert.AreEqual(1, summary.ProjectsIndexed);
            Assert.AreEqual(2L, Scalar(connection, $"""
                SELECT COUNT(DISTINCT p.id) FROM snapshot_projects sp JOIN projects p ON p.id = sp.project_id
                WHERE sp.snapshot_id IN ({parent}, {child}) AND p.assembly_name = 'Reuse3'
                """));
        });
        await using var clean = await StartAsync(db => Index(db, "B", false, false, brokenProject: true));
        var expected = await Answers(clean);
        CollectionAssert.AreEqual(expected, await Answers(incremental));

        var connection = shared.GetConnection();
        var retention = new RetentionService(connection, new RetentionPolicy { KeepCompleteGenerations = 0 });
        Assert.AreEqual(1, retention.Execute().SnapshotsDeleted);
        Assert.IsNull(new SnapshotStore(connection).GetById(parent));
        CollectionAssert.AreEqual(expected, await Answers(incremental));
    }

    private static long ApiRows(Harness host)
    {
        using var connection = new SqliteConnection($"Data Source={host.DbPath};Mode=ReadOnly;Pooling=False");
        connection.Open();
        return Scalar(connection, "SELECT COUNT(*) FROM api_surface_snapshots WHERE git_commit='B'");
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }

    private static long Rows(SqliteConnection connection) => Scalar(connection, """
        SELECT (SELECT COUNT(*) FROM symbols) + (SELECT COUNT(*) FROM occurrences)
             + (SELECT COUNT(*) FROM relationships) + (SELECT COUNT(*) FROM projects)
             + (SELECT COUNT(*) FROM files) + (SELECT COUNT(*) FROM file_versions)
             + (SELECT COUNT(*) FROM snapshot_projects) + (SELECT COUNT(*) FROM snapshot_project_inputs)
             + (SELECT COUNT(*) FROM api_surface_snapshots) + (SELECT COUNT(*) FROM project_dependencies)
        """);

    private static async Task<Harness> StartAsync(Action<IndexDatabase> seed)
    {
        var host = await Harness.StartAsync(configure: o => o with { RequireRepositorySelection = true }, seed: seed);
        using var response = await host.ControlAsync(HttpMethod.Put, "/control/grants/self", ControlToken,
            host.UserAssertion(sub: "solo"), JsonSerializer.Serialize(new { repository = Repo }));
        response.EnsureSuccessStatusCode();
        return host;
    }

    private static async Task<string[]> Answers(Harness host)
    {
        var results = new List<string>();
        foreach (var (tool, arg) in new[]
        {
            ("find_symbol", "\"name\":\"Demo.Base\""),
            ("find_references", "\"symbol_fqn\":\"Demo.Base.Run\""),
            ("get_call_hierarchy", "\"symbol_fqn\":\"Demo.Base.Run\",\"direction\":\"callers\""),
            ("find_references", "\"symbol_fqn\":\"Demo.Service.Use\""),
            ("get_call_hierarchy", "\"symbol_fqn\":\"Demo.Service.Use\",\"direction\":\"callers\""),
            ("get_type_hierarchy", "\"symbol_fqn\":\"Demo.Base\",\"direction\":\"down\""),
            ("get_implementors", "\"symbol_fqn\":\"Demo.IWork\""),
            ("get_type_members", "\"symbol_fqn\":\"Demo.Base\""),
            ("get_file_symbols", "\"file_path\":\"Reuse0.cs\""),
            ("get_file_symbols", "\"file_path\":\"Reuse2.cs\"")
        })
        {
            var call = await host.CallAsync(tool, "{" + arg + ",\"repository\":\"acme/reuse\"}", DelegateToken,
                host.UserAssertion(sub: "solo"));
            Assert.IsFalse(call.IsError, $"{tool} {call.Body}");
            var rows = call.Body.GetProperty("results");
            Assert.IsTrue(rows.GetArrayLength() > 0, $"{tool} {call.Body}");
            results.Add(rows.GetRawText());
        }
        return results.ToArray();
    }

    private long Index(IndexDatabase db, string commit, bool library, bool leaf, bool brokenProject = false)
    {
        using var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;
        var ids = new List<ProjectId>();
        var framework = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var count = brokenProject ? 4 : Count;
        for (var i = 0; i < count; i++)
        {
            var name = $"Reuse{i}";
            var project = Path.Combine(_root, name + ".csproj");
            File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            var id = ProjectId.CreateNewId();
            ids.Add(id);
            solution = solution.AddProject(ProjectInfo.Create(id, VersionStamp.Default, name, name, LanguageNames.CSharp,
                filePath: project, metadataReferences: [framework],
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)));
            if (i == 1 || i == 2) solution = solution.AddProjectReference(id, new ProjectReference(ids[i - 1]));
            var methods = string.Concat(Enumerable.Range(0, 30).Select(n =>
                $"public int M{n}(int x) => Next(x) + {n}; "));
            var source = i switch
            {
                0 => "public interface IWork { void Run(); } public class Base { public void Run() {} " +
                     (library ? "public void Added() {}" : "") + " }",
                1 => "public class Mid : Base, IWork { public void Invoke() => Run(); } public class Service { public void Use() => new Mid().Invoke(); }",
                2 => "public class Leaf { public void Call(Service s) => s.Use(); " + (leaf ? "public void More(Service s) => s.Use();" : "") + " }",
                _ => ""
            };
            if (brokenProject && i == 3) methods = methods.Replace("Next(x)", "Missing.Call(x)");
            source += $" public class Filler{i} {{ private int Next(int x) => x + 1; {methods} }}";
            var path = Path.Combine(_root, name + ".cs");
            File.WriteAllText(path, "namespace Demo; " + source);
            solution = solution.AddDocument(DocumentId.CreateNewId(id), name + ".cs",
                SourceText.From(File.ReadAllText(path)), filePath: path);
        }
        var context = new SnapshotContext
        {
            RepositoryRemoteUrl = Repo, BranchName = "main", CommitSha = commit,
            Coverage = new SnapshotCoverage { Verdict = SnapshotCoverageVerdict.Complete, ProjectsLoaded = count }
        };
        var timer = Stopwatch.StartNew();
        new IndexOrchestrator(db, useDocumentExtractor: true).IndexSolutionAsync(solution, snapshotContext: context)
            .GetAwaiter().GetResult();
        Console.WriteLine($"Commit {commit} indexed in {timer.ElapsedMilliseconds}ms");
        var store = new SnapshotStore(db.GetConnection());
        return store.GetBranch(store.GetRepositoryId(Repo)!.Value, "main")!.SnapshotId!.Value;
    }
}

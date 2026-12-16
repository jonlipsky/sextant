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
    public async Task SdkCommitChangeReusesUnchangedProjects()
    {
        if (!Microsoft.Build.Locator.MSBuildLocator.IsRegistered)
            Microsoft.Build.Locator.MSBuildLocator.RegisterDefaults();

        string Run(string tool, params string[] args)
        {
            var start = new ProcessStartInfo(tool) { WorkingDirectory = _root, RedirectStandardOutput = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            if (tool == "dotnet")
                start.Environment["DOTNET_CLI_HOME"] = Path.Combine(_root, $"job-{Guid.NewGuid():N}", "dotnet");
            start.Environment["NUGET_PACKAGES"] = Path.Combine(_root, "packages");
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.AreEqual(0, process.ExitCode, output);
            return output.Trim();
        }

        Run("git", "init", "-b", "main");
        Run("git", "remote", "add", "origin", Repo);
        File.WriteAllText(Path.Combine(_root, ".gitignore"), "bin/\nobj/\njob-*/\npackages/\n");
        var sources = new[]
        {
            "public interface IWork { void Run(); } public class Base { public void Run() {} }",
            "public class Mid : Base, IWork { public void Invoke() => Run(); } public class Service { public void Use() => new Mid().Invoke(); }",
            "public class Leaf { public void Call(Service s) => s.Use(); }"
        };
        var slnx = Path.Combine(_root, "Demo.slnx");
        var projects = new List<string>();
        for (int i = 0; i < sources.Length; i++)
        {
            var dir = Directory.CreateDirectory(Path.Combine(_root, $"Reuse{i}")).FullName;
            var reference = i == 0 ? "" : $"<ItemGroup><ProjectReference Include=\"../Reuse{i-1}/Reuse{i-1}.csproj\" /></ItemGroup>";
            File.WriteAllText(Path.Combine(dir, $"Reuse{i}.csproj"),
                $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>{reference}</Project>");
            File.WriteAllText(Path.Combine(dir, $"Reuse{i}.cs"), "namespace Demo; " + sources[i]);
            projects.Add($"<Project Path=\"Reuse{i}/Reuse{i}.csproj\" />");
        }
        File.WriteAllText(slnx, $"<Solution>{string.Concat(projects)}</Solution>");

        string Commit(string message)
        {
            Run("git", "add", ".");
            Run("git", "-c", "user.name=Test", "-c", "user.email=test@example.org", "commit", "-m", message);
            Run("dotnet", "build", "Demo.slnx", "--force", "--disable-build-servers", "-m:1");
            return Run("git", "rev-parse", "HEAD");
        }

        int? IndexSdk(IndexDatabase db, string sha)
        {
            var solution = Task.Run(() => SolutionLoader.LoadSolutionAsync(slnx, Console.WriteLine)).GetAwaiter().GetResult();
            Assert.AreEqual(3, solution.ProjectIds.Count);
            foreach (var project in solution.Projects)
            {
                var info = project.Documents.Single(d => d.Name.EndsWith(".AssemblyInfo.cs"));
                StringAssert.Contains(info.GetTextAsync().Result.ToString(), "+" + sha);
            }
            var context = new SnapshotContext
            {
                RepositoryRemoteUrl = Repo, BranchName = "main", CommitSha = sha, CheckoutDir = _root,
                Coverage = new SnapshotCoverage { Verdict = SnapshotCoverageVerdict.Complete, ProjectsLoaded = 3 }
            };
            new IndexOrchestrator(db, Console.WriteLine, useDocumentExtractor: true)
                .IndexSolutionAsync(solution, snapshotContext: context).GetAwaiter().GetResult();
            var store = new SnapshotStore(db.GetConnection());
            var id = store.GetBranch(store.GetRepositoryId(Repo)!.Value, "main")!.SnapshotId!.Value;
            return new SnapshotCoverageStore(db.GetConnection()).Get(id)!.ProjectsReused;
        }

        var first = Commit("initial");
        string second = "";
        await using var incremental = await StartAsync(db =>
        {
            Assert.AreEqual(0, IndexSdk(db, first));
            File.AppendAllText(Path.Combine(_root, "Reuse2", "Reuse2.cs"),
                " public class Added { public void More(Service s) => s.Use(); }");
            second = Commit("leaf");
            Assert.AreEqual(2, IndexSdk(db, second));
        });
        await using var clean = await StartAsync(db => Assert.AreEqual(0, IndexSdk(db, second)));
        CollectionAssert.AreEqual(await Answers(clean, nested: true), await Answers(incremental, nested: true));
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

    private static async Task<string[]> Answers(Harness host, bool nested = false)
    {
        string FileArgument(string name) => JsonSerializer.Serialize(nested ? $"{name}/{name}.cs" : $"{name}.cs");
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
            ("get_file_symbols", "\"file_path\":" + FileArgument("Reuse0")),
            ("get_file_symbols", "\"file_path\":" + FileArgument("Reuse2"))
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

    private long Index(IndexDatabase db, string commit, bool library, bool leaf)
    {
        using var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;
        var ids = new List<ProjectId>();
        var framework = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        for (var i = 0; i < Count; i++)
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
            source += $" public class Filler{i} {{ private int Next(int x) => x + 1; {methods} }}";
            var path = Path.Combine(_root, name + ".cs");
            File.WriteAllText(path, "namespace Demo; " + source);
            solution = solution.AddDocument(DocumentId.CreateNewId(id), name + ".cs",
                SourceText.From(File.ReadAllText(path)), filePath: path);
        }
        var context = new SnapshotContext
        {
            RepositoryRemoteUrl = Repo, BranchName = "main", CommitSha = commit,
            Coverage = new SnapshotCoverage { Verdict = SnapshotCoverageVerdict.Complete, ProjectsLoaded = Count }
        };
        var timer = Stopwatch.StartNew();
        new IndexOrchestrator(db, useDocumentExtractor: true).IndexSolutionAsync(solution, snapshotContext: context)
            .GetAwaiter().GetResult();
        Console.WriteLine($"Commit {commit} indexed in {timer.ElapsedMilliseconds}ms");
        var store = new SnapshotStore(db.GetConnection());
        return store.GetBranch(store.GetRepositoryId(Repo)!.Value, "main")!.SnapshotId!.Value;
    }
}

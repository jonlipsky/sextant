using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Data.Sqlite;
using Sextant.Core;

namespace Sextant.Indexer.Tests;

[TestClass]
public class ProjectReuseDiagnosticsTests
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private readonly AdhocWorkspace _workspace = new();

    [TestCleanup]
    public void Cleanup()
    {
        _workspace.Dispose();
        Directory.Delete(_root, true);
    }

    private ProjectId Add(string name, params ProjectId[] references)
    {
        var path = Path.Combine(_root, name + ".csproj");
        File.WriteAllText(path, "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        var id = ProjectId.CreateNewId();
        _workspace.AddProject(ProjectInfo.Create(id, VersionStamp.Create(), name, name, LanguageNames.CSharp,
            filePath: path, projectReferences: references.Select(r => new ProjectReference(r))));
        return id;
    }

    private ProjectInputs Inputs() => new("config", new SnapshotContext
    {
        RepositoryRemoteUrl = "local://test", BranchName = "main", CommitSha = "abcdef", CheckoutDir = _root
    }, [], _root);

#pragma warning disable RS1042 // Test-only generator in a workspace test assembly.
    private sealed class TestGenerator : AnalyzerReference, ISourceGenerator
    {
        public WeakReference<Compilation>? Library { get; private set; }
        public string Output { get; set; } = "One";
        public override string FullPath => typeof(TestGenerator).Assembly.Location;
        public override object Id => FullPath;
        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(string language) => [];
        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzersForAllLanguages() => [];
        public override ImmutableArray<ISourceGenerator> GetGenerators(string language) => [this];
        public void Initialize(GeneratorInitializationContext context) { }
        public void Execute(GeneratorExecutionContext context)
        {
            if (context.Compilation.AssemblyName == "Library")
                Library = new(context.Compilation);
            if (context.Compilation.GetTypeByMetadataName("InMemory") != null)
                context.AddSource("Result.g.cs", $"class {Output} {{}}");
        }
    }
#pragma warning restore RS1042

    [TestMethod]
    public async Task GeneratorOutputAffectsHashesWithoutCachingCompilationsOnTheIndexedSolution()
    {
        var generator = new TestGenerator();
        var library = Add("Library");
        _workspace.AddDocument(library, "Library.cs", SourceText.From("class Library {}"));
        for (var i = 1; i < ExtractionParallelismOptions.DefaultCompilationWindow; i++)
            _workspace.AddDocument(Add($"Other{i}", library), "Other.cs", SourceText.From("class Other {}"));
        var consumer = Add("Consumer", [.. _workspace.CurrentSolution.ProjectIds]);
        _workspace.AddDocument(consumer, "Consumer.cs", SourceText.From("class InMemory {}"));
        var solution = _workspace.CurrentSolution;
        var reference = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        foreach (var id in solution.ProjectIds)
            solution = solution.WithProjectCompilationOptions(id,
                    new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                .AddMetadataReference(id, reference).AddAnalyzerReference(id, generator);
        var first = await Inputs().ComputeAsync(solution, default);
        Assert.HasCount(solution.ProjectIds.Count, first);
        foreach (var project in solution.Projects)
            Assert.IsFalse(project.TryGetCompilation(out _), project.Name);

        Assert.IsNotNull(generator.Library);
        // Leave Roslyn's completion stack before checking reachability.
        await Task.Yield();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.IsFalse(generator.Library.TryGetTarget(out _), "The first generator window is still rooted.");
        GC.KeepAlive(solution);

        generator.Output = "Two";
        var second = await Inputs().ComputeAsync(solution, default);
        Assert.AreEqual(first[library], second[library]);
        Assert.AreNotEqual(first[consumer], second[consumer]);
    }

    [TestMethod]
    public async Task SubmoduleHashesRealInputsAndRawPinAndRejectsDirtyCheckouts()
    {
        Directory.CreateDirectory(Path.Combine(_root, "lib"));
        var library = Add("lib/A");
        var consumer = Add("B", library);
        _workspace.AddDocument(consumer, "B.cs", SourceText.From("class B {}"));
        const string pin = "abcdef0123456789abcdef0123456789abcdef01";
        async Task<Dictionary<ProjectId, string>> Compute(string sha, string source, bool dirty = false)
        {
            var module = new SubmoduleInfo { Path = "lib", CommitSha = sha, RemoteUrl = "https://github.com/acme/lib", IsDirty = dirty };
            var inputs = new ProjectInputs("config", new SnapshotContext
            {
                RepositoryRemoteUrl = "local://test", BranchName = "main", CommitSha = new string('1', 40), CheckoutDir = _root
            }, [module], _root);
            var solution = _workspace.CurrentSolution.AddDocument(DocumentId.CreateNewId(library), "A.cs", SourceText.From(source));
            return await inputs.ComputeAsync(solution, default);
        }

        var original = await Compute(pin, "// " + pin);
        var shortened = await Compute(pin, "// " + pin[..7]);
        var changed = await Compute(pin, "class Changed {}");
        var next = new string('2', 40);
        var repinned = await Compute(next, "// " + next);
        foreach (var id in new[] { library, consumer })
        {
            Assert.AreEqual(original[id], shortened[id]);
            Assert.AreNotEqual(original[id], changed[id]);
            Assert.AreNotEqual(original[id], repinned[id]);
        }
        Assert.IsEmpty(await Compute(pin, "// " + pin, dirty: true));
    }

    [TestMethod]
    public async Task ReportsMissingMetadataPathAndCountsDiamondOnce()
    {
        var a = Add("A");
        var b = Add("B", a);
        var c = Add("C", a);
        Add("D", b, c);
        var solution = _workspace.CurrentSolution.AddMetadataReference(a,
            MetadataReference.CreateFromImage(File.ReadAllBytes(typeof(ProjectInputs).Assembly.Location)));
        foreach (var id in solution.ProjectIds)
            solution = solution.AddDocument(DocumentId.CreateNewId(id), "X.cs", SourceText.From("class X {}"));
        var inputs = Inputs();
        var hashes = await inputs.ComputeAsync(solution, default);
        Assert.AreEqual("dependency", inputs.Failures[b].Reason);
        using var connection = new SqliteConnection();
        var reuse = new ProjectReuse(connection, hashes, inputs.Failures, _root);
        var summary = reuse.Publish(1, solution, solution.ProjectIds.ToDictionary(id => id, _ => 1L), [], [], []);
        StringAssert.Contains(summary, "excluded_missing_input=1");
        StringAssert.Contains(summary, "excluded_missing_input.metadata_reference=1");
        StringAssert.Contains(summary, "excluded_dependency=3");
        StringAssert.Contains(reuse.RootSummary!, "A.csproj(net10.0)=missing_input:metadata_reference:no_path");
        StringAssert.Contains(reuse.RootSummary!, "blocked=3");
        Assert.IsFalse(reuse.RootSummary!.Contains("B.csproj"));
    }

    [TestMethod]
    [DataRow("<Project><Import Project='$(Unknown)/x.props'/></Project>", "dynamic_import", "x.props")]
    [DataRow("<Project><Import Project='missing.props'/></Project>", "exception", "FileNotFoundException")]
    [DataRow("<Project><ItemGroup><PackageReference Include='P'/></ItemGroup></Project>", "missing_assets", "project.assets.json")]
    public async Task ReportsBuildInputFailure(string xml, string reason, string detail)
    {
        var id = Add("A");
        File.WriteAllText(Path.Combine(_root, "A.csproj"), xml);
        _workspace.AddDocument(id, "A.cs", SourceText.From("class A {}"));
        var inputs = Inputs();
        await inputs.ComputeAsync(_workspace.CurrentSolution, default);
        Assert.AreEqual(reason, inputs.Failures[id].Reason);
        StringAssert.Contains(inputs.Failures[id].Detail!, detail);
        if (reason == "exception") StringAssert.Contains(inputs.Failures[id].Detail!, "missing.props");
    }

    [TestMethod]
    public async Task CapsRootsAndPreservesPublicationPrecedence()
    {
        for (var i = 0; i < 42; i++) Add($"P{i}");
        var solution = _workspace.CurrentSolution;
        var inputs = Inputs();
        var hashes = await inputs.ComputeAsync(solution, default);
        using var connection = new SqliteConnection();
        var reuse = new ProjectReuse(connection, hashes, inputs.Failures, _root);
        var summary = reuse.Publish(1, solution, [], [], solution.ProjectIds.ToHashSet(), []);
        Assert.AreEqual("projects_eligible=0 excluded_skipped=42", summary);
        Assert.AreEqual(40, reuse.RootSummary!.Split("=skipped:no_documents").Length - 1);
        StringAssert.EndsWith(reuse.RootSummary!, "+2 more");
    }
}

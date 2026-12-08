using Microsoft.CodeAnalysis;
using Sextant.Core;
using Sextant.Indexer;
using Sextant.Store;

namespace Sextant.Service.Tests;

/// <summary>
/// Hermetic tests for the worker's terminal-verdict decision (issue #109). The composed guarantee — a
/// coverage gap is NEVER reported as Complete — is what these lock down WITHOUT a real MSBuild toolchain,
/// a checkout, or a database: <see cref="LocalIndexerSnapshotWorker.BuildResult"/> and
/// <see cref="LocalIndexerSnapshotWorker.BuildConfigErrorDiagnostics"/> are driven directly over synthetic
/// load/resolution inputs (the end-to-end <c>MultiSolutionIndexingIntegrationTests</c> exercise the same
/// mapping over a real fixture, but they are env-gated; these run on every <c>dotnet test</c>).
/// </summary>
[TestClass]
public class SnapshotWorkerVerdictTests
{
    private static readonly string CheckoutDir = Path.Combine(Path.GetTempPath(), "sextant_worker_verdict_checkout");

    // An empty Roslyn solution is enough: BuildResult reads only the per-solution coverage + skipped sets,
    // never the Solution graph itself (that was consumed during indexing, before the verdict is built).
    private static Solution EmptySolution() => new AdhocWorkspace().CurrentSolution;

    // Default updated for #124: the no-config source is now DefaultUnion (the DefaultRoot value is retired).
    private static CheckoutResolution Resolution(
        SolutionSelectionSource source = SolutionSelectionSource.DefaultUnion,
        IReadOnlyList<SkippedSolution>? skippedSolutions = null,
        IReadOnlyList<string>? discoveredButNotSelected = null,
        string? configurationError = null) =>
        new()
        {
            CheckoutDir = CheckoutDir,
            SelectedSolutions = configurationError is null ? new[] { $"{CheckoutDir}/App.slnx" } : [],
            Source = source,
            SkippedSolutions = skippedSolutions ?? [],
            DiscoveredButNotSelected = discoveredButNotSelected ?? [],
            ConfigurationError = configurationError
        };

    private static MultiSolutionLoadResult Load(
        IReadOnlyList<SolutionCoverage> solutions, IReadOnlyList<SkippedProject>? skippedProjects = null) =>
        new(EmptySolution(), skippedProjects ?? [], solutions);

    private static readonly SnapshotCoverageBuilder.Inventory EmptyInventory = new([], []);

    // The worker's composed verdict: coverage is computed from the same inputs, then mapped to the result.
    private static SnapshotWorkResult Verdict(
        long snapshotId, CheckoutResolution resolution, MultiSolutionLoadResult load,
        SnapshotCoverageBuilder.Inventory? inventory = null) =>
        LocalIndexerSnapshotWorker.BuildResult(
            snapshotId, CheckoutDir, resolution, load,
            SnapshotCoverageBuilder.Build(CheckoutDir, resolution, load, inventory ?? EmptyInventory));

    [TestMethod]
    public void BuildResult_ReportsUnboundNameSamplesInJobDiagnostics()
    {
        var resolution = Resolution();
        var load = Load([new SolutionCoverage($"{CheckoutDir}/App.slnx", 1, 1, [])]);
        var coverage = SnapshotCoverageBuilder.Build(CheckoutDir, resolution, load, EmptyInventory);
        var binding = BindingHealthBuilder.Build([new ProjectBindingCounts(
            "App.csproj", "net10.0-windows", 100, 30, 10, 0,
            UnboundNameSamples: [new("InitializeComponent", 30, ["MainWindow.xaml.cs:12"])])]);

        var result = LocalIndexerSnapshotWorker.BuildResult(42, CheckoutDir, resolution, load,
            coverage with { Coverage = BindingHealthBuilder.Apply(coverage.Coverage, binding) });

        Assert.AreEqual(SnapshotJobStatus.Partial, result.Status);
        var diagnostic = result.Projects.Single(p => p.Code == "project_binding_degraded");
        Assert.AreEqual("App.csproj", diagnostic.ProjectPath);
        StringAssert.Contains(diagnostic.Message, "InitializeComponent ×30 (MainWindow.xaml.cs:12)");
    }

    [TestMethod]
    public void BuildResult_FullyCoveredSelection_IsComplete()
    {
        var load = Load([new SolutionCoverage($"{CheckoutDir}/App.slnx", DeclaredProjectCount: 2, LoadedProjectCount: 2, [])]);

        var result = Verdict(42, Resolution(), load);

        Assert.AreEqual(SnapshotJobStatus.Complete, result.Status);
        Assert.AreEqual(42, result.SnapshotId);
        Assert.IsTrue(result.Projects.Any(p => p.Code == "solution_indexed" && p.Severity == JobDiagnosticSeverity.Info),
            "a fully-covered solution should record a solution_indexed info diagnostic");
    }

    [TestMethod]
    public void BuildResult_SkippedProject_IsPartialNotComplete()
    {
        SdkProjectStubs.Create($"{CheckoutDir}/src/Ios/Ios.csproj");
        var skipped = new[] { new SkippedProject($"{CheckoutDir}/src/Ios/Ios.csproj", "iOS workload not available on this worker") };
        var load = Load(
            [new SolutionCoverage($"{CheckoutDir}/App.slnx", DeclaredProjectCount: 2, LoadedProjectCount: 1, skipped)],
            skipped);

        var result = Verdict(7, Resolution(), load);

        Assert.AreEqual(SnapshotJobStatus.Partial, result.Status,
            "a declared project skipped-with-reason must be reported Partial, never Complete");
        Assert.AreEqual(7, result.SnapshotId, "Partial still carries the published (complete) snapshot id");
        Assert.IsTrue(result.Projects.Any(p => p.Code == "project_skipped" && p.Severity == JobDiagnosticSeverity.Warning));
    }

    [TestMethod]
    public void BuildResult_SkippedConfiguredSolution_IsPartial()
    {
        var resolution = Resolution(
            source: SolutionSelectionSource.Configured,
            skippedSolutions: [new SkippedSolution("Missing.slnx", "configured solution not found in checkout")]);
        var load = Load([new SolutionCoverage($"{CheckoutDir}/App.slnx", DeclaredProjectCount: 1, LoadedProjectCount: 1, [])]);

        var result = Verdict(9, resolution, load);

        Assert.AreEqual(SnapshotJobStatus.Partial, result.Status,
            "a configured solution that could not be selected is a coverage gap ⇒ Partial");
        Assert.IsTrue(result.Projects.Any(p => p.Code == "solution_skipped" && p.Severity == JobDiagnosticSeverity.Warning));
    }

    [TestMethod]
    public void BuildResult_UnreadableSolution_IsPartial()
    {
        // A failed static read must force partial; a readable empty solution is a different outcome.
        var load = Load([new SolutionCoverage($"{CheckoutDir}/Broken.slnx", DeclaredProjectCount: 0, LoadedProjectCount: 0, []) { IsReadable = false }]);

        var result = Verdict(3, Resolution(), load);

        Assert.AreEqual(SnapshotJobStatus.Partial, result.Status);
        Assert.IsTrue(result.Projects.Any(p => p.Code == "solution_no_projects" && p.Severity == JobDiagnosticSeverity.Warning));
    }

    // Was "BuildResult_DefaultRootLeavesOtherSolutions_IsPartialNotComplete" (#119). Since #124 the
    // no-config selector selects EVERY discovered solution, so it never produces discovered-but-unselected
    // solutions; the builder still honors the list as a defensive invariant, which this test locks down.
    [TestMethod]
    public void BuildResult_DiscoveredButNotSelected_DefensiveInvariant_IsPartialNotComplete()
    {
        // Issue #119: leaving other DISCOVERED solutions unindexed is a coverage gap — the monorepo that
        // indexed 5 of 415 projects was reported COMPLETE this way. It must be Partial, with a per-solution
        // warning naming every unselected solution and a reason on the durable coverage.
        var resolution = Resolution(
            source: SolutionSelectionSource.DefaultUnion,
            discoveredButNotSelected: [$"{CheckoutDir}/heads/Ios.slnx", $"{CheckoutDir}/heads/Android.slnx"]);
        var load = Load([new SolutionCoverage($"{CheckoutDir}/App.slnx", DeclaredProjectCount: 3, LoadedProjectCount: 3, [])]);

        var result = Verdict(11, resolution, load);

        Assert.AreEqual(SnapshotJobStatus.Partial, result.Status,
            "leaving discovered solutions unselected is partial coverage, never Complete");
        Assert.AreEqual(11, result.SnapshotId);
        Assert.AreEqual(2, result.Projects.Count(p => p.Code == "solution_not_selected" && p.Severity == JobDiagnosticSeverity.Warning));
        Assert.IsFalse(result.Projects.Any(p => p.Code == "solutions_not_selected"),
            "the old aggregate info row is superseded by the per-solution warnings");
        Assert.IsNotNull(result.Coverage);
        Assert.AreEqual(SnapshotCoverageVerdict.Partial, result.Coverage.Verdict);
        Assert.AreEqual(2, result.Coverage.SolutionsNotSelected);
        StringAssert.Contains(result.Error, "2 of 3 discovered solution(s) were not selected");
    }

    [TestMethod]
    public void BuildResult_DefaultUnionOfSeveralSolutions_AllLoaded_IsComplete()
    {
        // #124 criterion: a multi-solution checkout whose projects all load reports COMPLETE — the union
        // leaves nothing unselected, and a project shared by both heads (Core) is declared once.
        var core = $"{CheckoutDir}/src/Core/Core.csproj";
        var app = $"{CheckoutDir}/src/App/App.csproj";
        var tool = $"{CheckoutDir}/tools/Tool/Tool.csproj";
        var resolution = Resolution() with
        {
            SelectedSolutions = [$"{CheckoutDir}/App.slnx", $"{CheckoutDir}/tools/Tools.slnx"]
        };
        var load = Load(
            [
                new SolutionCoverage($"{CheckoutDir}/App.slnx", DeclaredProjectCount: 2, LoadedProjectCount: 2, []),
                new SolutionCoverage($"{CheckoutDir}/tools/Tools.slnx", DeclaredProjectCount: 2, LoadedProjectCount: 2, [])
            ]) with { DeclaredProjects = [core, app, tool] };
        var inventory = new SnapshotCoverageBuilder.Inventory([core, app, tool], []);

        var result = Verdict(21, resolution, load, inventory);

        Assert.AreEqual(SnapshotJobStatus.Complete, result.Status);
        Assert.AreEqual(SnapshotCoverageVerdict.Complete, result.Coverage!.Verdict);
        Assert.AreEqual("default_union", result.Coverage.SelectionSource);
        Assert.AreEqual(2, result.Coverage.SolutionsDiscovered);
        Assert.AreEqual(2, result.Coverage.SolutionsSelected);
        Assert.AreEqual(0, result.Coverage.SolutionsNotSelected);
        Assert.AreEqual(3, result.Coverage.ProjectsDeclared,
            "the builder counts the (already de-duplicated) union it is given; the dedup itself is covered by " +
            "MultiSolutionLoaderTests.ComputeUnion_* and DefaultUnionSnapshotIntegrationTests");
        Assert.AreEqual(2, result.Projects.Count(p => p.Code == "solution_indexed"));
        Assert.IsTrue(result.Projects.All(p => p.Severity == JobDiagnosticSeverity.Info));
    }

    [TestMethod]
    public void BuildResult_DefaultUnionWithUnloadablePlatformHead_IsPartialNamingTheHead()
    {
        // #124 criterion: a platform head that cannot load on this worker does not fail the snapshot — it is
        // skipped-with-reason, the loadable projects are published, and the partial reason names the head.
        var head = $"{CheckoutDir}/heads/Mobile.iOS/Mobile.iOS.csproj";
        SdkProjectStubs.Create(head);
        var skipped = new[] { new SkippedProject(head, "The imported project 'Xamarin.iOS.targets' was not found") };
        var resolution = Resolution() with
        {
            SelectedSolutions = [$"{CheckoutDir}/App.slnx", $"{CheckoutDir}/heads/Mobile-ios.slnx"]
        };
        var load = Load(
            [
                new SolutionCoverage($"{CheckoutDir}/App.slnx", DeclaredProjectCount: 1, LoadedProjectCount: 1, []),
                new SolutionCoverage($"{CheckoutDir}/heads/Mobile-ios.slnx", DeclaredProjectCount: 2, LoadedProjectCount: 1, skipped)
            ],
            skipped);

        var result = Verdict(22, resolution, load);

        Assert.AreEqual(SnapshotJobStatus.Partial, result.Status);
        Assert.AreEqual(22, result.SnapshotId, "the loadable union is still published");
        StringAssert.Contains(result.Error, "heads/Mobile.iOS/Mobile.iOS.csproj",
            "the coverage reason names the unloadable head so the gap is actionable");
        StringAssert.Contains(result.Error, "project_skipped");
        var diagnostic = result.Projects.Single(p => p.Code == "project_skipped");
        StringAssert.Contains(diagnostic.Message, "Xamarin.iOS.targets", "the per-project diagnostic carries the load failure");
        Assert.AreEqual(0, result.Coverage!.SolutionsNotSelected);
    }

    [TestMethod]
    public void BuildResult_UnpopulatedSubmodule_IsPartial()
    {
        var load = Load([new SolutionCoverage($"{CheckoutDir}/App.slnx", DeclaredProjectCount: 2, LoadedProjectCount: 2, [])]);
        var inventory = new SnapshotCoverageBuilder.Inventory([], [new DeclaredSubmodule("libs/shared", Populated: false)]);

        var result = Verdict(12, Resolution(), load, inventory);

        Assert.AreEqual(SnapshotJobStatus.Partial, result.Status);
        Assert.IsTrue(result.Projects.Any(p => p.Code == "submodule_unpopulated" && p.ProjectPath == "libs/shared"));
        Assert.AreEqual(1, result.Coverage!.SubmodulesUnpopulated);
    }

    [TestMethod]
    public void BuildResult_FullyCoveredSelection_CarriesCompleteCoverage()
    {
        var load = Load([new SolutionCoverage($"{CheckoutDir}/App.slnx", DeclaredProjectCount: 1, LoadedProjectCount: 1, [])])
            with { DeclaredProjects = [$"{CheckoutDir}/src/App/App.csproj"] };
        var inventory = new SnapshotCoverageBuilder.Inventory(
            [$"{CheckoutDir}/src/App/App.csproj"], [new DeclaredSubmodule("libs/shared", Populated: true)]);

        var result = Verdict(13, Resolution(), load, inventory);

        Assert.AreEqual(SnapshotJobStatus.Complete, result.Status);
        Assert.IsNull(result.Error);
        Assert.AreEqual(SnapshotCoverageVerdict.Complete, result.Coverage!.Verdict);
        Assert.AreEqual(0, result.Coverage.Reasons.Count);
    }

    [TestMethod]
    public void BuildConfigErrorDiagnostics_CarriesErrorAndPerSkippedSolutionWarning()
    {
        var resolution = Resolution(
            source: SolutionSelectionSource.Configured,
            skippedSolutions: [new SkippedSolution("Typo.slnx", "configured solution not found in checkout")],
            configurationError: "sextant.json is not valid JSON");

        var diagnostics = LocalIndexerSnapshotWorker.BuildConfigErrorDiagnostics(CheckoutDir, resolution);

        var error = diagnostics.Single(d => d.Severity == JobDiagnosticSeverity.Error);
        Assert.AreEqual("solution_config_invalid", error.Code);
        Assert.AreEqual("sextant.json is not valid JSON", error.Message);
        Assert.IsTrue(diagnostics.Any(d => d.Code == "solution_skipped" && d.Severity == JobDiagnosticSeverity.Warning),
            "each unusable configured solution is recorded so the failed job explains WHY coverage could not be honored");
    }
}

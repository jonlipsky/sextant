using Microsoft.CodeAnalysis;
using Sextant.Core;
using Sextant.Indexer;
using Sextant.Store;

namespace Sextant.Service.Tests;

/// <summary>
/// Issue #119 — the pure coverage verdict over (selection, load, file-system inventory). A snapshot that
/// does not cover the whole checkout must carry a PARTIAL verdict with a reason and per-gap diagnostics;
/// an operator's explicit `solutions` scope is honored as deliberate.
/// </summary>
[TestClass]
public class SnapshotCoverageBuilderTests
{
    private static readonly string CheckoutDir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "sextant_cov_checkout"));

    private static string At(string relative) => Path.Combine(CheckoutDir, relative);

    // Default updated for #124: the no-config source is now DefaultUnion (the DefaultRoot value is retired).
    private static CheckoutResolution Resolution(
        SolutionSelectionSource source = SolutionSelectionSource.DefaultUnion,
        IReadOnlyList<string>? notSelected = null) => new()
        {
            CheckoutDir = CheckoutDir,
            SelectedSolutions = [At("App.slnx")],
            Source = source,
            SkippedSolutions = [],
            DiscoveredButNotSelected = notSelected ?? []
        };

    private static MultiSolutionLoadResult Load(
        IReadOnlyList<string> declared, Solution? solution = null) =>
        new(solution ?? new AdhocWorkspace().CurrentSolution, [],
            [new SolutionCoverage(At("App.slnx"), declared.Count, declared.Count, [])])
        {
            DeclaredProjects = declared
        };

    [TestMethod]
    public void UnreferencedProjectFile_UnderDefaultSelection_IsANoteNotAPartialVerdict()
    {
        // Under the no-config union every discovered solution is indexed, so a project file no solution declares
        // and no loaded project references is outside every build: only the code inside it is missing, which a
        // note names. Downgrading the whole verdict for it made every answer read as untrustworthy.
        var load = Load([At("src/App/App.csproj")]);
        var inventory = new SnapshotCoverageBuilder.Inventory(
            [At("src/App/App.csproj"), At("tools/Orphan/Orphan.csproj"), At("samples/Demo/Demo.csproj")], []);

        var result = SnapshotCoverageBuilder.Build(CheckoutDir, Resolution(), load, inventory);

        Assert.AreEqual(SnapshotCoverageVerdict.Complete, result.Coverage.Verdict);
        Assert.AreEqual(0, result.Coverage.Reasons.Count);
        Assert.AreEqual(2, result.Coverage.ProjectFilesUnreferenced, "still counted for visibility");
        Assert.AreEqual(3, result.Coverage.ProjectFilesOnDisk);
        Assert.AreEqual(
            "2 project file(s) outside every selected solution were not indexed: " +
            "samples/Demo/Demo.csproj, tools/Orphan/Orphan.csproj.",
            result.Coverage.Notes!.Single(), "the note names the files, checkout-relative and sorted");
        var diag = result.Diagnostics.Single(d => d.Code == "project_file_unreferenced" && d.ProjectPath == "samples/Demo/Demo.csproj");
        Assert.AreEqual(JobDiagnosticSeverity.Info, diag.Severity, "diagnostics are checkout-relative and informational");
    }

    [TestMethod]
    public void UnreferencedProjectFiles_NoteNamesAtMostMaxNamedInReasonFiles()
    {
        var count = SnapshotCoverageBuilder.MaxNamedInReason + 3;
        var files = Enumerable.Range(0, count).Select(i => At($"samples/S{i:D2}/S{i:D2}.csproj")).ToList();
        var load = Load([At("src/App/App.csproj")]);
        var inventory = new SnapshotCoverageBuilder.Inventory([At("src/App/App.csproj"), .. files], []);

        var result = SnapshotCoverageBuilder.Build(CheckoutDir, Resolution(), load, inventory);

        Assert.AreEqual(SnapshotCoverageVerdict.Complete, result.Coverage.Verdict);
        StringAssert.StartsWith(result.Coverage.Notes!.Single(),
            $"{count} project file(s) outside every selected solution were not indexed: samples/S00/S00.csproj,");
        StringAssert.EndsWith(result.Coverage.Notes!.Single(), ", +3 more.");
    }

    [TestMethod]
    public void WithNotes_AppendsAndNeverChangesTheVerdict()
    {
        var partial = new SnapshotCoverage
        {
            Verdict = SnapshotCoverageVerdict.Partial, Reasons = ["a gap."], Notes = ["first."]
        };

        var result = SnapshotCoverageBuilder.WithNotes(partial, ["second."]);

        Assert.AreEqual(SnapshotCoverageVerdict.Partial, result.Verdict);
        CollectionAssert.AreEqual(new[] { "first.", "second." }, result.Notes!.ToArray());
        Assert.AreSame(partial, SnapshotCoverageBuilder.WithNotes(partial, []), "no notes ⇒ unchanged");
    }

    [TestMethod]
    public void UnreferencedProjectFile_UnderConfiguredSelection_IsInfoAndStaysComplete()
    {
        var load = Load([At("src/App/App.csproj")]);
        var inventory = new SnapshotCoverageBuilder.Inventory(
            [At("src/App/App.csproj"), At("tools/Orphan/Orphan.csproj")], []);

        var result = SnapshotCoverageBuilder.Build(
            CheckoutDir, Resolution(SolutionSelectionSource.Configured), load, inventory);

        Assert.AreEqual(SnapshotCoverageVerdict.Complete, result.Coverage.Verdict,
            "an explicit `solutions` list is a deliberate scope — files outside it are not a coverage gap");
        Assert.AreEqual(1, result.Coverage.ProjectFilesUnreferenced, "still counted for visibility");
        Assert.AreEqual(JobDiagnosticSeverity.Info,
            result.Diagnostics.Single(d => d.Code == "project_file_unreferenced").Severity);
        Assert.AreEqual("configured", result.Coverage.SelectionSource);
    }

    [TestMethod]
    public void ProjectPulledInByTheLoad_IsNotUnreferenced_AndMultiTargetCountsOnce()
    {
        // Lib is reached through a ProjectReference (in the loaded workspace, not declared by App.slnx) and is
        // multi-targeted, so the workspace holds two Roslyn projects for one file.
        var workspace = new AdhocWorkspace();
        var app = At("src/App/App.csproj");
        var lib = At("src/Lib/Lib.csproj");
        AddProject(workspace, "App", app);
        AddProject(workspace, "Lib(net8.0)", lib);
        AddProject(workspace, "Lib(net10.0)", lib);
        var load = Load([app], workspace.CurrentSolution);
        var inventory = new SnapshotCoverageBuilder.Inventory([app, lib], []);

        var result = SnapshotCoverageBuilder.Build(CheckoutDir, Resolution(), load, inventory);

        Assert.AreEqual(SnapshotCoverageVerdict.Complete, result.Coverage.Verdict);
        Assert.AreEqual(0, result.Coverage.ProjectFilesUnreferenced);
        Assert.AreEqual(1, result.Coverage.ProjectsDeclared);
        Assert.AreEqual(2, result.Coverage.ProjectsLoaded, "distinct loaded project FILES, not per-TFM projects");
    }

    [TestMethod]
    public void ScanErrors_MakeCoveragePartial_AndAreRedactedToTheCheckout()
    {
        var load = Load([At("src/App/App.csproj")]);
        var inventory = new SnapshotCoverageBuilder.Inventory(
            [At("src/App/App.csproj")], [],
            [$"{At("secret")}: cannot list files (UnauthorizedAccessException)"]);

        var result = SnapshotCoverageBuilder.Build(CheckoutDir, Resolution(), load, inventory);

        Assert.AreEqual(SnapshotCoverageVerdict.Partial, result.Coverage.Verdict,
            "a scan that could not inspect part of the tree cannot prove coverage is complete");
        Assert.AreEqual(1, result.Coverage.ScanErrors);
        var diag = result.Diagnostics.Single(d => d.Code == "coverage_scan_incomplete");
        Assert.AreEqual("./secret: cannot list files (UnauthorizedAccessException)", diag.Message);
        Assert.IsFalse(diag.Message.Contains(CheckoutDir, StringComparison.OrdinalIgnoreCase),
            "the worker's volume layout never reaches the job ledger");
    }

    [TestMethod]
    public void PerItemDiagnostics_AreCappedWithASummaryRow()
    {
        var notSelected = Enumerable.Range(0, SnapshotCoverageBuilder.MaxItemDiagnosticsPerKind + 25)
            .Select(i => At($"heads/H{i}.slnx"))
            .ToList();
        var load = Load([At("src/App/App.csproj")]);

        var result = SnapshotCoverageBuilder.Build(
            CheckoutDir, Resolution(notSelected: notSelected), load, new SnapshotCoverageBuilder.Inventory([], []));

        var rows = result.Diagnostics.Where(d => d.Code == "solution_not_selected").ToList();
        Assert.AreEqual(SnapshotCoverageBuilder.MaxItemDiagnosticsPerKind + 1, rows.Count);
        StringAssert.Contains(rows[^1].Message, "…and 25 more");
        Assert.AreEqual(notSelected.Count, result.Coverage.SolutionsNotSelected, "the count is never capped");
        Assert.AreEqual(notSelected.Count + 1, result.Coverage.SolutionsDiscovered);
    }

    [TestMethod]
    public void SynthesizedWpfCodeBehind_IsACompleteCoverageNote()
    {
        var project = At("src/App/App.csproj");
        var load = Load([project]) with
        {
            WpfCodeBehindNotes =
            [
                "App: synthesized WPF code-behind for 1 XAML class because the markup compiler did not provide generated code-behind."
            ]
        };

        var result = SnapshotCoverageBuilder.Build(
            CheckoutDir, Resolution(), load, new SnapshotCoverageBuilder.Inventory([project], []));

        Assert.AreEqual(SnapshotCoverageVerdict.Complete, result.Coverage.Verdict);
        Assert.AreEqual(0, result.Coverage.ProjectsDegraded);
        CollectionAssert.AreEqual(load.WpfCodeBehindNotes.ToArray(), result.Coverage.Notes!.ToArray());
        Assert.IsFalse(result.Diagnostics.Any(d => d.Code == "project_evaluation_degraded"));
    }

    [TestMethod]
    public void FullyCoveredCheckout_IsCompleteWithNoReasons()
    {
        var load = Load([At("src/App/App.csproj")]);
        var inventory = new SnapshotCoverageBuilder.Inventory(
            [At("src/App/App.csproj")], [new DeclaredSubmodule("libs/shared", Populated: true)]);

        var result = SnapshotCoverageBuilder.Build(CheckoutDir, Resolution(), load, inventory);

        Assert.AreEqual(SnapshotCoverageVerdict.Complete, result.Coverage.Verdict);
        Assert.AreEqual(0, result.Coverage.Reasons.Count);
        Assert.AreEqual(1, result.Coverage.SubmodulesDeclared);
        Assert.AreEqual(0, result.Coverage.SubmodulesUnpopulated);
        Assert.AreEqual("default_union", result.Coverage.SelectionSource, "wire name updated for #124 (was default_root)");
    }

    [TestMethod]
    public void SkippedProjects_ReasonNamesABoundedSample_AndPointsAtDiagnostics()
    {
        // #124: in the default union an unloadable platform head is skipped-with-reason; the coverage reason
        // names the skipped projects (bounded so the record surfaced in MCP meta stays compact).
        var skipped = Enumerable.Range(0, SnapshotCoverageBuilder.MaxNamedInReason + 3)
            .Select(i => new SkippedProject(At($"heads/H{i:D2}.iOS/H{i:D2}.iOS.csproj"), "workload missing"))
            .ToList();
        SdkProjectStubs.Create(skipped.Select(s => s.ProjectPath).ToArray());
        var load = new MultiSolutionLoadResult(new AdhocWorkspace().CurrentSolution, skipped,
            [new SolutionCoverage(At("App.slnx"), skipped.Count + 1, 1, skipped)])
        {
            DeclaredProjects = [At("src/App/App.csproj"), .. skipped.Select(s => s.ProjectPath)]
        };

        var result = SnapshotCoverageBuilder.Build(
            CheckoutDir, Resolution(), load, new SnapshotCoverageBuilder.Inventory([], []));

        Assert.AreEqual(SnapshotCoverageVerdict.Partial, result.Coverage.Verdict);
        Assert.AreEqual(skipped.Count, result.Coverage.ProjectsSkipped);
        var reason = result.Coverage.Reasons.Single(r => r.Contains("could not be loaded", StringComparison.Ordinal));
        StringAssert.StartsWith(reason, $"{skipped.Count} declared project(s)");
        StringAssert.Contains(reason, "heads/H00.iOS/H00.iOS.csproj", "checkout-relative, '/'-separated");
        StringAssert.Contains(reason, $"heads/H{SnapshotCoverageBuilder.MaxNamedInReason - 1:D2}.iOS");
        Assert.IsFalse(reason.Contains($"heads/H{SnapshotCoverageBuilder.MaxNamedInReason:D2}.iOS", StringComparison.Ordinal),
            "only the first MaxNamedInReason projects are named");
        StringAssert.Contains(reason, "+3 more");
        StringAssert.Contains(reason, "project_skipped");
        Assert.IsFalse(reason.Contains(CheckoutDir, StringComparison.OrdinalIgnoreCase), "no worker volume paths");
    }

    [TestMethod]
    public void SkippedProjectOutsideCheckout_ReasonNamesFileOnly_NeverAVolumePath()
    {
        // A solution entry may point outside the checkout (`../../other/X.csproj`); the reason is persisted and
        // surfaced to query clients, so it names only the file — never the worker's absolute volume layout.
        var outside = Path.GetFullPath(Path.Combine(CheckoutDir, "..", "sibling-checkout", "Ext", "Ext.iOS.csproj"));
        SdkProjectStubs.Create(outside);
        var skipped = new List<SkippedProject> { new(outside, "project not found") };
        var load = new MultiSolutionLoadResult(new AdhocWorkspace().CurrentSolution, skipped,
            [new SolutionCoverage(At("App.slnx"), 2, 1, skipped)])
        {
            DeclaredProjects = [At("src/App/App.csproj"), outside]
        };

        var result = SnapshotCoverageBuilder.Build(
            CheckoutDir, Resolution(), load, new SnapshotCoverageBuilder.Inventory([], []));

        var reason = result.Coverage.Reasons.Single(r => r.Contains("could not be loaded", StringComparison.Ordinal));
        StringAssert.Contains(reason, "<outside checkout>/Ext.iOS.csproj");
        Assert.IsFalse(reason.Contains("sibling-checkout", StringComparison.OrdinalIgnoreCase),
            "no path outside the checkout is recorded: " + reason);
        Assert.IsFalse(reason.Contains(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase),
            "no worker volume paths: " + reason);
    }

    private static void AddProject(AdhocWorkspace workspace, string name, string filePath) =>
        workspace.AddProject(ProjectInfo.Create(
            ProjectId.CreateNewId(), VersionStamp.Default, name, name, LanguageNames.CSharp, filePath: filePath));
}

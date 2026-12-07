using Microsoft.CodeAnalysis;
using Sextant.Indexer;

namespace Sextant.Indexer.Tests;

/// <summary>
/// Pins the accuracy of <see cref="SolutionLoader.ReconcileLoads"/> — the core of the issue #90
/// completeness diagnostic. A skipped project must be reported when (and only when) it genuinely failed
/// to load: an empty stub named by a failure, or a project absent from the solution. A valid empty
/// project must NOT be reported skipped, a failure that only mentions a shared file name must NOT be
/// misattributed to the wrong sibling, and a typed owning-project path must attribute exactly.
/// </summary>
[TestClass]
public sealed class ReconcileSkippedTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "sextant-reconcile");

    [TestMethod]
    public void IsReplayedRestoreWarning_OnlyAnExactTrailingWarningMessage()
    {
        const string warning = "Your request could not be authenticated by the GitHub Packages service.";
        var warnings = new[] { warning };

        Assert.IsTrue(SolutionLoader.IsReplayedRestoreWarning(
            $"Msbuild failed when processing the file '/r/A/A.csproj' with message: {warning}\n", warnings));
        Assert.IsFalse(SolutionLoader.IsReplayedRestoreWarning(
            $"Msbuild failed when processing the file '/r/A/A.csproj' with message: {warning} And then it crashed.", warnings));
        Assert.IsFalse(SolutionLoader.IsReplayedRestoreWarning(
            "Msbuild failed when processing the file '/r/A/A.csproj' with message: service.", warnings));
        Assert.IsFalse(SolutionLoader.IsReplayedRestoreWarning(
            $"Msbuild failed when processing the file '/r/A/A.csproj' with message: {warning}", []));
    }

    [TestMethod]
    public void DegradedProject_KeepsTheFailureAnExclusionRuleReads_WhateverOrderTheFailuresArriveIn()
    {
        var a = Abs("Evidence", "A.csproj");
        var solution = SolutionWith((a, withDocument: true));
        const string tooling = "WindowsAppSDKSelfContained requires a supported Windows architecture.";
        string Failure(string message) => $"Msbuild failed when processing the file '{a}' with message: {message}";

        var result = SolutionLoader.ReconcileLoads([a], solution,
        [
            new SolutionLoader.LoadFailure(null, a, Failure("Version conflict detected for Some.Package (NU1605).")),
            new SolutionLoader.LoadFailure(null, a, Failure(tooling))
        ], [], null);

        StringAssert.Contains(result.DegradedProjects.Single().Reason, tooling);
        CollectionAssert.AreEqual(
            new[]
            {
                Failure("Version conflict detected for Some.Package (NU1605)."),
                Failure(tooling)
            },
            result.DegradedProjects.Single().FailureMessages.ToArray());

        var noEvidence = SolutionLoader.ReconcileLoads([a], solution,
            [new SolutionLoader.LoadFailure(null, a, Failure("Version conflict detected for Some.Package (NU1605)."))], [], null);
        StringAssert.Contains(noEvidence.DegradedProjects.Single().Reason, "NU1605");
    }

    [TestMethod]
    public void PresentProject_IsNotDegraded_ByAFailureThatReplaysAWarningFromItsOwnAssetsFile()
    {
        var a = Abs("Replay-" + Guid.NewGuid().ToString("N"), "A.csproj");
        var obj = Path.Combine(Path.GetDirectoryName(a)!, "obj");
        Directory.CreateDirectory(obj);
        try
        {
            File.WriteAllText(Path.Combine(obj, "project.assets.json"),
                """{"version":3,"logs":[{"code":"NU1801","level":"Warning","message":"Feed 401 notice."},{"code":"NU1101","level":"Error","message":"Missing package X."}]}""");
            var solution = SolutionWith((a, withDocument: true));

            var warningOnly = SolutionLoader.ReconcileLoads([a], solution,
                [new SolutionLoader.LoadFailure(null, a, $"Msbuild failed when processing the file '{a}' with message: Feed 401 notice.")], [], null);
            Assert.AreEqual(0, warningOnly.DegradedProjects.Count);
            Assert.AreEqual(0, warningOnly.UnattributedFailureCount);

            var withError = SolutionLoader.ReconcileLoads([a], solution,
            [
                new SolutionLoader.LoadFailure(null, a, $"Msbuild failed when processing the file '{a}' with message: Feed 401 notice."),
                new SolutionLoader.LoadFailure(null, a, $"Msbuild failed when processing the file '{a}' with message: Missing package X.")
            ], [], null);
            StringAssert.Contains(withError.DegradedProjects.Single().Reason, "Missing package X.");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(a)!, recursive: true);
        }
    }

    [TestMethod]
    public void AProjectThatDidNotLoad_KeepsItsSkip_EvenWhenItsOnlyFailureReplaysAWarning()
    {
        var stub = Abs("ReplayStub-" + Guid.NewGuid().ToString("N"), "A.csproj");
        var absent = Abs("ReplayAbsent-" + Guid.NewGuid().ToString("N"), "B.csproj");
        foreach (var path in new[] { stub, absent })
        {
            var obj = Path.Combine(Path.GetDirectoryName(path)!, "obj");
            Directory.CreateDirectory(obj);
            File.WriteAllText(Path.Combine(obj, "project.assets.json"),
                """{"version":3,"logs":[{"code":"NU1801","level":"Warning","message":"Feed 401 notice."}]}""");
        }
        try
        {
            // An empty stub MSBuild kept for a project that failed (presence is not success), and a project that is
            // not in the solution at all.
            var solution = SolutionWith((stub, withDocument: false));
            var replay = (string path) => new SolutionLoader.LoadFailure(
                null, path, $"Msbuild failed when processing the file '{path}' with message: Feed 401 notice.");

            var result = SolutionLoader.ReconcileLoads([stub, absent], solution, [replay(stub), replay(absent)], [], null);

            Assert.AreEqual(0, result.DegradedProjects.Count);
            CollectionAssert.AreEquivalent(new[] { "A.csproj", "B.csproj" },
                result.SkippedProjects.Select(s => s.ProjectName).ToArray());
        }
        finally
        {
            foreach (var path in new[] { stub, absent })
                Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    private static string AssetsJson(string projectPath, string level) =>
        "{\"version\":3,\"project\":{\"restore\":{\"projectPath\":" + System.Text.Json.JsonSerializer.Serialize(projectPath)
        + "}},\"logs\":[{\"code\":\"NU1801\",\"level\":\"" + level + "\",\"message\":\"Feed was unauthorized.\"}]}";

    [TestMethod]
    public void ReadRestoreWarnings_FindsAnAssetsFileInAnArtifactsLocationNamedByDirectoryBuildProps()
    {
        var a = Abs("ReplayArtifacts-" + Guid.NewGuid().ToString("N") + "/src/A", "A.csproj");
        var repo = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(a)!, "..", ".."));
        var obj = Path.Combine(repo, "artifacts", "obj", "A");
        Directory.CreateDirectory(obj);
        Directory.CreateDirectory(Path.GetDirectoryName(a)!);
        try
        {
            File.WriteAllText(Path.Combine(repo, "src", "Directory.Build.props"), """
                <Project><PropertyGroup><UseArtifactsOutput>true</UseArtifactsOutput>
                <ArtifactsPath>$(MSBuildThisFileDirectory)../artifacts</ArtifactsPath></PropertyGroup></Project>
                """);
            File.WriteAllText(Path.Combine(obj, "project.assets.json"), AssetsJson(a, "Warning"));
            CollectionAssert.AreEqual(new[] { "Feed was unauthorized." }, SolutionLoader.ReadRestoreWarnings(a).ToArray());

            File.WriteAllText(Path.Combine(obj, "project.assets.json"), AssetsJson(a, "Error"));
            Assert.AreEqual(0, SolutionLoader.ReadRestoreWarnings(a).Count, "an Error-level entry is not reclassified");

            File.WriteAllText(Path.Combine(obj, "project.assets.json"), AssetsJson(Path.Combine(repo, "other", "B.csproj"), "Warning"));
            Assert.AreEqual(0, SolutionLoader.ReadRestoreWarnings(a).Count, "another project's assets file is never read");
        }
        finally
        {
            Directory.Delete(repo, recursive: true);
        }
    }

    private static string NewRepo(string name)
    {
        var repo = Path.Combine(Path.GetTempPath(), name + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        return repo;
    }

    [TestMethod]
    public void ArtifactsObjDirectory_RefusesADtd_AnOversizedFile_AndAConditionalSetting()
    {
        var repo = NewRepo("ArtifactsHarden");
        var project = Path.Combine(repo, "src", "A", "A.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        var props = Path.Combine(repo, "Directory.Build.props");
        const string literal = "<Project><PropertyGroup><UseArtifactsOutput>true</UseArtifactsOutput>"
            + "<ArtifactsPath>$(MSBuildThisFileDirectory)out</ArtifactsPath></PropertyGroup></Project>";
        try
        {
            File.WriteAllText(props, literal);
            Assert.AreEqual(Path.Combine(repo, "out", "obj", "A"), SolutionLoader.ArtifactsObjDirectory(project));

            File.WriteAllText(props, "<!DOCTYPE Project [<!ENTITY x \"y\">]>" + literal);
            Assert.IsNull(SolutionLoader.ArtifactsObjDirectory(project), "a DTD is refused");

            File.WriteAllText(props, literal + "<!--" + new string('x', 1024 * 1024) + "-->");
            Assert.IsNull(SolutionLoader.ArtifactsObjDirectory(project), "a file over 1 MiB is refused");

            File.WriteAllText(props, "<Project><PropertyGroup Condition=\"'$(CI)' == 'true'\"><UseArtifactsOutput>true</UseArtifactsOutput>"
                + "<ArtifactsPath>$(MSBuildThisFileDirectory)out</ArtifactsPath></PropertyGroup></Project>");
            Assert.IsNull(SolutionLoader.ArtifactsObjDirectory(project), "a conditional setting is not a literal");
        }
        finally
        {
            Directory.Delete(repo, recursive: true);
        }
    }

    [TestMethod]
    public void ArtifactsObjDirectory_NeverReadsAPropsFileOutsideTheCheckout()
    {
        var outer = Path.Combine(Path.GetTempPath(), "ArtifactsOuter-" + Guid.NewGuid().ToString("N"));
        var repo = Path.Combine(outer, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var project = Path.Combine(repo, "A", "A.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        try
        {
            File.WriteAllText(Path.Combine(outer, "Directory.Build.props"),
                "<Project><PropertyGroup><UseArtifactsOutput>true</UseArtifactsOutput>"
                + "<ArtifactsPath>$(MSBuildThisFileDirectory)out</ArtifactsPath></PropertyGroup></Project>");
            Assert.IsNull(SolutionLoader.ArtifactsObjDirectory(project));
        }
        finally
        {
            Directory.Delete(outer, recursive: true);
        }
    }

    [TestMethod]
    public void ReadRestoreWarnings_DefaultLocationIsReadUnconditionally_MovedLocationNeedsTheRecordedProject()
    {
        var repo = NewRepo("AssetsDefault");
        var a = Path.Combine(repo, "A", "A.csproj");
        var obj = Path.Combine(repo, "A", "obj");
        Directory.CreateDirectory(obj);
        try
        {
            File.WriteAllText(Path.Combine(obj, "project.assets.json"), AssetsJson(Path.Combine(repo, "elsewhere", "Z.csproj"), "Warning"));
            CollectionAssert.AreEqual(new[] { "Feed was unauthorized." }, SolutionLoader.ReadRestoreWarnings(a).ToArray(),
                "the default location is read whatever project it records, as before");

            File.Delete(Path.Combine(obj, "project.assets.json"));
            var moved = Path.Combine(repo, "moved");
            Directory.CreateDirectory(moved);
            File.WriteAllText(Path.Combine(moved, "project.assets.json"), AssetsJson(Path.Combine(repo, "elsewhere", "Z.csproj"), "Warning"));
            Assert.AreEqual(0, SolutionLoader.ReadRestoreWarnings(a, [Path.Combine(moved, "A.dll")]).Count);
        }
        finally
        {
            Directory.Delete(repo, recursive: true);
        }
    }

    [TestMethod]
    public void ReadRestoreWarnings_FindsAnAssetsFileAboveTheLoadedIntermediateOutput()
    {
        var a = Abs("ReplayMoved-" + Guid.NewGuid().ToString("N") + "/src/A", "A.csproj");
        var repo = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(a)!, "..", ".."));
        var moved = Path.Combine(repo, "build", "intermediate", "A");
        Directory.CreateDirectory(Path.Combine(moved, "debug"));
        try
        {
            File.WriteAllText(Path.Combine(moved, "project.assets.json"), AssetsJson(a, "Warning"));
            var output = new[] { Path.Combine(moved, "debug", "A.dll") };
            Assert.AreEqual(0, SolutionLoader.ReadRestoreWarnings(a).Count, "nothing at the default location");
            CollectionAssert.AreEqual(new[] { "Feed was unauthorized." }, SolutionLoader.ReadRestoreWarnings(a, output).ToArray());
        }
        finally
        {
            Directory.Delete(repo, recursive: true);
        }
    }

    [TestMethod]
    public void ReadRestoreWarnings_ExcludesAMessageAlsoRecordedAtAnotherLevel()
    {
        var a = Abs("ReplayLevels-" + Guid.NewGuid().ToString("N"), "A.csproj");
        var obj = Path.Combine(Path.GetDirectoryName(a)!, "obj");
        Directory.CreateDirectory(obj);
        try
        {
            File.WriteAllText(Path.Combine(obj, "project.assets.json"), """
                {"version":3,"logs":[
                  {"code":"NU1801","level":"Warning","message":"Only a warning."},
                  {"code":"NU1801","level":"Warning","message":"Both levels."},
                  {"code":"NU1301","level":"Error","message":"Both levels."},
                  {"level":"Warning"},
                  {"message":"No level."},
                  "not an object"
                ]}
                """);

            CollectionAssert.AreEquivalent(new[] { "Only a warning." }, SolutionLoader.ReadRestoreWarnings(a).ToArray());
            File.WriteAllText(Path.Combine(obj, "project.assets.json"), "{ not json");
            Assert.AreEqual(0, SolutionLoader.ReadRestoreWarnings(a).Count, "an unreadable assets file reclassifies nothing");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(a)!, recursive: true);
        }
    }

    [TestMethod]
    public void PresentProjectWithDocuments_IsDegraded_WhenAFailureNamesIt()
    {
        var a = Abs("A", "A.csproj");
        var solution = SolutionWith((a, withDocument: true));
        var failures = new[] { new SolutionLoader.LoadFailure(null, null, $"warning about {a}") };

        var result = SolutionLoader.ReconcileLoads([a], solution, failures, [], null);

        Assert.AreEqual(0, result.SkippedProjects.Count);
        Assert.AreEqual(1, result.DegradedProjects.Count,
            "a failure is not a warning; surviving content must not erase failed evaluation");
    }

    [TestMethod]
    public void EmptyStubNamedByFullPathFailure_IsSkipped()
    {
        var a = Abs("A", "A.csproj");
        var solution = SolutionWith((a, withDocument: false));
        var failures = new[] { new SolutionLoader.LoadFailure(null, null, $"Msbuild failed when processing the file '{a}'") };

        var skipped = SolutionLoader.ReconcileLoads([a], solution, failures, [], null).SkippedProjects;

        Assert.AreEqual(1, skipped.Count);
        Assert.AreEqual(Path.GetFullPath(a), Path.GetFullPath(skipped[0].ProjectPath));
        StringAssert.Contains(skipped[0].Reason, "Msbuild failed");
    }

    [TestMethod]
    public void ValidEmptyProject_WithNoFailure_IsNotSkipped()
    {
        var a = Abs("A", "A.csproj");
        var solution = SolutionWith((a, withDocument: false));

        var skipped = SolutionLoader.ReconcileLoads(
            [a], solution, Array.Empty<SolutionLoader.LoadFailure>(), [], null).SkippedProjects;

        Assert.AreEqual(0, skipped.Count,
            "a legitimately empty project with no failure diagnostic must not be reported skipped");
    }

    [TestMethod]
    public void ProjectAbsentFromSolution_IsSkipped()
    {
        var a = Abs("A", "A.csproj");
        var b = Abs("B", "B.csproj");
        var solution = SolutionWith((a, withDocument: true)); // b never loaded

        var skipped = SolutionLoader.ReconcileLoads(
            [a, b], solution, Array.Empty<SolutionLoader.LoadFailure>(), [], null).SkippedProjects;

        Assert.AreEqual(1, skipped.Count);
        Assert.AreEqual(Path.GetFullPath(b), Path.GetFullPath(skipped[0].ProjectPath));
    }

    [TestMethod]
    public void FailureNamingOnlyASharedFileName_IsNotMisattributedToASibling()
    {
        // Two projects share the file name Build.csproj; a failure that mentions only that file name
        // cannot be pinned to one of them, so neither may be reported skipped (refusing the ambiguous
        // file-name fallback), rather than blaming the wrong sibling.
        var one = Abs("one", "Build.csproj");
        var two = Abs("two", "Build.csproj");
        var solution = SolutionWith((one, withDocument: false), (two, withDocument: false));
        var failures = new[] { new SolutionLoader.LoadFailure(null, null, "The project file Build.csproj could not be loaded") };

        var result = SolutionLoader.ReconcileLoads([one, two], solution, failures, [], null);
        var skipped = result.SkippedProjects;

        Assert.AreEqual(0, skipped.Count,
            "a diagnostic naming only a shared file name must not be misattributed to a sibling project");
        Assert.AreEqual(1, result.UnattributedFailureCount, "the unresolved failure still makes coverage partial");
    }

    [TestMethod]
    public void TypedOwningProjectPath_AttributesExactly_AcrossSharedFileNames()
    {
        // Same shared-file-name shape, but this time the failure carries the typed owning-project path,
        // so exactly the failing sibling is reported skipped — not both, not the wrong one.
        var one = Abs("one", "Build.csproj");
        var two = Abs("two", "Build.csproj");
        var solution = SolutionWith((one, withDocument: false), (two, withDocument: false));
        var failures = new[]
        {
            new SolutionLoader.LoadFailure(null, Path.GetFullPath(one), "The project file could not be loaded")
        };

        var skipped = SolutionLoader.ReconcileLoads([one, two], solution, failures, [], null).SkippedProjects;

        Assert.AreEqual(1, skipped.Count);
        Assert.AreEqual(Path.GetFullPath(one), Path.GetFullPath(skipped[0].ProjectPath));
    }

    [TestMethod]
    public void MultiTargetedProject_OneVariantLoaded_ReportsTheFailedStubAndDegradedContent()
    {
        var lib = Abs("Lib", "Lib.csproj");
        var solution = SolutionWith((lib, withDocument: false), (lib, withDocument: true));
        var failures = new[] { new SolutionLoader.LoadFailure(null, Path.GetFullPath(lib), "one target failed") };

        var result = SolutionLoader.ReconcileLoads([lib], solution, failures, [], null);

        Assert.AreEqual(1, result.SkippedProjects.Count);
        Assert.AreEqual(1, result.DegradedProjects.Count, "a path-only failure cannot prove the surviving variant healthy");
    }

    [TestMethod]
    public void MultiTargetedProject_AllVariantsEmptyAndFailed_IsSkipped()
    {
        var lib = Abs("Lib", "Lib.csproj");
        var solution = SolutionWith((lib, withDocument: false), (lib, withDocument: false));
        var failures = new[] { new SolutionLoader.LoadFailure(null, Path.GetFullPath(lib), "all targets failed to load") };

        var skipped = SolutionLoader.ReconcileLoads([lib], solution, failures, [], null).SkippedProjects;

        Assert.AreEqual(1, skipped.Count);
        Assert.AreEqual(Path.GetFullPath(lib), Path.GetFullPath(skipped[0].ProjectPath));
    }

    [TestMethod]
    public void TypedProjectId_ResolvedLate_AttributesAnEmptyStub()
    {
        // The failure carries only a ProjectId (path unresolved at event time); ReconcileSkipped must
        // resolve it against the final solution and attribute the empty stub as skipped.
        var a = Abs("A", "A.csproj");
        var (solution, projectId) = SolutionWithIds((a, withDocument: false));
        var failures = new[] { new SolutionLoader.LoadFailure(projectId, null, "The project file could not be loaded") };

        var skipped = SolutionLoader.ReconcileLoads([a], solution, failures, [], null).SkippedProjects;

        Assert.AreEqual(1, skipped.Count);
        Assert.AreEqual(Path.GetFullPath(a), Path.GetFullPath(skipped[0].ProjectPath));
    }

    [TestMethod]
    public void TypedFailureForOneProject_MentioningASibling_DoesNotSkipTheSibling()
    {
        // Project A's diagnostic is typed to A but its MESSAGE also names B.csproj (e.g. a missing
        // reference). B loaded as a valid empty project with no failure of its own, so it must NOT be
        // marked skipped merely because A's message mentions it — a typed failure is attributable only to
        // its own owning project, never to a sibling via message substring.
        var a = Abs("A", "A.csproj");
        var b = Abs("B", "B.csproj");
        var solution = SolutionWith((a, withDocument: true), (b, withDocument: false));
        var failures = new[]
        {
            new SolutionLoader.LoadFailure(null, Path.GetFullPath(a),
                "Project A.csproj could not resolve a reference to B.csproj")
        };

        var result = SolutionLoader.ReconcileLoads([a, b], solution, failures, [], null);
        var skipped = result.SkippedProjects;

        Assert.AreEqual(0, skipped.Count,
            "a typed failure owned by A must not mark sibling B skipped merely by naming it in the message");
        Assert.AreEqual(a, result.DegradedProjects.Single().ProjectPath);
    }

    [TestMethod]
    public void AVariantsOwnFailure_IsNotReplacedByAWholeLoadFailureThatReadsAsExclusionEvidence()
    {
        var a = Abs("A", "A.csproj");
        var built = BuildSolution([(a, false)]);
        const string own = "Msbuild failed when processing the file with message: a genuine failure";
        var noHost = $"Project '{a}': There is no application host available for the specified RuntimeIdentifier 'android-arm64'.";

        var result = SolutionLoader.ReconcileLoads([a], built.Solution,
            [new SolutionLoader.LoadFailure(built.ProjectIds[0], null, own), new SolutionLoader.LoadFailure(null, null, noHost)],
            [], null);

        Assert.AreEqual(own, result.SkippedProjects.Single().Reason);
    }

    private const string TransitiveWarning = "PackageReference X will not be pruned.";

    private static (LoadReconciliationProbe Probe, string Declared, string Transitive) RunTransitive(
        string assets, bool transitiveHasDocument, Func<string, string, SolutionLoader.LoadFailure[]>? failures = null)
    {
        var dir = "Transitive-" + Guid.NewGuid().ToString("N");
        var declared = Abs(dir + "/App", "App.csproj");
        var transitive = Abs(dir + "/Mcp", "Sextant.Mcp.csproj");
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(transitive)!, "obj"));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(transitive)!, "obj", "project.assets.json"), assets);
        try
        {
            var solution = SolutionWith((declared, true), (transitive, transitiveHasDocument));
            var list = failures?.Invoke(declared, transitive) ?? new[]
            {
                new SolutionLoader.LoadFailure(null, null,
                    $"Msbuild failed when processing the file '{transitive}' with message: {TransitiveWarning}")
            };
            var diagnostics = new List<string>();
            var result = SolutionLoader.ReconcileLoads([declared], solution, list, [], diagnostics.Add);
            return (new LoadReconciliationProbe(result, diagnostics), declared, transitive);
        }
        finally
        {
            Directory.Delete(Path.Combine(Root, dir), recursive: true);
        }
    }

    private sealed record LoadReconciliationProbe(SolutionLoader.LoadReconciliation Result, List<string> Diagnostics);

    [TestMethod]
    public void ATransitiveProjectsReplayedWarning_IsNotAFailureOfAnyProject()
    {
        var (probe, _, _) = RunTransitive(
            $$"""{"version":3,"logs":[{"level":"Warning","message":"{{TransitiveWarning}}"}]}""", true);

        Assert.AreEqual(0, probe.Result.DegradedProjects.Count);
        Assert.AreEqual(0, probe.Result.SkippedProjects.Count);
        Assert.AreEqual(0, probe.Result.UnattributedFailureCount);
        Assert.AreEqual(1, probe.Diagnostics.Count(d => d.Contains("replayed", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void ATransitiveProjectsReplayedWarning_AlsoRecordedAsAnError_IsKept()
    {
        var (probe, _, _) = RunTransitive(
            $$"""{"version":3,"logs":[{"level":"Warning","message":"{{TransitiveWarning}}"},{"level":"Error","message":"{{TransitiveWarning}}"}]}""", true);

        Assert.AreEqual(1, probe.Result.UnattributedFailureCount);
        Assert.AreEqual(0, probe.Diagnostics.Count(d => d.Contains("replayed", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void ATransitiveProjectThatLoadedNoDocuments_KeepsItsFailure()
    {
        var (probe, _, _) = RunTransitive(
            $$"""{"version":3,"logs":[{"level":"Warning","message":"{{TransitiveWarning}}"}]}""", false);

        Assert.AreEqual(1, probe.Result.UnattributedFailureCount);
        Assert.AreEqual(0, probe.Diagnostics.Count(d => d.Contains("replayed", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void ATransitiveProjectsReplayedWarning_TypedToTheDeclaredProject_IsStillNotThatProjectsFailure()
    {
        var (probe, _, _) = RunTransitive(
            $$"""{"version":3,"logs":[{"level":"Warning","message":"{{TransitiveWarning}}"}]}""", true,
            (declared, transitive) =>
            [
                new SolutionLoader.LoadFailure(null, Path.GetFullPath(declared),
                    $"Msbuild failed when processing the file '{transitive}' with message: {TransitiveWarning}")
            ]);

        Assert.AreEqual(0, probe.Result.DegradedProjects.Count);
        Assert.AreEqual(0, probe.Result.UnattributedFailureCount);
    }

    [TestMethod]
    public void APathOnlyFailure_IsNotAttributedToADeclaredProjectWhoseNameItMerelyEndsWith()
    {
        var mcp = Abs("Mcp", "Mcp.csproj");
        var solution = SolutionWith((mcp, true));
        var failures = new[]
        {
            new SolutionLoader.LoadFailure(null, null,
                $"Msbuild failed when processing the file '{Abs("Other", "Sextant.Mcp.csproj")}' with message: boom")
        };

        var result = SolutionLoader.ReconcileLoads([mcp], solution, failures, [], null);

        Assert.AreEqual(0, result.DegradedProjects.Count);
        Assert.AreEqual(1, result.UnattributedFailureCount);
        CollectionAssert.AreEqual(new[] { failures[0].Message }, result.UnattributedFailureMessages.ToArray());
    }

    [TestMethod]
    public void ANameFollowedByASentenceEndingPeriod_IsStillMentioned()
    {
        var a = Abs("A", "Foo.csproj");
        var solution = SolutionWith((a, withDocument: false));
        var failures = new[] { new SolutionLoader.LoadFailure(null, null, $"Unable to load {a}.") };

        var skipped = SolutionLoader.ReconcileLoads([a], solution, failures, [], null).SkippedProjects;

        Assert.AreEqual(1, skipped.Count);
    }

    [TestMethod]
    public void AFailureNamingAnUnloadedFile_IsNotReclassifiedAsItsTypedOwnersWarning()
    {
        var dir = "Typed-" + Guid.NewGuid().ToString("N");
        var declared = Abs(dir + "/App", "App.csproj");
        var owner = Abs(dir + "/Owner", "Owner.csproj");
        var unloaded = Abs(dir + "/Gone", "Gone.csproj");
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(owner)!, "obj"));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(owner)!, "obj", "project.assets.json"),
            $$"""{"version":3,"logs":[{"level":"Warning","message":"{{TransitiveWarning}}"}]}""");
        try
        {
            var solution = SolutionWith((declared, true), (owner, true));
            var failures = new[]
            {
                new SolutionLoader.LoadFailure(null, Path.GetFullPath(owner),
                    $"Msbuild failed when processing the file '{unloaded}' with message: {TransitiveWarning}")
            };

            var result = SolutionLoader.ReconcileLoads([declared], solution, failures, [], null);

            Assert.AreEqual(1, result.UnattributedFailureCount);
        }
        finally
        {
            Directory.Delete(Path.Combine(Root, dir), recursive: true);
        }
    }

    [TestMethod]
    public void AReplayedWarning_IsKeptWhenTheTypedVariantOrAnyVariantHasNoDocuments()
    {
        var dir = "Variants-" + Guid.NewGuid().ToString("N");
        var declared = Abs(dir + "/App", "App.csproj");
        var transitive = Abs(dir + "/Mcp", "Mcp.csproj");
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(transitive)!, "obj"));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(transitive)!, "obj", "project.assets.json"),
            $$"""{"version":3,"logs":[{"level":"Warning","message":"{{TransitiveWarning}}"}]}""");
        try
        {
            var built = BuildSolution([(declared, true), (transitive, true), (transitive, false)]);
            var message = $"Msbuild failed when processing the file '{transitive}' with message: {TransitiveWarning}";

            var typed = SolutionLoader.ReconcileLoads([declared], built.Solution,
                [new SolutionLoader.LoadFailure(built.ProjectIds[2], null, message)], [], null);
            var untyped = SolutionLoader.ReconcileLoads([declared], built.Solution,
                [new SolutionLoader.LoadFailure(null, null, message)], [], null);
            var typedHealthy = SolutionLoader.ReconcileLoads([declared], built.Solution,
                [new SolutionLoader.LoadFailure(built.ProjectIds[1], null, message)], [], null);

            Assert.AreEqual(1, typed.UnattributedFailureCount);
            Assert.AreEqual(1, untyped.UnattributedFailureCount);
            Assert.AreEqual(0, typedHealthy.UnattributedFailureCount);
        }
        finally
        {
            Directory.Delete(Path.Combine(Root, dir), recursive: true);
        }
    }

    private static string Abs(string dir, string file) => Path.Combine(Root, dir, file);

    private static Solution SolutionWith(params (string Path, bool WithDocument)[] projects) =>
        BuildSolution(projects).Solution;

    private static (Solution Solution, ProjectId FirstId) SolutionWithIds(
        params (string Path, bool WithDocument)[] projects)
    {
        var built = BuildSolution(projects);
        return (built.Solution, built.ProjectIds[0]);
    }

    private static (Solution Solution, List<ProjectId> ProjectIds) BuildSolution(
        (string Path, bool WithDocument)[] projects)
    {
        var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;
        var ids = new List<ProjectId>();
        foreach (var (path, withDocument) in projects)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            var projectId = ProjectId.CreateNewId();
            ids.Add(projectId);
            var documents = withDocument
                ? new[]
                {
                    DocumentInfo.Create(
                        DocumentId.CreateNewId(projectId), "Class1.cs",
                        filePath: Path.Combine(Path.GetDirectoryName(path)!, "Class1.cs"))
                }
                : Array.Empty<DocumentInfo>();
            var info = ProjectInfo.Create(
                projectId, VersionStamp.Create(), name, name, LanguageNames.CSharp,
                filePath: path, documents: documents);
            solution = solution.AddProject(info);
        }
        return (solution, ids);
    }
}

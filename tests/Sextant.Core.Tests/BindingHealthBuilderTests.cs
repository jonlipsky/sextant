using Sextant.Core;

namespace Sextant.Core.Tests;

/// <summary>
/// The binding-health threshold, merge and wording that turn per-project unbound counts into the coverage verdict.
/// </summary>
[TestClass]
public class BindingHealthBuilderTests
{
    private static readonly SnapshotCoverage Complete = new() { Verdict = SnapshotCoverageVerdict.Complete };

    private static ProjectBindingCounts Counts(string project, long examined, long unbound, string? tfm = null,
        long invocations = 0, long candidates = 0) =>
        new(project, tfm, examined, unbound, invocations, candidates);

    [TestMethod]
    public void UnboundNameSamples_RankMergedCountsAndCapNamesAndLocations()
    {
        var locations = Enumerable.Range(1, 8).Select(line => $"Source.cs:{line}").ToArray();
        var first = Counts("App.csproj", 1000, 100) with
        {
            UnboundNameSamples = Enumerable.Range(0, 30)
                .Select(i => new UnboundNameSample($"Missing{i:D2}", 2, locations))
                .Append(new UnboundNameSample("Frequent", 1, ["Source.cs:1"]))
        };
        var second = Counts("App.csproj", 100, 3) with
        {
            UnboundNameSamples = [new("Frequent", 3, ["Source.cs:1", "Other.cs:2"])]
        };
        var health = BindingHealthBuilder.Build([first, second, second with { Project = "Small.csproj" }]);
        var samples = health.Projects[0].UnboundNameSamples!;
        Assert.HasCount(20, samples);
        Assert.AreEqual("Frequent", samples[0].Name);
        Assert.AreEqual(4L, samples[0].Count);
        CollectionAssert.AreEqual(new[] { "Source.cs:1", "Other.cs:2" }, samples[0].Locations.ToArray());
        Assert.AreEqual("Missing00", samples[1].Name);
        Assert.AreEqual("Missing18", samples[^1].Name);
        Assert.HasCount(3, samples[1].Locations);
        Assert.IsNull(health.Projects[1].UnboundNameSamples);
        StringAssert.Contains(BindingHealthBuilder.Apply(Complete, health).Reasons.Single(),
            "Frequent ×4 (Source.cs:1, Other.cs:2)");
    }

    [TestMethod]
    [DataRow(10_000L, 24L, false, DisplayName = "below the absolute floor")]
    [DataRow(10_000L, 25L, false, DisplayName = "below the ratio")]
    [DataRow(10_000L, 50L, true, DisplayName = "at both")]
    [DataRow(100L, 25L, true, DisplayName = "small project, many unbound")]
    [DataRow(0L, 30L, true, DisplayName = "nothing examined")]
    public void IsDegraded_NeedsBothTheFloorAndTheRatio(long examined, long unbound, bool degraded) =>
        Assert.AreEqual(degraded, BindingHealthBuilder.IsDegraded(examined, unbound));

    [TestMethod]
    public void Build_SumsTotals_ListsOnlySymptomaticProjects_WorstFirst()
    {
        var health = BindingHealthBuilder.Build(
        [
            Counts("src/Clean/Clean.csproj", 1000, 0),
            Counts("src/Few/Few.csproj", 1000, 3, invocations: 1, candidates: 2),
            Counts("src/Bad/Bad.csproj", 2000, 400, invocations: 90, candidates: 180),
        ]);

        Assert.AreEqual(4000L, health.NamesExamined);
        Assert.AreEqual(403L, health.UnboundNames);
        Assert.AreEqual(91L, health.UnboundInvocations);
        Assert.AreEqual(182L, health.CandidateOccurrences);
        Assert.AreEqual(1, health.ProjectsDegraded);
        CollectionAssert.AreEqual(new[] { "src/Bad/Bad.csproj", "src/Few/Few.csproj" },
            health.Projects.Select(p => p.Project).ToArray(), "worst first; clean projects are not listed");
        Assert.IsTrue(health.Projects[0].Degraded);
        Assert.IsFalse(health.Projects[1].Degraded);
    }

    [TestMethod]
    public void Build_MergesVersionsOfOneProjectAndFramework_AndTreatsAnEmptyFrameworkAsNone()
    {
        var health = BindingHealthBuilder.Build(
        [
            Counts("src/A/A.csproj", 100, 10, tfm: ""),
            Counts("src/A/A.csproj", 100, 20, tfm: null),
            Counts("src/A/A.csproj", 100, 5, tfm: "net9.0"),
        ]);

        Assert.AreEqual(2, health.Projects.Count);
        var single = health.Projects.Single(p => p.TargetFramework is null);
        Assert.AreEqual(30L, single.UnboundNames);
        Assert.IsTrue(single.Degraded, "30 of 200 crosses the threshold once merged");
        Assert.AreEqual(5L, health.Projects.Single(p => p.TargetFramework == "net9.0").UnboundNames);
    }

    [TestMethod]
    public void Build_CapsTheListedProjects_ButCountsEveryDegradedOne()
    {
        var projects = Enumerable.Range(0, BindingHealth.MaxProjects + 10)
            .Select(i => Counts($"src/P{i:D2}/P{i:D2}.csproj", 1000, 100 + i));

        var health = BindingHealthBuilder.Build(projects);

        Assert.AreEqual(BindingHealth.MaxProjects, health.Projects.Count);
        Assert.AreEqual(BindingHealth.MaxProjects + 10, health.ProjectsDegraded);
        Assert.AreEqual("src/P34/P34.csproj", health.Projects[0].Project, "the worst project leads");
    }

    [TestMethod]
    public void Build_ListsALoadIssueForAProjectThatWasNotIndexed()
    {
        var health = BindingHealthBuilder.Build(
            [Counts("src/A/A.csproj", 100, 0)],
            new Dictionary<string, string>
            {
                ["src/A/A.csproj"] = "restore: a package source was unreachable",
                ["src/B/B.csproj"] = "restore: package(s) not found: X"
            });

        Assert.AreEqual("restore: a package source was unreachable",
            health.Projects.Single(p => p.Project == "src/A/A.csproj").LoadIssue,
            "a clean project with a load issue is still listed");
        Assert.AreEqual("restore: package(s) not found: X",
            health.Projects.Single(p => p.Project == "src/B/B.csproj").LoadIssue);
        Assert.AreEqual(0, health.ProjectsDegraded, "a load issue alone does not degrade the verdict");
    }

    [TestMethod]
    public void Apply_WithNoDegradedProject_AttachesHealthAndKeepsTheVerdict()
    {
        var health = BindingHealthBuilder.Build([Counts("src/A/A.csproj", 1000, 3)]);

        var result = BindingHealthBuilder.Apply(Complete, health);

        Assert.AreEqual(SnapshotCoverageVerdict.Complete, result.Verdict);
        Assert.AreEqual(0, result.Reasons.Count);
        Assert.AreSame(health, result.Binding);
    }

    [TestMethod]
    public void Apply_WithDegradedProjects_MakesItPartial_AndNamesTheWorstFive()
    {
        var projects = Enumerable.Range(0, 7)
            .Select(i => Counts($"src/P{i}/P{i}.csproj", 1000, 100 - i, tfm: i == 0 ? "net10.0" : null));
        var existing = Complete with { Verdict = SnapshotCoverageVerdict.Partial, Reasons = ["Submodule 'x' is missing."] };

        var result = BindingHealthBuilder.Apply(existing, BindingHealthBuilder.Build(projects));

        Assert.AreEqual(SnapshotCoverageVerdict.Partial, result.Verdict);
        Assert.AreEqual("Submodule 'x' is missing.", result.Reasons[0], "existing reasons are kept first");
        Assert.AreEqual(
            "Code in 7 project(s) did not fully compile on the indexer, so references and calls inside them may be " +
            "missing (src/P0/P0.csproj (net10.0): 100 unbound name(s); src/P1/P1.csproj: 99 unbound name(s); " +
            "src/P2/P2.csproj: 98 unbound name(s); src/P3/P3.csproj: 97 unbound name(s); " +
            "src/P4/P4.csproj: 96 unbound name(s); +2 more). Calls that failed to bind are kept as candidate matches.",
            result.Reasons[1]);
    }

    private static ProjectExclusion Platform(string project, string tfm)
        => new(project, tfm, ProjectExclusionReason.PlatformUnavailable, "android; workload_missing");

    [TestMethod]
    public void Apply_DegradedPlatformVersion_WithNoMatchingExclusion_IsAGap()
    {
        var health = BindingHealthBuilder.Build(
            [Counts("src/Droid/Droid.csproj", 4000, 3126, tfm: "net10.0-android")]);
        var result = BindingHealthBuilder.Apply(Complete, health);

        Assert.AreEqual(SnapshotCoverageVerdict.Partial, result.Verdict);
        Assert.AreEqual(1, health.ProjectsDegraded);
        Assert.IsFalse(health.Projects.Single().Excluded);
    }

    [TestMethod]
    public void Apply_DegradedPlatformVersion_WithItsExclusion_IsKeptAndMarkedExcluded_ButIsNotAGap()
    {
        var health = BindingHealthBuilder.Build(
            [Counts("src/Droid/Droid.csproj", 4000, 3126, tfm: "net10.0-android")],
            exclusions: [Platform("src/Droid/Droid.csproj", "net10.0-android")]);
        var result = BindingHealthBuilder.Apply(Complete, health);

        Assert.AreEqual(SnapshotCoverageVerdict.Complete, result.Verdict);
        Assert.AreEqual(0, result.Reasons.Count);
        Assert.AreEqual(0, health.ProjectsDegraded);
        var entry = health.Projects.Single();
        Assert.IsTrue(entry.Degraded);
        Assert.IsTrue(entry.Excluded);
    }

    [TestMethod]
    public void Apply_ASiblingVersionsExclusion_DoesNotCoverAnotherVersion()
    {
        var health = BindingHealthBuilder.Build(
            [Counts("src/Droid/Droid.csproj", 4000, 3126, tfm: "net10.0")],
            exclusions: [Platform("src/Droid/Droid.csproj", "net10.0-android")]);

        Assert.AreEqual(SnapshotCoverageVerdict.Partial, BindingHealthBuilder.Apply(Complete, health).Verdict);
    }

    [TestMethod]
    public void Build_MoreThanTheListCapOfExclusions_StillExcludesTheLastVersion()
    {
        var exclusions = Enumerable.Range(0, SnapshotCoverage.MaxExclusions + 1)
            .Select(i => Platform($"src/P{i:D3}/P{i:D3}.csproj", "net10.0-android")).ToList();
        var last = exclusions[^1];
        var health = BindingHealthBuilder.Build([Counts(last.Project, 4000, 3126, tfm: last.TargetFramework)], exclusions: exclusions);

        Assert.AreEqual(0, health.ProjectsDegraded);
        Assert.IsTrue(health.Projects.Single().Excluded);
    }

    [TestMethod]
    public void Apply_DegradedPlainVersion_StillMakesItPartial_NamingOnlyIt()
    {
        var health = BindingHealthBuilder.Build(
        [
            Counts("src/Droid/Droid.csproj", 4000, 3126, tfm: "net10.0-android"),
            Counts("src/Lib/Lib.csproj", 4000, 900, tfm: "net10.0"),
        ], exclusions: [Platform("src/Droid/Droid.csproj", "net10.0-android")]);
        var result = BindingHealthBuilder.Apply(Complete, health);

        Assert.AreEqual(SnapshotCoverageVerdict.Partial, result.Verdict);
        Assert.AreEqual(1, health.ProjectsDegraded);
        StringAssert.Contains(result.Reasons[0], "src/Lib/Lib.csproj");
        Assert.IsFalse(result.Reasons[0].Contains("Droid", StringComparison.Ordinal), result.Reasons[0]);
    }

    [TestMethod]
    public void Apply_DegradedVersionListedInTheCoverageExclusions_IsNotAGap()
    {
        var health = BindingHealthBuilder.Build(
            [Counts("src/Old/Old.csproj", 1000, 500)],
            exclusions: [new ProjectExclusion("src/Old/Old.csproj", null, ProjectExclusionReason.LegacyProjectFormat)]);
        var result = BindingHealthBuilder.Apply(Complete, health);

        Assert.AreEqual(SnapshotCoverageVerdict.Complete, result.Verdict);
        Assert.IsTrue(health.Projects.Single().Excluded);
    }

    [TestMethod]
    public void Build_ANullFrameworkExclusion_CoversOnlyANullFrameworkVersion()
    {
        var exclusions = new[] { new ProjectExclusion("src/Old/Old.csproj", null, ProjectExclusionReason.LegacyProjectFormat) };
        var health = BindingHealthBuilder.Build(
            [Counts("src/Old/Old.csproj", 1000, 500, tfm: "net10.0")], exclusions: exclusions);

        Assert.IsFalse(health.Projects.Single().Excluded);
    }

    [TestMethod]
    public void Apply_SubmoduleVersionExcludedByItsCheckoutPath_IsNotAGap_ThoughListedByItsOwnPath()
    {
        var counts = new ProjectBindingCounts(
            "src/Droid/Droid.csproj", "net10.0-android", 4000, 3126, 0, 0, "external/Sub/src/Droid/Droid.csproj");
        var health = BindingHealthBuilder.Build(
            [counts], exclusions: [Platform("external/Sub/src/Droid/Droid.csproj", "net10.0-android")]);

        Assert.AreEqual(SnapshotCoverageVerdict.Complete, BindingHealthBuilder.Apply(Complete, health).Verdict);
        Assert.AreEqual("src/Droid/Droid.csproj", health.Projects.Single().Project, "reports keep the project's own path");
        Assert.IsTrue(health.Projects.Single().Excluded);
    }

    [TestMethod]
    public void Apply_RootProjectSharingASubmodulesRelativePath_IsStillAGap()
    {
        var submodule = new ProjectBindingCounts(
            "src/Droid/Droid.csproj", "net10.0-android", 4000, 3126, 0, 0, "external/Sub/src/Droid/Droid.csproj");
        var root = Counts("src/Droid/Droid.csproj", 4000, 3126, tfm: "net10.0-android");

        var rootExcluded = BindingHealthBuilder.Build(
            [submodule], exclusions: [Platform("src/Droid/Droid.csproj", "net10.0-android")]);
        Assert.IsFalse(rootExcluded.Projects.Single().Excluded, "the root project's exclusion never covers the submodule's version");

        var submoduleExcluded = BindingHealthBuilder.Build(
            [root], exclusions: [Platform("external/Sub/src/Droid/Droid.csproj", "net10.0-android")]);
        var result = BindingHealthBuilder.Apply(Complete, submoduleExcluded);
        Assert.AreEqual(SnapshotCoverageVerdict.Partial, result.Verdict);
    }

    [TestMethod]
    public void Build_LoadIssue_IsMatchedByTheCheckoutPath()
    {
        var counts = new ProjectBindingCounts("src/X/X.csproj", "net10.0", 100, 0, 0, 0, "external/Sub/src/X/X.csproj");
        var health = BindingHealthBuilder.Build(
            [counts], new Dictionary<string, string> { ["external/Sub/src/X/X.csproj"] = "restore failed", ["src/X/X.csproj"] = "root" });

        Assert.AreEqual("restore failed", health.Projects.Single(p => p.TargetFramework == "net10.0").LoadIssue);
    }
}

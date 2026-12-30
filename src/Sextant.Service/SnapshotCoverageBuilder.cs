using Sextant.Core;
using Sextant.Indexer;
using Sextant.Service.Restore;
using Sextant.Store;

namespace Sextant.Service;

/// <summary>
/// Computes a checkout's <see cref="SnapshotCoverage"/> and the per-gap diagnostics that explain it (issue
/// #119). Pure over its inputs — the solution selection, the multi-solution load, and a file-system
/// inventory of the checkout — so the verdict is deterministic for a given commit and unit-testable
/// without MSBuild.
/// <para>
/// The verdict is PARTIAL whenever the published snapshot does not cover the whole checkout: a discovered
/// solution was left unselected (defensive — the no-config default selects the union of every discovered
/// solution, issue #124, so this is empty unless a future selector narrows again), a configured solution
/// was unusable, a project/TFM evaluation failed, a selected solution could not be fully read, no expected project
/// loaded, a declared submodule is not populated, or the checkout scan failed. On-disk projects outside every
/// selected solution are notes, not gaps. Each gap is also recorded as a warning diagnostic, so a partial
/// snapshot is never silent.
/// </para>
/// <para>
/// <see cref="BuildProviders"/> applies the same idea to each Phase-12 provider snapshot (issue #162), scoped
/// to that provider's submodule subtree: it is partial when a provider project was skipped or left
/// unreached, when the provider's own solutions were not (all) the selection basis, when a nested submodule
/// is unpopulated, or when the scan was incomplete.
/// </para>
/// </summary>
public static class SnapshotCoverageBuilder
{
    // A pack replaces missing workload references only. Keep independent evaluation failures visible.
    private static bool HasRemainingFailure(DegradedProject project) =>
        !PlatformReferencePacks.IsWorkloadFailure(project.Reason)
        || project.FailureMessages.Any(message => !PlatformReferencePacks.IsWorkloadFailure(message));

    /// <summary>Caps per-item diagnostics of one kind so a huge monorepo cannot flood the job ledger.</summary>
    internal const int MaxItemDiagnosticsPerKind = 200;

    /// <summary>Caps how many items a single coverage REASON names, keeping the persisted record compact.</summary>
    internal const int MaxNamedInReason = 10;

    /// <summary>The checkout facts coverage is computed over, gathered without running git or MSBuild.</summary>
    public sealed record Inventory(
        IReadOnlyList<string> ProjectFilesOnDisk,
        IReadOnlyList<DeclaredSubmodule> Submodules,
        IReadOnlyList<string>? ScanErrors = null)
    {
        /// <summary>
        /// The solution files (full paths) found under the checkout's POPULATED submodules — the Phase-12
        /// providers' OWN solutions (issue #162), whether or not the parent's selection chose them. Null when
        /// not scanned (then a provider is judged as if it declared no solution).
        /// </summary>
        public IReadOnlyList<string>? SubmoduleSolutionFiles { get; init; }

        public static Inventory Scan(string checkoutDir)
        {
            var errors = new List<string>();
            var projects = CheckoutInventory.FindProjectFiles(checkoutDir, errors);
            var submodules = CheckoutInventory.FindDeclaredSubmodules(checkoutDir, errors);
            return new Inventory(projects, submodules, errors)
            {
                SubmoduleSolutionFiles = ScanSubmoduleSolutions(checkoutDir, submodules, errors)
            };
        }

        // Walks only the OUTERMOST populated submodules (a nested one lies inside its parent's walk), so a
        // checkout without submodules pays nothing. The project walk already covered these directories, so an
        // I/O error it reported is not counted twice.
        private static IReadOnlyList<string> ScanSubmoduleSolutions(
            string checkoutDir, IReadOnlyList<DeclaredSubmodule> submodules, List<string> errors)
        {
            var root = Path.GetFullPath(checkoutDir);
            var populated = submodules.Where(s => s.Populated).Select(s => s.Path).ToList();
            var solutions = new List<string>();
            var walkErrors = new List<string>();
            foreach (var path in populated)
            {
                if (populated.Any(outer => path.StartsWith(outer + "/", StringComparison.Ordinal)))
                    continue;
                solutions.AddRange(CheckoutInventory.FindSolutionFiles(Path.Combine(root, path), walkErrors));
            }
            foreach (var error in walkErrors)
                if (!errors.Contains(error))
                    errors.Add(error);
            return solutions.Distinct(CheckoutInventory.PathComparer).OrderBy(s => s, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>The computed coverage plus the diagnostics that explain every gap it records.</summary>
    public sealed record Result(
        SnapshotCoverage Coverage, IReadOnlyList<ProjectOutcome> Diagnostics,
        IReadOnlyList<ProjectExclusion>? Exclusions = null, ProjectVersionIndex? Versions = null);

    public static Result Build(
        string checkoutDir, CheckoutResolution resolution, MultiSolutionLoadResult load, Inventory inventory,
        IReadOnlyList<SdkPinOverride>? sdkPinOverrides = null, IReadOnlyList<PlatformRepair>? platformRepairs = null,
        IReadOnlyList<PackageRestoreProjectIssue>? restoreIssues = null, bool packageRestoreClean = false,
        PackageRestoreOutcome? restore = null)
    {
        var comparer = CheckoutInventory.PathComparer;
        var reasons = new List<string>();
        var diagnostics = new List<ProjectOutcome>();

        var totalLoaded = load.Solutions.Sum(c => c.LoadedProjectCount);
        var unreadableSolutions = load.Solutions.Count(c => !c.IsReadable);

        // Every project file the index actually accounts for: declared by a selected solution, or pulled
        // into the workspace by the load (e.g. a ProjectReference outside every selected solution). Physical
        // paths, so the per-TFM Roslyn projects of one multi-targeted file count once.
        var loadedFiles = UsableFiles(load, comparer);
        var accounted = new HashSet<string>(load.DeclaredProjects.Select(Path.GetFullPath), comparer);
        accounted.UnionWith(loadedFiles);
        var unreferenced = inventory.ProjectFilesOnDisk
            .Where(p => !accounted.Contains(Path.GetFullPath(p)))
            .ToList();
        var unpopulated = inventory.Submodules.Where(s => !s.Populated).ToList();
        var scanErrors = inventory.ScanErrors ?? [];

        // Project versions this worker structurally cannot build, with the evidence, are exclusions (issue #351);
        // everything else stays a gap.
        var excluded = new List<ProjectExclusion>();
        var unpopulatedDirs = unpopulated.Select(s => Path.GetFullPath(Path.Combine(checkoutDir, s.Path))).ToList();
        var packBound = load.PlatformPackBindings
            .Select(b => (Path.GetFullPath(b.ProjectPath), NormalizeTfm(b.TargetFramework)))
            .ToHashSet(new VersionKeyComparer(comparer));
        // Issue #352: the platform targets a restore repair left out of a project are excluded on that evidence, even
        // when the load reports nothing about them (a version that loaded against the reduced assets).
        bool RepairedLeftOut(string project, string? tfm)
            => platformRepairs?.Any(r => string.Equals(r.Project, project, StringComparison.Ordinal)
                   && r.LeftOut.Any(t => SameTargetPlatform(t, tfm))) == true;
        List<T> Exclude<T>(IReadOnlyList<T> versions, Func<T, string> file, Func<T, string?> tfm, Func<T, string?> reason)
        {
            var kept = new List<T>();
            foreach (var version in versions)
            {
                var path = file(version);
                var bound = packBound.Contains((Path.GetFullPath(path), NormalizeTfm(tfm(version))));
                if (bound)
                {
                    if (version is DegradedProject project && HasRemainingFailure(project))
                        kept.Add(version);
                    continue;
                }
                var key = ReasonPath(checkoutDir, path);
                if (ProjectExclusionClassifier.Classify(
                        key, tfm(version), path, reason(version),
                        unpopulatedSubmodules: unpopulatedDirs, checkoutRoot: checkoutDir,
                        restoreRepaired: RepairedLeftOut(key, tfm(version))) is { } exclusion)
                    excluded.Add(exclusion);
                else
                    kept.Add(version);
            }
            return kept;
        }
        var skippedProjects = Exclude(load.SkippedProjects, p => p.ProjectPath, p => p.TargetFramework, p => p.Reason);
        var degradedProjects = Exclude(load.DegradedProjects, p => p.ProjectPath, p => p.TargetFramework, p => p.Reason);
        var packBindings = load.PlatformPackBindings;
        var versionIndex = new ProjectVersionIndex(checkoutDir, load);
        // Issue #352: a project that failed to restore, that the load never saw (an unselected project another one
        // references), and whose file is provably not on disk. Only a project file that fails to load (MSB4025) or is
        // missing (MSB3202) is judged, by the same file evidence as a loaded version; no evidence leaves it a gap.
        foreach (var issue in restore?.Projects ?? restoreIssues ?? [])
        {
            if (versionIndex.VersionsOf(issue.Project).Count > 0 || issue.Codes.Count == 0
                || !issue.Codes.All(c => c is "MSB4025" or "MSB3202")
                || !issue.Project.Contains('/', StringComparison.Ordinal))
                continue;
            var full = Path.GetFullPath(Path.Combine(checkoutDir, issue.Project));
            if (ProjectExclusionClassifier.Classify(
                    issue.Project, null, full, string.Join(' ', issue.Messages.Values), false, unpopulatedDirs, checkoutDir) is { } missing)
            {
                excluded.Add(missing);
                versionIndex.AddUnloaded(issue.Project);
            }
        }
        foreach (var repair in platformRepairs ?? [])
            foreach (var tfm in versionIndex.VersionsOf(repair.Project))
                if (RepairedLeftOut(repair.Project, tfm)
                    && ProjectExclusionClassifier.Classify(repair.Project, tfm, string.Empty, null, restoreRepaired: true) is { } repaired)
                    excluded.Add(repaired);

        // Defensive invariant: the no-config default selects the UNION of every discovered solution (#124)
        // and an explicit config records no discovery, so this is empty today. It is still honored so that a
        // future narrowing selector can never silently hide an unselected solution.
        var notSelected = resolution.DiscoveredButNotSelected;
        if (notSelected.Count > 0)
        {
            var discovered = notSelected.Count + resolution.SelectedSolutions.Count;
            reasons.Add(
                $"{notSelected.Count} of {discovered} discovered solution(s) were not selected; their projects " +
                "are not indexed unless another selected solution declares them (list them in sextant.json " +
                "`solutions` to index them).");
            AddCapped(diagnostics, notSelected, s => new ProjectOutcome
            {
                Severity = JobDiagnosticSeverity.Warning,
                Code = "solution_not_selected",
                ProjectPath = RepoRelative(checkoutDir, s),
                Message = $"Solution '{RepoRelative(checkoutDir, s)}' was discovered but not selected for indexing."
            }, "solution_not_selected", "discovered solution(s) were not selected");
        }

        if (resolution.SkippedSolutions.Count > 0)
            reasons.Add($"{resolution.SkippedSolutions.Count} configured solution(s) could not be used.");

        if (skippedProjects.Count > 0)
        {
            // A project skipped because hostfxr could not resolve the SDK its global.json pins (issue #113) is
            // named as such, with the pin, so the operator sees the actionable cause rather than a generic skip
            // (its per-project detail is an `sdk_resolution_failed` diagnostic).
            var sdkSkips = skippedProjects
                .Select(s => (Skip: s, Ok: HostFxrSdkResolutionError.TryParse(s.Reason, out var e), Error: e))
                .Where(x => x.Ok)
                .ToList();
            var otherSkips = skippedProjects
                .Where(s => !HostFxrSdkResolutionError.TryParse(s.Reason, out _))
                .ToList();
            if (otherSkips.Count > 0)
            {
                // Name a bounded sample so the record (surfaced in MCP meta) stays compact; the full list with
                // each project's load failure is in the `project_skipped` job diagnostics.
                var sample = otherSkips
                    .Take(MaxNamedInReason)
                    .Select(s => VersionName(ReasonPath(checkoutDir, s.ProjectPath), s.TargetFramework));
                var more = otherSkips.Count > MaxNamedInReason
                    ? $", +{otherSkips.Count - MaxNamedInReason} more"
                    : string.Empty;
                reasons.Add(
                    $"{otherSkips.Count} declared project(s) could not be loaded on this worker " +
                    $"({string.Join(", ", sample)}{more}); see the `project_skipped` diagnostics for each reason.");
            }
            if (sdkSkips.Count > 0)
            {
                var pins = sdkSkips
                    .Where(x => x.Error!.IsGlobalJsonPin)
                    .Select(x => DescribePin(checkoutDir, x.Error!))
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                reasons.Add(pins.Count > 0
                    ? $"{sdkSkips.Count} declared project(s) could not be loaded because the .NET SDK their " +
                      $"global.json pins is not installed on this worker ({string.Join("; ", pins.Take(10))}" +
                      $"{(pins.Count > 10 ? "; …" : string.Empty)})."
                    : $"{sdkSkips.Count} declared project(s) could not be loaded because no compatible .NET SDK " +
                      "could be resolved on this worker.");
            }
        }

        if (degradedProjects.Count > 0)
        {
            reasons.Add(
                $"{degradedProjects.Count} project version(s) failed evaluation but exposed documents " +
                $"({NameSample(degradedProjects.Select(p => VersionName(ReasonPath(checkoutDir, p.ProjectPath), p.TargetFramework)).ToList())}); " +
                "their references may be incomplete; see the `project_evaluation_degraded` diagnostics.");
            AddCapped(diagnostics, degradedProjects, p =>
            {
                var hasFailureMessages = p.FailureMessages.Count > 0;
                var details = EvaluationFailureDetails(
                    hasFailureMessages ? p.FailureMessages : [p.Reason], checkoutDir);
                var reason = EvaluationReason(p.Reason);
                var explanation = hasFailureMessages && details.Length > 0
                    && reason.StartsWith("unknown_build_error", StringComparison.Ordinal)
                    ? details[2..]
                    : $"({reason}){details}";
                return new ProjectOutcome
                {
                    Severity = JobDiagnosticSeverity.Warning,
                    Code = "project_evaluation_degraded",
                    ProjectPath = ReasonPath(checkoutDir, p.ProjectPath),
                    Message = $"{VersionName(ReasonPath(checkoutDir, p.ProjectPath), p.TargetFramework)} failed evaluation " +
                        $"{explanation}; surviving documents were indexed as partial."
                };
            }, "project_evaluation_degraded", "project versions failed evaluation");
        }

        if (restore is { Enabled: true })
            packageRestoreClean = !RestoreGapRemains(restore, excluded, versionIndex);
        if (packBindings.Count > 0 && !packageRestoreClean)
            reasons.Add(
                $"{packBindings.Count} project version(s) were compiled against the platform " +
                $"reference pack as a design-time fallback ({NameSample(packBindings.Select(b => VersionName(ReasonPath(checkoutDir, b.ProjectPath), b.TargetFramework)).ToList())}); " +
                "their package references may still be missing; see the `platform_reference_pack` diagnostics.");
        // A pack-bound project is indexed, not excluded. A clean restore makes the diagnostic informational.
        AddCapped(diagnostics, packBindings, b => new ProjectOutcome
        {
            Severity = packageRestoreClean ? JobDiagnosticSeverity.Info : JobDiagnosticSeverity.Warning,
            Code = "platform_reference_pack",
            ProjectPath = ReasonPath(checkoutDir, b.ProjectPath),
            Message = $"{VersionName(ReasonPath(checkoutDir, b.ProjectPath), b.TargetFramework)} was compiled against the " +
                $"{b.PackId} {b.PackVersion} reference pack as a design-time fallback; package references may still be missing."
        }, "platform_reference_pack", "project versions compiled against a platform reference pack",
            packageRestoreClean ? JobDiagnosticSeverity.Info : JobDiagnosticSeverity.Warning);

        if (load.UnattributedFailureCount > 0)
        {
            var detail = EvaluationFailureDetails(load.UnattributedFailureMessages, checkoutDir);
            reasons.Add($"{load.UnattributedFailureCount} load failure(s) could not be attributed to a project; healthy evaluation cannot be proven{detail}.");
            diagnostics.Add(new ProjectOutcome
            {
                Severity = JobDiagnosticSeverity.Warning,
                Code = "project_evaluation_unattributed",
                Message = reasons[^1]
            });
        }

        if (unreadableSolutions > 0)
            reasons.Add($"{unreadableSolutions} selected solution(s) declared no readable projects because they could not be fully read.");

        if (totalLoaded == 0 && (load.DeclaredProjects.Count > 0 || unreadableSolutions > 0))
            reasons.Add("no project across the selected solution(s) loaded.");

        if (unpopulated.Count > 0)
        {
            // Explain WHY each gap exists when the cloning provider recorded it (issue #125): url refused,
            // fetch failed, pinned commit missing, … — keyed by the SAME checkout-relative path the scan uses.
            var provisioning = new Dictionary<string, SubmoduleProvisioningOutcome>(comparer);
            foreach (var outcome in resolution.SubmoduleProvisioning)
                provisioning.TryAdd(outcome.Path, outcome);
            string Describe(DeclaredSubmodule s) =>
                provisioning.TryGetValue(s.Path, out var o) && !o.IsPopulated
                    ? $"{s.Path} ({SubmoduleProvisioningStatus.Describe(o.Status)}{(o.Reason is { Length: > 0 } r ? ": " + r : string.Empty)})"
                    : s.Path;

            reasons.Add(
                $"{unpopulated.Count} of {inventory.Submodules.Count} declared submodule(s) are not populated " +
                $"in the checkout ({string.Join(", ", unpopulated.Take(10).Select(Describe))}" +
                $"{(unpopulated.Count > 10 ? ", …" : string.Empty)}); their projects are not indexed.");
            AddCapped(diagnostics, unpopulated, s => new ProjectOutcome
            {
                Severity = JobDiagnosticSeverity.Warning,
                Code = "submodule_unpopulated",
                ProjectPath = s.Path,
                Message = provisioning.TryGetValue(s.Path, out var o) && !o.IsPopulated
                    ? $"Submodule '{s.Path}' is declared in .gitmodules but was not populated " +
                      $"({SubmoduleProvisioningStatus.Describe(o.Status)}" +
                      $"{(o.Reason is { Length: > 0 } r ? ": " + r : string.Empty)}), so none of its projects were indexed."
                    : $"Submodule '{s.Path}' is declared in .gitmodules but is not populated in the checkout, so " +
                      "none of its projects were indexed."
            }, "submodule_unpopulated", "declared submodule(s) are not populated");
        }

        // Project files on disk that no selected solution declares and no loaded project references are
        // reported as a NOTE, never a partial verdict. Under the no-config default every discovered solution is
        // indexed (#124) and every project a solution reaches is loaded, so such a file is outside every build
        // of the repository (a sample, a template, a scratch project): what is missing is only the code INSIDE
        // it, which the note names. An explicit `solutions` list is a deliberate scope, reported the same way.
        var notes = new List<string>(load.WpfCodeBehindNotes);
        if (unreferenced.Count > 0)
        {
            var paths = unreferenced.Select(p => RepoRelative(checkoutDir, p)).Order(StringComparer.Ordinal).ToList();
            notes.Add(
                $"{unreferenced.Count} project file(s) outside every selected solution were not indexed: " +
                $"{NameSample(paths)}.");
            AddCapped(diagnostics, unreferenced, p => new ProjectOutcome
            {
                Severity = JobDiagnosticSeverity.Info,
                Code = "project_file_unreferenced",
                ProjectPath = RepoRelative(checkoutDir, p),
                Message =
                    $"Project file '{RepoRelative(checkoutDir, p)}' is not declared by any selected solution and " +
                    (resolution.Source == SolutionSelectionSource.Configured
                        ? "was not indexed (outside the configured `solutions` scope)."
                        : "was not indexed.")
            }, "project_file_unreferenced", "project file(s) are not declared by any selected solution",
            JobDiagnosticSeverity.Info);
        }

        if (scanErrors.Count > 0)
        {
            reasons.Add(
                $"the coverage scan could not inspect {scanErrors.Count} part(s) of the checkout, so it cannot " +
                "prove every project and submodule was accounted for.");
            AddCapped(diagnostics, scanErrors, e => new ProjectOutcome
            {
                Severity = JobDiagnosticSeverity.Warning,
                Code = "coverage_scan_incomplete",
                Message = RedactCheckout(checkoutDir, e)
            }, "coverage_scan_incomplete", "part(s) of the checkout could not be inspected");
        }

        AddCapped(diagnostics, ProjectExclusionClassifier.Distinct(excluded), e => ExclusionDiagnostic(e),
            "project_excluded", "project version(s) were excluded", JobDiagnosticSeverity.Info);

        var coverage = new SnapshotCoverage
        {
            Verdict = reasons.Count > 0 ? SnapshotCoverageVerdict.Partial : SnapshotCoverageVerdict.Complete,
            Reasons = reasons,
            SelectionSource = SourceWireName(resolution.Source),
            SolutionsDiscovered = resolution.Source == SolutionSelectionSource.Configured
                ? resolution.SelectedSolutions.Count + resolution.SkippedSolutions.Count
                : resolution.SelectedSolutions.Count + notSelected.Count,
            SolutionsSelected = resolution.SelectedSolutions.Count,
            SolutionsNotSelected = notSelected.Count,
            SolutionsSkipped = resolution.SkippedSolutions.Count,
            ProjectsDeclared = load.DeclaredProjects.Count,
            ProjectsLoaded = loadedFiles.Count,
            ProjectsSkipped = skippedProjects.Select(p => p.ProjectPath).Distinct(comparer).Count(),
            ProjectsPartiallyLoaded = skippedProjects.Select(p => Path.GetFullPath(p.ProjectPath))
                .Distinct(comparer).Count(loadedFiles.Contains),
            ProjectsDegraded = degradedProjects.Select(p => p.ProjectPath).Distinct(comparer).Count(),
            SolutionsUnreadable = unreadableSolutions,
            UnattributedLoadFailures = load.UnattributedFailureCount,
            EvaluationGaps = EvaluationGaps(skippedProjects, degradedProjects, p => ReasonPath(checkoutDir, p)),
            ProjectFilesOnDisk = inventory.ProjectFilesOnDisk.Count,
            ProjectFilesUnreferenced = unreferenced.Count,
            SubmodulesDeclared = inventory.Submodules.Count,
            SubmodulesUnpopulated = unpopulated.Count,
            ScanErrors = scanErrors.Count,
            SdkPinOverrides = sdkPinOverrides is { Count: > 0 } ? sdkPinOverrides : null,
            Notes = notes.Count > 0 ? notes : null
        };

        var distinctExcluded = ProjectExclusionClassifier.Distinct(excluded);
        return new Result(ProjectExclusionClassifier.Record(coverage, distinctExcluded), diagnostics, distinctExcluded,
            versionIndex);
    }

    // The same platform of the same framework version: a declared "net10.0-ios" is the evaluated "net10.0-ios17.0".
    private static bool SameTargetPlatform(string? declared, string? evaluated)
    {
        var platform = ProjectExclusionClassifier.PlatformOf(declared);
        if (platform is null || platform != ProjectExclusionClassifier.PlatformOf(evaluated))
            return false;
        var dashD = declared!.IndexOf('-');
        var dashE = evaluated!.IndexOf('-');
        if (dashD < 0 || dashE < 0)
            return string.Equals(declared, evaluated, StringComparison.OrdinalIgnoreCase);
        return string.Equals(declared[..dashD], evaluated[..dashE], StringComparison.OrdinalIgnoreCase);
    }

    private static ProjectOutcome ExclusionDiagnostic(ProjectExclusion e) => new()
    {
        Severity = JobDiagnosticSeverity.Info,
        Code = "project_excluded",
        ProjectPath = e.Project,
        Message = $"{VersionName(e.Project, e.TargetFramework)} was excluded ({e.Reason}" +
                  $"{(e.Detail is { Length: > 0 } d ? ": " + d : string.Empty)}); this worker cannot build it."
    };

    /// <summary>
    /// Appends <paramref name="notes"/> to <paramref name="coverage"/>'s notes. Notes never change the verdict.
    /// </summary>
    public static SnapshotCoverage WithNotes(SnapshotCoverage coverage, IReadOnlyList<string> notes)
    {
        ArgumentNullException.ThrowIfNull(coverage);
        if (notes is not { Count: > 0 })
            return coverage;
        return coverage with { Notes = [.. coverage.Notes ?? [], .. notes] };
    }

    /// <summary>
    /// Records best-effort restore diagnostics and makes an incomplete restore an explicit coverage gap.
    /// <paramref name="versions"/> lists every version of each project; without it nothing is excluded.
    /// </summary>
    public static SnapshotCoverage WithRestoreOutcome(
        SnapshotCoverage coverage, PackageRestoreOutcome restore, IReadOnlyList<ProjectExclusion>? exclusions = null,
        ProjectVersionIndex? versions = null)
    {
        ArgumentNullException.ThrowIfNull(coverage);
        ArgumentNullException.ThrowIfNull(restore);

        var result = WithNotes(coverage, restore.Notes());
        if (restore.Clean)
            return result;

        // Issue #351: when every project that failed to restore is an exclusion (and nothing else went wrong), the
        // restore notes stay but the restore is not a gap.
        if (!RestoreGapRemains(restore, exclusions ?? coverage.AllExclusions ?? coverage.Exclusions ?? [], versions))
            return result;

        var reason = restore.UsedProjectUnion
            ? $"package restore was incomplete for the union of {restore.ProjectsAttempted} distinct project(s) " +
              $"from {restore.SolutionsSelected} selected solution(s); code binding may be incomplete."
            : $"package restore was incomplete for {restore.SolutionsSelected} selected solution(s); code binding may be incomplete.";
        return WithRestoreFailure(result, reason);
    }

    /// <summary>
    /// True when the restore left a gap beyond the project exclusions. A restore failure is excluded only when every
    /// version of the project is excluded and every error code is explained by the exclusion (missing platform versions
    /// and workload errors for platform exclusions, <c>MSB3202</c> for a missing project file, <c>MSB4025</c> for a missing or
    /// legacy-format one and <c>MSB4019</c> for a legacy-format one). A timeout, a restore
    /// that could not start, errors that name no project, a failed solution that reported no project error, or any
    /// other code keeps the gap.
    /// </summary>
    public static bool RestoreGapRemains(
        PackageRestoreOutcome restore, IReadOnlyList<ProjectExclusion> exclusions, ProjectVersionIndex? versions = null)
        => !restore.Clean && (HasUnattributedRestoreGap(restore) || restore.Projects.Count == 0
            || restore.Projects.Any(p => !IsRestoreFailureExcluded(p, exclusions, versions)));

    /// <summary>A restore problem that no per-project issue can explain.</summary>
    internal static bool HasUnattributedRestoreGap(PackageRestoreOutcome restore)
        => restore.TimedOut || restore.SolutionsNotStarted > 0 || restore.ProjectsDropped > 0
           || restore.GeneralCodes.Count > 0 || restore.SourceUnreachableGeneral || restore.CredentialsUnavailable
           || restore.SolutionsFailed > restore.SolutionsFailedAttributed;

    /// <summary>True when <paramref name="issue"/> is fully explained by exclusions of every version of its project.</summary>
    public static bool IsRestoreFailureExcluded(
        PackageRestoreProjectIssue issue, IReadOnlyList<ProjectExclusion> exclusions, ProjectVersionIndex? versions = null)
    {
        if (versions is null || issue.Codes.Count == 0 || issue.SourceUnreachable || issue.MissingPackages.Count > 0)
            return false;
        var all = versions.VersionsOf(issue.Project);
        if (all.Count == 0)
            return false;
        var projectExclusions = exclusions.Where(e => string.Equals(e.Project, issue.Project, StringComparison.Ordinal)).ToList();

        bool Explained(string code, string? tfm)
        {
            var reason = projectExclusions
                .FirstOrDefault(e => ProjectExclusionClassifier.SameFramework(e.TargetFramework, tfm))?.Reason;
            return code switch
            {
                "NU1012" or "NETSDK1084" or "NETSDK1147" or "NETSDK1178" or "NETSDK1139"
                    => reason == ProjectExclusionReason.PlatformUnavailable,
                "MSB3202" => reason == ProjectExclusionReason.ProjectFileMissing,
                // The project file could not be loaded (a missing file, or legacy content this worker cannot evaluate).
                "MSB4025" => reason is ProjectExclusionReason.ProjectFileMissing or ProjectExclusionReason.LegacyProjectFormat,
                // A missing import is explained only by the project being a legacy-format one.
                "MSB4019" => reason == ProjectExclusionReason.LegacyProjectFormat,
                _ => false
            };
        }
        return issue.Codes.All(code => all.All(tfm => Explained(code, tfm)));
    }

    /// <summary>Marks a snapshot partial for a restore gap that applies to its project set.</summary>
    public static SnapshotCoverage WithRestoreFailure(SnapshotCoverage coverage, string reason)
    {
        ArgumentNullException.ThrowIfNull(coverage);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return coverage with
        {
            Verdict = SnapshotCoverageVerdict.Partial,
            Reasons = coverage.Reasons.Contains(reason, StringComparer.Ordinal)
                ? coverage.Reasons
                : [.. coverage.Reasons, reason]
        };
    }

    /// <summary>
    /// Computes the coverage of every Phase-12 PROVIDER snapshot this checkout can produce (issue #162), keyed
    /// by the populated submodule's checkout-relative <c>/</c>-separated path (the same key the orchestrator
    /// routes a provider from). A provider snapshot is built from exactly the projects of its submodule
    /// subtree that the PARENT's solution selection declared or loaded, so its verdict is computed over that
    /// subtree alone, and is PARTIAL when:
    /// <list type="bullet">
    /// <item>a declared project in the subtree failed to load;</item>
    /// <item>a declared project in the subtree was not loaded because the parent's time budget ran out (issue #245);
    /// the provider's <see cref="SnapshotCoverage.TimeBudget"/> then counts those projects and names its own
    /// selected solutions that declare one, so the lean query warning counts them like the parent's gap;</item>
    /// <item>a project file in the subtree is on disk but was neither declared nor loaded (always a gap for
    /// the provider, even under a <c>configured</c> parent scope: nobody scoped the PROVIDER repository);</item>
    /// <item>one of the provider's OWN solutions was not selected — in particular when none was, i.e. the
    /// provider was built only from projects the parent's selection reaches, so it lacks the provider's
    /// solution-scoped view even if every project happened to load;</item>
    /// <item>a selected provider solution declared nothing readable;</item>
    /// <item>a submodule nested in the provider is not populated;</item>
    /// <item>the checkout scan reported any error (it cannot prove nothing in the subtree was missed).</item>
    /// </list>
    /// Reasons name paths relative to the PROVIDER root only, never the parent's layout or URL, because the
    /// record is served to whoever later ensures the provider repository directly.
    /// </summary>
    public static IReadOnlyDictionary<string, SnapshotCoverage> BuildProviders(
        string checkoutDir, CheckoutResolution resolution, MultiSolutionLoadResult load, Inventory inventory,
        IReadOnlyList<SdkPinOverride>? sdkPinOverrides = null, TimeSpan? timeBudget = null,
        IReadOnlyList<PlatformRepair>? platformRepairs = null, bool packageRestoreClean = false)
    {
        var comparer = CheckoutInventory.PathComparer;
        var root = Path.GetFullPath(checkoutDir);
        var versionIndex = platformRepairs is { Count: > 0 } ? new ProjectVersionIndex(checkoutDir, load) : null;
        var result = new Dictionary<string, SnapshotCoverage>(comparer);

        var loadedFiles = UsableFiles(load, comparer);
        var declaredFiles = new HashSet<string>(load.DeclaredProjects.Select(Path.GetFullPath), comparer);
        var selectedSolutions = resolution.SelectedSolutions.Select(Path.GetFullPath).ToList();
        var providerSolutionsOnDisk = (inventory.SubmoduleSolutionFiles ?? []).Select(Path.GetFullPath).ToList();
        var scanErrors = inventory.ScanErrors ?? [];

        foreach (var submodule in inventory.Submodules.Where(s => s.Populated))
        {
            var subtree = Path.GetFullPath(Path.Combine(root, submodule.Path));
            bool InSubtree(string fullPath) => IsUnder(subtree, fullPath);
            string Rel(string fullPath) => Path.GetRelativePath(subtree, fullPath).Replace('\\', '/');

            var declared = declaredFiles.Where(InSubtree).ToList();
            var loaded = loadedFiles.Where(InSubtree).ToList();
            var skipped = load.SkippedProjects.Where(s => InSubtree(Path.GetFullPath(s.ProjectPath))).ToList();
            var deferred = load.DeferredProjects.Select(Path.GetFullPath).Where(InSubtree).ToList();
            var onDisk = inventory.ProjectFilesOnDisk.Where(p => InSubtree(Path.GetFullPath(p))).ToList();
            var accounted = new HashSet<string>(declared, comparer);
            accounted.UnionWith(loaded);
            var unreferenced = onDisk.Where(p => !accounted.Contains(Path.GetFullPath(p))).ToList();
            var nested = inventory.Submodules
                .Where(s => s.Path.StartsWith(submodule.Path + "/", StringComparison.Ordinal))
                .ToList();
            var nestedUnpopulated = nested.Where(s => !s.Populated).ToList();
            var ownSolutions = providerSolutionsOnDisk.Where(InSubtree).ToHashSet(comparer);
            var selectedOwn = selectedSolutions.Where(InSubtree).ToList();
            ownSolutions.UnionWith(selectedOwn);
            var notSelectedOwn = ownSolutions.Where(s => !selectedOwn.Contains(s, comparer))
                .OrderBy(s => Rel(s), StringComparer.Ordinal)
                .ToList();
            var unreadableOwn = load.Solutions
                .Count(c => !c.IsReadable && InSubtree(Path.GetFullPath(c.SolutionPath)));
            var degraded = load.DegradedProjects.Where(p => InSubtree(Path.GetFullPath(p.ProjectPath))).ToList();
            var packBound = load.PlatformPackBindings.Where(b => InSubtree(Path.GetFullPath(b.ProjectPath))).ToList();

            // Issue #351: structurally unbuildable versions are exclusions, never gaps.
            var excluded = new List<ProjectExclusion>();
            var unpopulatedDirs = inventory.Submodules.Where(u => !u.Populated)
                .Select(u => Path.GetFullPath(Path.Combine(root, u.Path))).ToList();
            var bound = packBound.Select(b => (Path.GetFullPath(b.ProjectPath), NormalizeTfm(b.TargetFramework)))
                .ToHashSet(new VersionKeyComparer(comparer));
            // Issue #352: the repair names the project checkout-relative; its left-out platform targets stay excluded.
            bool RepairedLeftOut(string checkoutRelative, string? tfm)
                => platformRepairs?.Any(r => string.Equals(r.Project, checkoutRelative, StringComparison.Ordinal)
                       && r.LeftOut.Any(t => SameTargetPlatform(t, tfm))) == true;
            List<T> Exclude<T>(List<T> versions, Func<T, string> file, Func<T, string?> tfm, Func<T, string?> reason)
            {
                var kept = new List<T>();
                foreach (var version in versions)
                {
                    var path = Path.GetFullPath(file(version));
                    if (bound.Contains((path, NormalizeTfm(tfm(version)))))
                    {
                        if (version is DegradedProject project && HasRemainingFailure(project))
                            kept.Add(version);
                        continue;
                    }
                    if (ProjectExclusionClassifier.Classify(
                            Rel(path), tfm(version), path, reason(version), false, unpopulatedDirs, subtree,
                            restoreRepaired: RepairedLeftOut(ReasonPath(checkoutDir, path), tfm(version))) is { } exclusion)
                        excluded.Add(exclusion);
                    else
                        kept.Add(version);
                }
                return kept;
            }
            var skippedGaps = Exclude(skipped, p => p.ProjectPath, p => p.TargetFramework, p => p.Reason);
            var degradedGaps = Exclude(degraded, p => p.ProjectPath, p => p.TargetFramework, p => p.Reason);
            foreach (var repair in platformRepairs ?? [])
            {
                var projectFull = Path.GetFullPath(Path.Combine(root, repair.Project.Replace('/', Path.DirectorySeparatorChar)));
                if (!InSubtree(projectFull))
                    continue;
                foreach (var tfm in versionIndex!.VersionsOf(repair.Project))
                    if (RepairedLeftOut(repair.Project, tfm)
                        && ProjectExclusionClassifier.Classify(Rel(projectFull), tfm, string.Empty, null, restoreRepaired: true) is { } repaired)
                        excluded.Add(repaired);
            }

            var reasons = new List<string>();
            if (skippedGaps.Count > 0)
                reasons.Add(
                    $"{skippedGaps.Count} project(s) of this repository could not be loaded while indexing the checkout " +
                    $"that pins it ({NameSample(skippedGaps.Select(s => VersionName(Rel(Path.GetFullPath(s.ProjectPath)), s.TargetFramework)).ToList())}).");
            if (degradedGaps.Count > 0)
                reasons.Add(
                    $"{degradedGaps.Count} project version(s) failed evaluation but exposed documents " +
                    $"({NameSample(degradedGaps.Select(p => VersionName(Rel(Path.GetFullPath(p.ProjectPath)), p.TargetFramework)).ToList())}); their references may be incomplete.");
            if (packBound.Count > 0 && !packageRestoreClean)
                reasons.Add(
                    $"{packBound.Count} project version(s) were compiled against the platform reference pack " +
                    $"as a design-time fallback ({NameSample(packBound.Select(b => VersionName(Rel(Path.GetFullPath(b.ProjectPath)), b.TargetFramework)).ToList())}); their package references may still be missing.");
            if (load.UnattributedFailureCount > 0)
                reasons.Add($"{load.UnattributedFailureCount} load failure(s) could not be attributed; healthy evaluation of this repository cannot be proven.");
            if (deferred.Count > 0)
                reasons.Add(
                    $"{deferred.Count} project(s) of this repository were not loaded because the indexing checkout's " +
                    $"time budget ran out ({NameSample(deferred.Select(Rel).ToList())}).");
            if (selectedOwn.Count == 0 && ownSolutions.Count > 0)
                reasons.Add(
                    $"none of this repository's {ownSolutions.Count} solution(s) was selected; it was built only from " +
                    "the projects the indexing checkout's solution selection reaches, so its solution-scoped view " +
                    "is missing.");
            else if (notSelectedOwn.Count > 0)
                reasons.Add(
                    $"{notSelectedOwn.Count} of this repository's {ownSolutions.Count} solution(s) were not selected " +
                    $"({NameSample(notSelectedOwn.Select(Rel).ToList())}).");
            if (unreferenced.Count > 0)
                reasons.Add(
                    $"{unreferenced.Count} of {onDisk.Count} project file(s) on disk were not reached by the indexing " +
                    $"checkout's solution selection and were not indexed ({NameSample(unreferenced.Select(p => Rel(Path.GetFullPath(p))).ToList())}).");
            if (unreadableOwn > 0)
                reasons.Add($"{unreadableOwn} selected solution(s) of this repository could not be fully read.");
            if (nestedUnpopulated.Count > 0)
                reasons.Add(
                    $"{nestedUnpopulated.Count} of {nested.Count} nested submodule(s) are not populated " +
                    $"({NameSample(nestedUnpopulated.Select(s => s.Path[(submodule.Path.Length + 1)..]).ToList())}); " +
                    "their projects are not indexed.");
            if (scanErrors.Count > 0)
                reasons.Add(
                    $"the coverage scan could not inspect {scanErrors.Count} part(s) of the indexing checkout, so it " +
                    "cannot prove every project of this repository was accounted for.");

            var pins = (sdkPinOverrides ?? [])
                .Where(p => PinAppliesTo(p.GlobalJsonPath, submodule.Path))
                .Select(p => p with { GlobalJsonPath = ProviderPinPath(p.GlobalJsonPath, submodule.Path) })
                .ToList();
            // The load is the only step that can leave a provider project out (#245), so the provider's gap is
            // its projects not loaded and its own selected solutions that declare one.
            TimeBudgetCoverage? budget = null;
            if (deferred.Count > 0)
            {
                var deferredSet = new HashSet<string>(deferred, comparer);
                var unfinished = selectedOwn
                    .Where(s => load.Membership.Any(m =>
                        comparer.Equals(Path.GetFullPath(m.SolutionPath), s) &&
                        m.DeclaredProjects.Any(p => deferredSet.Contains(Path.GetFullPath(p)))))
                    .Select(Rel)
                    .ToList();
                budget = TimeBudgetCoverageBuilder.Build(timeBudget ?? TimeSpan.Zero, deferred.Count, 0, 0, unfinished);
            }
            var providerCoverage = new SnapshotCoverage
            {
                Verdict = reasons.Count > 0 ? SnapshotCoverageVerdict.Partial : SnapshotCoverageVerdict.Complete,
                Reasons = reasons,
                SelectionSource = selectedOwn.Count > 0 ? SourceWireName(resolution.Source) : ParentSelectionSource,
                SolutionsDiscovered = ownSolutions.Count,
                SolutionsSelected = selectedOwn.Count,
                SolutionsNotSelected = notSelectedOwn.Count,
                SolutionsSkipped = 0,
                ProjectsDeclared = declared.Count,
                ProjectsLoaded = loaded.Count,
                ProjectsSkipped = skippedGaps.Select(p => p.ProjectPath).Distinct(comparer).Count(),
                ProjectsPartiallyLoaded = skippedGaps.Select(p => Path.GetFullPath(p.ProjectPath))
                    .Distinct(comparer).Count(loadedFiles.Contains),
                ProjectsDegraded = degradedGaps.Select(p => p.ProjectPath).Distinct(comparer).Count(),
                SolutionsUnreadable = unreadableOwn,
                UnattributedLoadFailures = load.UnattributedFailureCount,
                EvaluationGaps = EvaluationGaps(skippedGaps, degradedGaps, p => Rel(Path.GetFullPath(p))),
                ProjectFilesOnDisk = onDisk.Count,
                ProjectFilesUnreferenced = unreferenced.Count,
                SubmodulesDeclared = nested.Count,
                SubmodulesUnpopulated = nestedUnpopulated.Count,
                ScanErrors = scanErrors.Count,
                SdkPinOverrides = pins.Count > 0 ? pins : null,
                TimeBudget = budget
            };
            result[submodule.Path] = ProjectExclusionClassifier.Record(providerCoverage, excluded);
        }

        return result;
    }

    /// <summary>
    /// The <see cref="SnapshotCoverage.SelectionSource"/> of a provider snapshot none of whose own solutions
    /// was selected: it was built only from the projects the indexing parent's selection reached (issue #162).
    /// </summary>
    public const string ParentSelectionSource = "parent_selection";

    private static HashSet<string> UsableFiles(MultiSolutionLoadResult load, StringComparer comparer)
    {
        var skipped = load.SkippedProjects.Select(p => Path.GetFullPath(p.ProjectPath)).ToHashSet(comparer);
        return load.Solution.Projects.Where(p => !string.IsNullOrEmpty(p.FilePath) &&
                (p.Documents.Any() || !skipped.Contains(Path.GetFullPath(p.FilePath))))
            .Select(p => Path.GetFullPath(p.FilePath!)).ToHashSet(comparer);
    }

    private static string? NormalizeTfm(string? tfm) => string.IsNullOrWhiteSpace(tfm) ? null : tfm;

    private sealed class VersionKeyComparer(StringComparer paths) : IEqualityComparer<(string Path, string? Tfm)>
    {
        public bool Equals((string Path, string? Tfm) x, (string Path, string? Tfm) y)
            => paths.Equals(x.Path, y.Path) && string.Equals(x.Tfm, y.Tfm, StringComparison.Ordinal);

        public int GetHashCode((string Path, string? Tfm) k) => HashCode.Combine(paths.GetHashCode(k.Path), k.Tfm);
    }

    private static string VersionName(string project, string? tfm) => $"{project} (TFM {tfm ?? "unknown"})";

    // Fixed categories for the failures real repositories produce. The category is a constant, never matched text.
    private static readonly (string Category, System.Text.RegularExpressions.Regex Pattern)[] EvaluationCategories =
    [
        ("incompatible_project_reference", Category(@"Project '[^']*' targets '[^']*'\. It cannot be referenced by")),
        ("package_framework_unsupported", Category(@"doesn't support net\S+ and has not been tested with it")),
        ("wpf_tooling", Category(@"Project file must include the \.NET Framework assembly 'Presentation")),
        ("reference_assemblies_missing", Category(@"The reference assemblies for \.NETFramework,Version=v4\.\d+(\.\d+)? were not found")),
        ("platform_version_missing", Category(@"Platform version is not present for one or more target frameworks")),
        ("desktop_msbuild_required", Category(@"you need to use desktop msbuild")),
        ("package_downgrade", Category(@"Detected package downgrade")),
        ("missing_import", Category(@"The imported project .+ was not found")),
        ("unknown_build_error", Category(@"Unknown build error"))
    ];

    private static readonly System.Text.RegularExpressions.Regex EvaluationErrorCodePattern = new(
        @"\b[A-Z][A-Z0-9]{1,15}\d{4}\b",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static System.Text.RegularExpressions.Regex Category(string pattern) => new(
        pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant
            | System.Text.RegularExpressions.RegexOptions.Singleline, TimeSpan.FromSeconds(1));

    internal static string EvaluationReason(string reason)
    {
        // Raw MSBuild text can include credentials in feed URLs or arbitrary checkout contents.
        var codes = EvaluationErrorCodePattern.Matches(reason)
            .Select(m => m.Value).Distinct(StringComparer.Ordinal).Take(5).ToList();
        string? category = null;
        foreach (var (name, pattern) in EvaluationCategories)
        {
            try
            {
                if (pattern.IsMatch(reason))
                {
                    category = name;
                    break;
                }
            }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
            }
        }
        var detail = codes.Count > 0 ? string.Join(", ", codes) : null;
        return category is null
            ? detail ?? "evaluation failed or target framework missing"
            : detail is null ? category : $"{category} ({detail})";
    }

    private static string EvaluationFailureDetails(IReadOnlyList<string> failures, string checkoutDir)
    {
        if (failures.Count == 0)
            return string.Empty;

        var codes = failures
            .SelectMany(message => EvaluationErrorCodePattern.Matches(message).Select(match => match.Value))
            .Distinct(StringComparer.Ordinal)
            .Take(5)
            .ToList();
        var messages = failures
            .Select(message => RestoreErrorClassifier.Sanitize(message, checkoutDir))
            .Where(message => !string.IsNullOrWhiteSpace(message))
            .Distinct(StringComparer.Ordinal)
            .Take(3)
            .ToList();
        if (codes.Count == 0 && messages.Count == 0)
            return string.Empty;

        var detail = codes.Count > 0 ? $"; error codes: {string.Join(", ", codes)}" : string.Empty;
        if (messages.Count > 0)
            detail += $"; messages: {string.Join(" | ", messages)}";
        return detail;
    }

    private static IReadOnlyList<ProjectEvaluationGap>? EvaluationGaps(
        IReadOnlyList<SkippedProject> skipped, IReadOnlyList<DegradedProject> degraded, Func<string, string> path)
    {
        var gaps = skipped.Select(p => new ProjectEvaluationGap(path(p.ProjectPath), p.TargetFramework, false, EvaluationReason(p.Reason)))
            .Concat(degraded.Select(p => new ProjectEvaluationGap(path(p.ProjectPath), p.TargetFramework, true, EvaluationReason(p.Reason))))
            .OrderBy(p => p.Project, StringComparer.Ordinal).ThenBy(p => p.TargetFramework, StringComparer.Ordinal)
            .Take(MaxItemDiagnosticsPerKind).ToList();
        return gaps.Count > 0 ? gaps : null;
    }

    private static bool IsUnder(string directory, string fullPath)
    {
        var relative = Path.GetRelativePath(directory, fullPath);
        return relative != "." && !Path.IsPathRooted(relative)
            && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !relative.StartsWith("../", StringComparison.Ordinal);
    }

    // A global.json governs every project below its directory, so a pin override applies to a provider when
    // the pin sits at or above the provider's root, or inside it.
    private static bool PinAppliesTo(string globalJsonPath, string submodulePath)
    {
        var slash = globalJsonPath.LastIndexOf('/');
        var dir = slash < 0 ? string.Empty : globalJsonPath[..slash];
        return dir.Length == 0
            || string.Equals(dir, submodulePath, StringComparison.Ordinal)
            || submodulePath.StartsWith(dir + "/", StringComparison.Ordinal)
            || dir.StartsWith(submodulePath + "/", StringComparison.Ordinal);
    }

    // A pin inside the provider is named relative to the provider root; one at or above it belongs to the
    // indexing checkout, whose layout the provider's readers must not learn, so only its file name is kept.
    private static string ProviderPinPath(string globalJsonPath, string submodulePath) =>
        globalJsonPath.StartsWith(submodulePath + "/", StringComparison.Ordinal)
            ? globalJsonPath[(submodulePath.Length + 1)..]
            : $"<indexing checkout>/{Path.GetFileName(globalJsonPath)}";

    private static string NameSample(IReadOnlyList<string> names) =>
        string.Join(", ", names.Take(MaxNamedInReason))
        + (names.Count > MaxNamedInReason ? $", +{names.Count - MaxNamedInReason} more" : string.Empty);

    /// <summary>
    /// "'&lt;repo-relative global.json&gt;' requests SDK &lt;version&gt;" for a classified hostfxr failure —
    /// checkout-relative so the job ledger never records the worker's volume layout.
    /// </summary>
    internal static string DescribePin(string checkoutDir, HostFxrSdkResolutionError error)
    {
        var path = error.GlobalJsonPath is { } p ? RepoRelative(checkoutDir, p) : "global.json";
        return error.RequestedVersion is { } v ? $"'{path}' requests SDK {v}" : $"'{path}'";
    }

    /// <summary>
    /// The snake_case wire name of a selection source. Coverage rows are immutable, so rows recorded before
    /// issue #124 may still carry the retired single-solution name <c>default_root</c>.
    /// </summary>
    public static string SourceWireName(SolutionSelectionSource source) => source switch
    {
        SolutionSelectionSource.Configured => "configured",
        SolutionSelectionSource.DefaultUnion => "default_union",
        _ => "none"
    };

    private static void AddCapped<T>(
        List<ProjectOutcome> diagnostics, IReadOnlyList<T> items, Func<T, ProjectOutcome> toDiagnostic,
        string code, string summary, string severity = JobDiagnosticSeverity.Warning)
    {
        foreach (var item in items.Take(MaxItemDiagnosticsPerKind))
            diagnostics.Add(toDiagnostic(item));
        if (items.Count > MaxItemDiagnosticsPerKind)
            diagnostics.Add(new ProjectOutcome
            {
                Severity = severity,
                Code = code,
                Message = $"…and {items.Count - MaxItemDiagnosticsPerKind} more {summary} (not listed individually)."
            });
    }

    // Scan errors carry absolute paths; express them checkout-relative so the job ledger never records the
    // worker's volume layout.
    private static string RedactCheckout(string checkoutDir, string message)
    {
        var root = Path.GetFullPath(checkoutDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return message.Replace(root, ".", StringComparison.OrdinalIgnoreCase).Replace('\\', '/');
    }

    // A coverage reason is persisted in the immutable record and surfaced to query clients (MCP meta,
    // /control/resolve), so it must never carry a worker volume path. A declared project OUTSIDE the
    // checkout (a solution entry like `../../other/X.csproj`) is named by its file name only.
    internal static string ReasonPath(string checkoutDir, string fullPath)
    {
        var relative = RepoRelative(checkoutDir, fullPath);
        return Path.IsPathRooted(relative) ? $"<outside checkout>/{Path.GetFileName(fullPath)}" : relative;
    }

    private static string RepoRelative(string checkoutDir, string fullPath)
    {
        try
        {
            var relative = Path.GetRelativePath(checkoutDir, fullPath);
            return relative.StartsWith("..", StringComparison.Ordinal) ? fullPath : relative.Replace('\\', '/');
        }
        catch
        {
            return fullPath;
        }
    }
}

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;
using Sextant.Core;

namespace Sextant.Indexer;

public static class SolutionLoader
{
    /// <summary>
    /// Backward-compatible entry point: loads the solution and returns its (possibly partial)
    /// <see cref="Solution"/>. Any project that could not be loaded is isolated and reported through
    /// <paramref name="onDiagnostic"/> rather than aborting the whole load (issue #90). Callers that
    /// need the structured list of skipped projects should use <see cref="LoadSolutionResilientlyAsync"/>.
    /// </summary>
    public static async Task<Solution> LoadSolutionAsync(
        string solutionPath,
        Action<string>? onDiagnostic = null,
        CancellationToken cancellationToken = default)
    {
        var result = await LoadSolutionResilientlyAsync(solutionPath, onDiagnostic, cancellationToken);
        return result.Solution;
    }

    /// <summary>
    /// Loads the solution with per-project fault isolation. The fast path is the standard parallel
    /// <see cref="MSBuildWorkspace.OpenSolutionAsync"/>; if that aborts the whole load (issue #90 — a
    /// legacy/non-SDK project crashing the out-of-process MSBuild BuildHost), it retries project-by-project
    /// so a single unloadable project is SKIPPED WITH A DIAGNOSTIC instead of yielding an empty index.
    /// On either path, projects that were declared in the solution but did not load are returned in
    /// <see cref="SolutionLoadResult.SkippedProjects"/>.
    /// </summary>
    public static async Task<SolutionLoadResult> LoadSolutionResilientlyAsync(
        string solutionPath,
        Action<string>? onDiagnostic = null,
        CancellationToken cancellationToken = default,
        bool enableAppleRestoreTargeting = false)
    {
        var failures = new ConcurrentQueue<LoadFailure>();
        var declared = SolutionProjectEnumerator.Enumerate(solutionPath);
        var workspace = CreateWorkspace(declared, enableAppleRestoreTargeting);
        RegisterFailureSink(workspace, failures, onDiagnostic);

        Solution solution;
        try
        {
            solution = await workspace.OpenSolutionAsync(solutionPath, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!IsFatal(ex))
        {
            // The whole-solution load aborted: a single project's evaluation threw hard enough to fault
            // OpenSolutionAsync (issue #90). Tear down this workspace (its BuildHost may be in a bad
            // state) and retry project-by-project so the loadable projects still index. A process-fatal
            // exception (out-of-memory, ...) is NOT one bad project — the filter lets it propagate.
            onDiagnostic?.Invoke(
                $"Solution load aborted ({ex.GetType().Name}: {ex.Message}); retrying project-by-project " +
                "to isolate the failing project(s).");
            workspace.Dispose();
            return await LoadPerProjectAsync(solutionPath, ex, onDiagnostic, cancellationToken, enableAppleRestoreTargeting);
        }

        var reconciled = ReconcileLoads(declared, solution, failures, [], onDiagnostic);
        var skipped = reconciled.SkippedProjects;

        if (declared.Count > 0 && AllDeclaredSkipped(declared, solution, reconciled))
        {
            // OpenSolutionAsync did not throw, but EVERY declared project failed to produce content (all
            // empty stubs named by failures). The resulting index would be empty — fail LOUD rather than
            // return exit 0 behind an all-projects-PARTIAL warning, mirroring the fallback guard. This is
            // the whole point of issue #90: never silently publish an empty index.
            workspace.Dispose();
            throw new InvalidOperationException(
                $"Solution '{Path.GetFileName(solutionPath)}' loaded but all {declared.Count} declared " +
                "project(s) failed to load; the index would be empty. See the load diagnostics above for " +
                "the per-project failures.");
        }

        var reconciledSolution = TransitiveProjectReferences.Close(
            CompilerInputs.Normalize(reconciled.Solution, onDiagnostic), onDiagnostic);
        return reconciled.ToResult(reconciledSolution);
    }

    /// <summary>
    /// Loads a multi-solution project union (issue #268): <see cref="UnionPartition.OnePass"/> with ONE
    /// <see cref="MSBuildWorkspace.OpenSolutionAsync"/> over a solution generated in <paramref name="generatedDirectory"/>
    /// (job scratch, never the checkout; see <see cref="UnionSolutionWriter"/>), so one BuildHost evaluates them instead
    /// of a BuildHost started and stopped per <see cref="MSBuildWorkspace.OpenProjectAsync"/>; then each of
    /// <see cref="UnionPartition.Individually"/> opened on its own into the same workspace, as before. Failures are
    /// reconciled per project exactly as on the per-project path (keyed by project path).
    /// The whole union is loaded project by project instead (<see cref="LoadProjectsResilientlyAsync"/>) when the
    /// solution cannot be written, the open aborts (issue #90), the open pulled in a held-back project through a
    /// reference the partition could not read, or the open is still running when HALF the time left to
    /// <paramref name="deadline"/> has passed: the per-project load then has the other half, and opens what fits.
    /// </summary>
    internal static async Task<SolutionLoadResult> LoadUnionInOnePassAsync(
        IReadOnlyList<string> projectPaths,
        UnionPartition partition,
        string generatedDirectory,
        Action<string>? onDiagnostic = null,
        IndexDeadline? deadline = null,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default,
        bool enableAppleRestoreTargeting = false)
    {
        string? fallback = null;
        string? generated = null;
        try
        {
            generated = UnionSolutionWriter.Write(generatedDirectory, partition.OnePass, partition.GlobalJson);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            fallback = $"the union's solution could not be written ({ex.GetType().Name}: {ex.Message})";
        }

        var failures = new ConcurrentQueue<LoadFailure>();
        MSBuildWorkspace? workspace = null;
        if (generated is not null)
        {
            // The one pass's budget runs from before the progress line: time spent from here on is the open's.
            using var onePassBudget = deadline is null
                ? new CancellationTokenSource()
                : new CancellationTokenSource(Max((deadline.At - deadline.Clock.GetUtcNow()) / 2, TimeSpan.Zero), deadline.Clock);
            using var open = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, onePassBudget.Token);
            onProgress?.Invoke($"Loading {partition.OnePass.Count} project(s) in one pass" +
                (partition.Individually.Count > 0 ? $", then {partition.Individually.Count} individually" : string.Empty));
            workspace = CreateWorkspace(projectPaths, enableAppleRestoreTargeting);
            RegisterFailureSink(workspace, failures, onDiagnostic);
            try
            {
                await workspace.OpenSolutionAsync(generated, cancellationToken: open.Token);
                var opened = new MSBuildWorkspaceProjectLoader(workspace);
                if (partition.Individually.FirstOrDefault(opened.IsLoaded) is { } pulledIn)
                    fallback = $"the one-pass load pulled in '{Path.GetFileName(pulledIn)}', which must be evaluated on its own";
            }
            catch (OperationCanceledException) when (onePassBudget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                fallback = "the one-pass union load used half of the time left to the load deadline";
            }
            catch (OperationCanceledException)
            {
                workspace.Dispose();
                throw;
            }
            catch (Exception ex) when (!IsFatal(ex))
            {
                // Issue #90: one project's evaluation can fault the whole open. Isolate it project by project.
                fallback = $"the one-pass union load aborted ({ex.GetType().Name}: {ex.Message})";
            }
        }
        if (fallback is not null)
        {
            workspace?.Dispose();
            onDiagnostic?.Invoke($"Loading the solution union project by project: {fallback}.");
            return await LoadProjectsResilientlyAsync(
                projectPaths, onDiagnostic, deadline, onProgress, cancellationToken, enableAppleRestoreTargeting);
        }

        Solution solution;
        List<SkippedProject> thrownSkipped = [];
        List<string> deferred = [];
        var openTimings = new List<ProjectTiming>();
        try
        {
            var loader = new MSBuildWorkspaceProjectLoader(workspace!);
            solution = loader.CurrentSolution;
            if (partition.Individually.Count > 0)
                (solution, thrownSkipped, deferred) = await LoadProjectsIndividuallyAsync(
                    partition.Individually, loader, onDiagnostic, deadline, onProgress, cancellationToken, openTimings);
        }
        catch
        {
            workspace!.Dispose();
            throw;
        }

        var deferredSet = new HashSet<string>(deferred.Select(NormalizePath), StringComparer.OrdinalIgnoreCase);
        var attempted = deferred.Count == 0
            ? projectPaths
            : projectPaths.Where(p => !deferredSet.Contains(NormalizePath(p))).ToList();
        var reconciled = ReconcileLoads(attempted, solution, failures, thrownSkipped, onDiagnostic);
        var reconciledSolution = TransitiveProjectReferences.Close(
            CompilerInputs.Normalize(
                WithoutSkippedStubs(reconciled.Solution, reconciled.SkippedProjects), onDiagnostic), onDiagnostic);
        return reconciled.ToResult(reconciledSolution) with
        {
            DeferredProjects = deferred,
            LoadTimings = openTimings
        };
    }

    // A failed project stays in a whole-solution load as an empty stub (issue #90), where a failed OpenProjectAsync
    // adds nothing. Drop every stub reconciled as skipped that no remaining project references (repeating, so a stub
    // referenced only by removed stubs goes too), so the one-pass union indexes the projects the per-project union did.
    // A stub a loaded project references stays, keeping that reference.
    internal static Solution WithoutSkippedStubs(Solution solution, IReadOnlyList<SkippedProject> skipped)
    {
        var skippedPaths = skipped.Select(s => NormalizePath(s.ProjectPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var removed = true; removed;)
        {
            removed = false;
            foreach (var stub in solution.Projects
                         .Where(p => p.FilePath != null && !p.Documents.Any() && skippedPaths.Contains(NormalizePath(p.FilePath)))
                         .Select(p => p.Id).ToList())
            {
                if (solution.Projects.Any(p => p.ProjectReferences.Any(r => r.ProjectId == stub)))
                    continue;
                solution = solution.RemoveProject(stub);
                removed = true;
            }
        }
        return solution;
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    // Every load evaluates its project set with the same global properties as the service's restore (issue #293).
    internal static MSBuildWorkspace CreateWorkspace(
        IEnumerable<string> projectPaths, bool enableAppleRestoreTargeting = false) =>
        MSBuildWorkspace.Create(EvaluationGlobalProperties.For(
                projectPaths, PlatformReferencePacks.DefaultDotnetRoot(), enableAppleRestoreTargeting)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Loads a UNION of individually-named project paths (across one or more solutions) into ONE workspace
    /// with the same per-project fault isolation + skipped-project reconciliation as the solution loader
    /// (issue #109 multi-solution aggregation). Projects already pulled in transitively by an earlier
    /// project's reference graph are opened once (de-duplicated by the caller and again via
    /// <see cref="IWorkspaceProjectLoader.IsLoaded"/>). The workspace is intentionally NOT disposed on the
    /// success path so the returned <see cref="Solution"/> stays usable (mirroring
    /// <see cref="LoadSolutionResilientlyAsync"/>). When <paramref name="deadline"/> passes, the projects not
    /// yet opened are returned in <see cref="SolutionLoadResult.DeferredProjects"/> instead of being loaded.
    /// </summary>
    internal static async Task<SolutionLoadResult> LoadProjectsResilientlyAsync(
        IReadOnlyList<string> projectPaths,
        Action<string>? onDiagnostic = null,
        IndexDeadline? deadline = null,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default,
        bool enableAppleRestoreTargeting = false)
    {
        var failures = new ConcurrentQueue<LoadFailure>();
        var workspace = CreateWorkspace(projectPaths, enableAppleRestoreTargeting);
        RegisterFailureSink(workspace, failures, onDiagnostic);

        Solution solution;
        List<SkippedProject> thrownSkipped;
        List<string> deferred;
        var openTimings = new List<ProjectTiming>();
        try
        {
            var loader = new MSBuildWorkspaceProjectLoader(workspace);
            (solution, thrownSkipped, deferred) = await LoadProjectsIndividuallyAsync(
                projectPaths, loader, onDiagnostic, deadline, onProgress, cancellationToken, openTimings);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }

        // A deferred project was never opened, so it is neither loaded nor skipped: reconcile only the rest.
        var deferredSet = new HashSet<string>(deferred.Select(NormalizePath), StringComparer.OrdinalIgnoreCase);
        var attempted = deferred.Count == 0
            ? projectPaths
            : projectPaths.Where(p => !deferredSet.Contains(NormalizePath(p))).ToList();
        var reconciled = ReconcileLoads(attempted, solution, failures, thrownSkipped, onDiagnostic);
        var reconciledSolution = TransitiveProjectReferences.Close(
            CompilerInputs.Normalize(reconciled.Solution, onDiagnostic), onDiagnostic);
        return reconciled.ToResult(reconciledSolution) with
        {
            DeferredProjects = deferred,
            LoadTimings = openTimings,
            LoadedProjectByProject = true
        };
    }

    /// <summary>
    /// Opens each declared project individually, isolating a per-project load failure. Factored out
    /// (over the <see cref="IWorkspaceProjectLoader"/> seam) so the isolation logic is unit-testable
    /// without a real crashing MSBuild toolchain. Once <paramref name="deadline"/> has passed, every project
    /// not yet in the workspace is returned as deferred instead of being opened; the first project is always
    /// attempted, so a load that starts late still makes progress.
    /// </summary>
    internal static async Task<(Solution Solution, List<SkippedProject> Skipped, List<string> Deferred)> LoadProjectsIndividuallyAsync(
        IReadOnlyList<string> projectPaths,
        IWorkspaceProjectLoader loader,
        Action<string>? onDiagnostic,
        IndexDeadline? deadline,
        Action<string>? onProgress,
        CancellationToken cancellationToken,
        ICollection<ProjectTiming>? openTimings = null)
    {
        var skipped = new List<SkippedProject>();
        var deferred = new List<string>();
        var attempted = 0;
        for (var i = 0; i < projectPaths.Count; i++)
        {
            var projectPath = projectPaths[i];
            cancellationToken.ThrowIfCancellationRequested();

            // Skip a project already pulled into the workspace transitively by an earlier project's
            // reference graph — re-opening it is redundant work and can fault.
            if (loader.IsLoaded(projectPath))
                continue;

            if (attempted > 0 && deadline is { HasPassed: true })
            {
                for (var j = i; j < projectPaths.Count; j++)
                    if (!loader.IsLoaded(projectPaths[j]))
                        deferred.Add(projectPaths[j]);
                onDiagnostic?.Invoke(
                    $"The load deadline passed after opening {attempted} project(s); {deferred.Count} of the " +
                    $"{projectPaths.Count} declared project(s) were not loaded.");
                break;
            }

            attempted++;
            onProgress?.Invoke($"Loading project {i + 1}/{projectPaths.Count}: {Path.GetFileName(projectPath)}");
            // Issue #267: one open evaluates the project and every reference it pulls into the workspace.
            var projectsBefore = openTimings == null ? 0 : loader.CurrentSolution.ProjectIds.Count;
            var openWatch = Stopwatch.StartNew();
            try
            {
                await loader.OpenProjectAsync(projectPath, cancellationToken);
                openTimings?.Add(new ProjectTiming
                {
                    Phase = IndexPhaseNames.Load,
                    Project = Path.GetFileName(projectPath),
                    WallMs = openWatch.ElapsedMilliseconds,
                    ProjectsAdded = loader.CurrentSolution.ProjectIds.Count - projectsBefore
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (!IsFatal(ex))
            {
                var reason = Describe(ex);
                skipped.Add(new SkippedProject(projectPath, reason));
                onDiagnostic?.Invoke($"Skipped project '{Path.GetFileName(projectPath)}': {reason}");
            }
        }

        return (loader.CurrentSolution, skipped, deferred);
    }

    private static async Task<SolutionLoadResult> LoadPerProjectAsync(
        string solutionPath, Exception originalException, Action<string>? onDiagnostic,
        CancellationToken cancellationToken, bool enableAppleRestoreTargeting)
    {
        var projectPaths = SolutionProjectEnumerator.Enumerate(solutionPath);
        if (projectPaths.Count == 0)
        {
            // We could not enumerate any projects to isolate (unknown/unreadable solution format), so we
            // cannot do better than surfacing the ORIGINAL whole-solution failure to the caller — never
            // swallow it into an empty "successful" index.
            onDiagnostic?.Invoke(
                "Could not enumerate any project to isolate; surfacing the original solution load failure.");
            ExceptionDispatchInfo.Throw(originalException);
        }

        var failures = new ConcurrentQueue<LoadFailure>();
        var workspace = CreateWorkspace(projectPaths, enableAppleRestoreTargeting);
        RegisterFailureSink(workspace, failures, onDiagnostic);

        Solution loadedSolution;
        List<SkippedProject> thrownSkipped;
        try
        {
            var loader = new MSBuildWorkspaceProjectLoader(workspace);
            (loadedSolution, thrownSkipped, _) =
                await LoadProjectsIndividuallyAsync(
                    projectPaths, loader, onDiagnostic, deadline: null, onProgress: null, cancellationToken);
        }
        catch
        {
            // The per-project loop faulted (e.g. cancellation) before producing a solution — dispose the
            // workspace (it owns an out-of-process BuildHost) before propagating so we do not leak it.
            workspace.Dispose();
            throw;
        }

        // Reconcile first, then decide whether ANY declared project actually loaded. Presence in the
        // solution is not success — MSBuild keeps empty stubs for failed projects (issue #90).
        var reconciled = ReconcileLoads(projectPaths, loadedSolution, failures, thrownSkipped, onDiagnostic);
        if (AllDeclaredSkipped(projectPaths, loadedSolution, reconciled))
        {
            // Every declared project was skipped: this was not one bad project but a global/environment
            // failure (broken toolchain, unreadable solution, ...). Fail LOUD with the original cause
            // rather than publishing an empty index behind a partial-load warning — the very outcome
            // issue #90 set out to prevent.
            workspace.Dispose();
            onDiagnostic?.Invoke(
                "Per-project fallback loaded zero usable projects; treating as a fatal solution load failure.");
            ExceptionDispatchInfo.Throw(originalException);
        }

        var reconciledSolution = TransitiveProjectReferences.Close(
            CompilerInputs.Normalize(reconciled.Solution, onDiagnostic), onDiagnostic);
        return reconciled.ToResult(reconciledSolution);
    }

    internal sealed record LoadReconciliation(
        IReadOnlyList<SkippedProject> SkippedProjects,
        IReadOnlyList<DegradedProject> DegradedProjects,
        int UnattributedFailureCount)
    {
        internal IReadOnlyList<string> UnattributedFailureMessages { get; init; } = [];
        internal IReadOnlyList<string> WpfCodeBehindNotes { get; init; } = [];
        internal Solution Solution { get; init; } = null!;

        internal SolutionLoadResult ToResult(Solution solution) => new(solution, SkippedProjects)
        {
            DegradedProjects = DegradedProjects,
            UnattributedFailureCount = UnattributedFailureCount,
            UnattributedFailureMessages = UnattributedFailureMessages,
            WpfCodeBehindNotes = WpfCodeBehindNotes
        };
    }

    private static bool AllDeclaredSkipped(IReadOnlyList<string> declared, Solution solution, LoadReconciliation result) =>
        !solution.Projects.Any(p => p.Documents.Any()) && result.DegradedProjects.Count == 0 && declared.All(p =>
            result.SkippedProjects.Any(s => string.Equals(
                NormalizePath(s.ProjectPath), NormalizePath(p), StringComparison.OrdinalIgnoreCase)));

    // A typed ProjectId pins a failure to one TFM. A path-only failure cannot prove any of that
    // file's variants healthy, even if MSBuild returned documents; retain those documents as degraded.
    internal static LoadReconciliation ReconcileLoads(
        IReadOnlyList<string> declared, Solution solution, IReadOnlyCollection<LoadFailure> failures,
        List<SkippedProject> knownSkipped, Action<string>? onDiagnostic)
    {
        var excluded = new HashSet<ProjectId>();
        var loaded = LoadedProjectsByPath(solution);
        var ambiguousFileNames = AmbiguousFileNames(declared);
        // A diagnostic may fire before its project is in CurrentSolution, so resolve any typed ProjectId
        // to a path against the FINAL solution here rather than only at event time.
        var resolvedPaths = ResolveFailurePaths(failures, solution);
        solution = RemovePhantomOuterBuilds(solution, loaded, resolvedPaths, onDiagnostic);
        var resolvedFailures = ReclassifyTransitiveRestoreWarnings(resolvedPaths, declared, loaded, onDiagnostic);
        var attributed = new HashSet<LoadFailure>();
        var result = new List<SkippedProject>(knownSkipped);
        var degraded = new List<DegradedProject>();
        var failedVariants = new List<DegradedProject>();
        var seen = new HashSet<string>(
            result.Select(s => NormalizePath(s.ProjectPath)), StringComparer.OrdinalIgnoreCase);

        foreach (var projectPath in declared)
        {
            var wasThrown = !seen.Add(NormalizePath(projectPath));
            var projectFailures = resolvedFailures.Where(f =>
                AttributeFailure(projectPath, [f], ambiguousFileNames, attributed) != null).ToList();
            var present = loaded.TryGetValue(NormalizePath(projectPath), out var variants);

            if (!present)
            {
                if (!wasThrown)
                    result.Add(new SkippedProject(projectPath,
                        projectFailures.FirstOrDefault()?.Message ?? "project was declared in the solution but did not load"));
                continue;
            }

            var thrown = knownSkipped.FirstOrDefault(s => string.Equals(
                NormalizePath(s.ProjectPath), NormalizePath(projectPath), StringComparison.OrdinalIgnoreCase));
            if (wasThrown)
                result.RemoveAll(s => string.Equals(
                    NormalizePath(s.ProjectPath), NormalizePath(projectPath), StringComparison.OrdinalIgnoreCase));
            var expected = ReadExpectedFrameworks(projectPath);
            // A failure that only replays a restore warning is not a load failure, but only for a variant that
            // actually loaded documents: an empty stub (presence is not success) keeps every failure as its skip.
            var restoreWarnings = projectFailures.Count > 0 && variants!.Any(v => v.Documents.Any())
                ? ReadRestoreWarnings(projectPath, OutputPaths(variants))
                : [];
            var replayed = projectFailures.Where(f => IsReplayedRestoreWarning(f.Message, restoreWarnings)).ToHashSet();
            foreach (var warning in replayed)
                onDiagnostic?.Invoke(
                    $"Restore warning replayed by the load of '{Path.GetFileName(projectPath)}' (not a load failure): {warning.Message}");
            foreach (var variant in variants!)
            {
                var candidates = variant.Documents.Any()
                    ? projectFailures.Where(f => !replayed.Contains(f)).ToList()
                    : projectFailures;
                var failure = candidates.FirstOrDefault(f => f.ProjectId == variant.Id)
                    ?? candidates.FirstOrDefault(f => f.ProjectId == null);
                var reason = failure?.Message ?? thrown?.Reason;
                // The first failure is not always the one that explains the variant: keep the workload failure when the
                // variant has several, else any other failure an exclusion rule reads (a missing import, desktop
                // MSBuild, Windows tooling), so the order the failures arrive in never decides the classification.
                // A variant's own failures take precedence: a whole-load failure is read only when it has none.
                var relevantFailures = candidates.Where(f => f.ProjectId == variant.Id).ToList();
                if (relevantFailures.Count == 0)
                    relevantFailures = candidates.Where(f => f.ProjectId == null).ToList();
                if ((relevantFailures.FirstOrDefault(f => PlatformReferencePacks.IsWorkloadFailure(f.Message))
                        ?? relevantFailures.FirstOrDefault(f => ProjectExclusionClassifier.IsExclusionEvidence(f.Message))) is { } evidenceFailure)
                    reason = evidenceFailure.Message;
                var tfm = VariantFramework(variant, expected);
                if (ProjectExclusionClassifier.Classify(projectPath, tfm, projectPath, reason) != null)
                    excluded.Add(variant.Id);
                if (reason == null)
                    continue;
                failedVariants.Add(new DegradedProject(projectPath, tfm, reason)
                {
                    ProjectId = variant.Id,
                    FailureMessages = relevantFailures.Select(f => f.Message).Distinct(StringComparer.Ordinal).ToList()
                });
            }
            foreach (var failure in projectFailures.Where(f =>
                         f.ProjectId != null && !variants.Any(v => v.Id == f.ProjectId)))
                result.Add(new SkippedProject(projectPath, failure.Message));

            // Only unconditional literal declarations establish an expected set. Do not interpret
            // conditional properties or expand MSBuild expressions with a second, divergent evaluator.
            foreach (var tfm in expected)
                if (!variants.Any(v => string.Equals(VariantFramework(v, expected), tfm, StringComparison.OrdinalIgnoreCase)))
                    result.Add(new SkippedProject(projectPath, "declared target framework did not load")
                    {
                        TargetFramework = tfm
                    });
        }

        var wpf = WpfCodeBehindSynthesizer.Synthesize(solution, onDiagnostic, excluded);
        solution = wpf.Solution;
        foreach (var variant in failedVariants)
        {
            if (wpf.CoveredProjects.Contains(variant.ProjectId!)
                && variant.FailureMessages.Count > 0
                && variant.FailureMessages.All(WpfCodeBehindSynthesizer.IsMarkupFailure))
                continue;
            if (solution.GetProject(variant.ProjectId!)!.Documents.Any())
                degraded.Add(variant);
            else
                result.Add(new SkippedProject(variant.ProjectPath, variant.Reason) { TargetFramework = variant.TargetFramework });
        }

        ReportUnattributedFailures(resolvedFailures, attributed, onDiagnostic);
        var skips = result.DistinctBy(s => (NormalizePath(s.ProjectPath), s.TargetFramework)).ToList();
        var degradedVersions = degraded.DistinctBy(s => (NormalizePath(s.ProjectPath), s.TargetFramework)).ToList();
        foreach (var skip in skips)
            onDiagnostic?.Invoke($"Skipped project '{skip.ProjectName}' ({skip.TargetFramework ?? "unknown TFM"}): {skip.Reason}");
        foreach (var project in degradedVersions)
            onDiagnostic?.Invoke($"Degraded project '{Path.GetFileName(project.ProjectPath)}' ({project.TargetFramework ?? "unknown TFM"}): {project.Reason}");
        var unattributedFailures = resolvedFailures.Where(f => !attributed.Contains(f)).ToList();
        return new LoadReconciliation(skips, degradedVersions, unattributedFailures.Count)
        {
            UnattributedFailureMessages = unattributedFailures.Select(f => f.Message).Distinct(StringComparer.Ordinal).ToList(),
            WpfCodeBehindNotes = wpf.Notes,
            Solution = solution
        };
    }

    // MSBuildWorkspace can emit both the requested inner build and an outer build for the
    // empty entry in a semicolon-delimited TargetFrameworks property. The outer build has
    // shared sources but no Compile target and cannot provide a usable compilation.
    private static Solution RemovePhantomOuterBuilds(
        Solution solution, Dictionary<string, List<Project>> loaded,
        List<LoadFailure> failures, Action<string>? onDiagnostic)
    {
        var compileFailures = failures.Where(f => f.Message.Contains(
            "Project does not contain 'Compile' target", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (compileFailures.Length == 0)
            return solution;

        foreach (var (path, projects) in loaded)
        {
            if (projects.Count != 2)
                continue;
            var matching = compileFailures.Where(f => f.ProjectPath != null
                ? string.Equals(f.ProjectPath, path, StringComparison.OrdinalIgnoreCase)
                : f.ProjectId == null && MentionsName(f.Message, path)).ToArray();
            if (matching.Length == 0 || ReadExpectedFrameworks(path) is not [var tfm]
                || !HasBlankTargetFrameworkEntry(path))
                continue;

            var inner = projects.FirstOrDefault(p => string.Equals(
                ProjectIdentityFactory.ExtractParentheticalSuffix(p.Name), tfm, StringComparison.OrdinalIgnoreCase)
                && p.Documents.Any() && p.MetadataReferences.Count > 1);
            if (inner == null)
                continue;
            var outer = projects.Single(p => p.Id != inner.Id);
            if (ProjectIdentityFactory.ExtractParentheticalSuffix(outer.Name) != null
                || matching.Any(f => f.ProjectId != null && f.ProjectId != outer.Id))
                continue;

            foreach (var dependent in solution.Projects.Where(p => p.Id != inner.Id && p.Id != outer.Id))
            {
                if (!dependent.ProjectReferences.Any(r => r.ProjectId == outer.Id))
                    continue;
                var references = dependent.ProjectReferences.Select(r => r.ProjectId == outer.Id
                    ? new ProjectReference(inner.Id, r.Aliases, r.EmbedInteropTypes)
                    : r).Distinct();
                solution = solution.WithProjectReferences(dependent.Id, references);
            }

            solution = solution.RemoveProject(outer.Id);
            projects.Remove(outer);
            foreach (var failure in matching)
                failures.Remove(failure);
            onDiagnostic?.Invoke($"Discarded an empty TargetFrameworks build for '{Path.GetFileName(path)}'; retained '{tfm}'.");
        }

        return solution;
    }

    private static bool HasBlankTargetFrameworkEntry(string path)
    {
        try
        {
            var xml = System.Xml.Linq.XDocument.Load(path);
            return xml.Descendants().Any(e => e.Name.LocalName == "TargetFrameworks"
                && e.Value.Contains(';') && e.Value.Split(';').Any(string.IsNullOrWhiteSpace));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return false;
        }
    }

    // A loaded project the solution does not declare (reached through a project reference) replays its own
    // restore warnings too. Such a failure is owned by the project it names ("processing the file '<path>'")
    // or by its typed owner; it is dropped, with a diagnostic, only when that project loaded documents and the
    // text is a Warning-only entry of that project's own assets file. Everything else is left for attribution.
    private static List<LoadFailure> ReclassifyTransitiveRestoreWarnings(
        List<LoadFailure> failures, IReadOnlyList<string> declared,
        Dictionary<string, List<Project>> loaded, Action<string>? onDiagnostic)
    {
        var declaredPaths = declared.Select(NormalizePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = new List<LoadFailure>(failures.Count);
        foreach (var failure in failures)
        {
            // A message that names a file is owned by that file alone; the typed owner is only for messages naming none.
            var owner = ProcessedFilePath(failure.Message) is { } named ? NormalizePath(named) : failure.ProjectPath;
            if (owner != null && !declaredPaths.Contains(owner)
                && loaded.TryGetValue(owner, out var variants) && HasDocuments(variants, failure.ProjectId)
                && IsReplayedRestoreWarning(failure.Message, ReadRestoreWarnings(owner, OutputPaths(variants))))
            {
                onDiagnostic?.Invoke(
                    $"Restore warning replayed by the load of '{Path.GetFileName(owner)}' (not a load failure): {failure.Message}");
                continue;
            }
            kept.Add(failure);
        }
        return kept;
    }

    // A typed ProjectId must name a variant with documents; without one every loaded variant must have them.
    private static bool HasDocuments(List<Project> variants, ProjectId? typed) =>
        typed != null && variants.FirstOrDefault(v => v.Id == typed) is { } variant
            ? variant.Documents.Any()
            : variants.All(v => v.Documents.Any());

    private static string? ProcessedFilePath(string message)
    {
        const string marker = "processing the file '";
        var start = message.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return null;
        start += marker.Length;
        var end = message.IndexOf('\'', start);
        return end > start ? message[start..end] : null;
    }

    // MSBuildWorkspace reports an MSBuild WARNING raised during the design-time load as a Failure diagnostic
    // ("Msbuild failed when processing the file '<project>' with message: <text>"). The load replays every
    // warning NuGet recorded in the project's assets file during restore (for example an authenticated feed's
    // first 401 before its credential provider answered, or a vulnerability notice), so a project whose
    // packages restored and whose code loaded was reported degraded. Such a diagnostic is reclassified ONLY when
    // its text ends with the exact message of a Warning-only entry in that project's own assets file, and only
    // for a variant that loaded documents; anything else, an empty stub and a project that did not load keep it.
    internal static bool IsReplayedRestoreWarning(string message, IReadOnlyCollection<string> restoreWarnings)
    {
        var text = message.TrimEnd();
        return restoreWarnings.Any(warning => text.EndsWith(": " + warning, StringComparison.Ordinal));
    }

    private static IEnumerable<string> OutputPaths(IEnumerable<Project> variants) =>
        variants.Select(v => v.CompilationOutputInfo.AssemblyPath).OfType<string>().Where(p => p.Length > 0);

    // The messages recorded ONLY at Warning level in the project's assets file. The default location is
    // '<project dir>/obj/project.assets.json'; a repository that moves its output (UseArtifactsOutput, or a
    // BaseIntermediateOutputPath) keeps the file in MSBuildProjectExtensionsPath, an ancestor of the intermediate
    // output the load reports for each variant (<paramref name="intermediateOutputs"/>: its compilation output paths).
    // A file found there, or at the artifacts location a literal Directory.Build.props setting names, counts only
    // when it records this very project.
    internal static IReadOnlyCollection<string> ReadRestoreWarnings(
        string projectPath, IEnumerable<string>? intermediateOutputs = null)
    {
        try
        {
            foreach (var assets in AssetsFileCandidates(projectPath, intermediateOutputs))
            {
                if (!File.Exists(assets))
                    continue;
                using var stream = File.OpenRead(assets);
                using var document = System.Text.Json.JsonDocument.Parse(stream);
                if (assets != DefaultAssetsFile(projectPath) && !IsAssetsFileOf(document.RootElement, projectPath))
                    continue;
                return WarningsOf(document.RootElement);
            }
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private static string DefaultAssetsFile(string projectPath) =>
        Path.Combine(Path.GetDirectoryName(projectPath) ?? ".", "obj", "project.assets.json");

    internal static IEnumerable<string> AssetsFileCandidates(string projectPath, IEnumerable<string>? intermediateOutputs)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var all = new List<string> { DefaultAssetsFile(projectPath) };
        foreach (var output in intermediateOutputs ?? [])
        {
            var dir = Path.GetDirectoryName(output);
            for (var depth = 0; dir != null && depth < 4; depth++, dir = Path.GetDirectoryName(dir))
                all.Add(Path.Combine(dir, "project.assets.json"));
        }
        if (ArtifactsObjDirectory(projectPath) is { } artifacts)
            all.Add(Path.Combine(artifacts, "project.assets.json"));
        return all.Where(seen.Add);
    }

    // '<ArtifactsPath>/obj/<project name>' for a project under UseArtifactsOutput, read from the nearest
    // Directory.Build.props that sets ArtifactsPath as a literal (optionally under $(MSBuildThisFileDirectory)).
    // The repository is untrusted: the walk stops at the directory holding the checkout's .git entry (so nothing
    // outside the repository is read), and the file is read with DTDs prohibited and a size cap.
    private const long MaxPropsBytes = 1024 * 1024;

    internal static string? ArtifactsObjDirectory(string projectPath)
    {
        for (var dir = Path.GetDirectoryName(projectPath); dir != null; dir = Path.GetDirectoryName(dir))
        {
            var props = Path.Combine(dir, "Directory.Build.props");
            var isCheckoutRoot = Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git"));
            if (!File.Exists(props))
            {
                if (isCheckoutRoot)
                    return null;
                continue;
            }
            try
            {
                if (new FileInfo(props).Length > MaxPropsBytes)
                    return null;
                var settings = new System.Xml.XmlReaderSettings
                {
                    DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersFromEntities = 0,
                    MaxCharactersInDocument = MaxPropsBytes
                };
                using var reader = System.Xml.XmlReader.Create(props, settings);
                var elements = System.Xml.Linq.XDocument.Load(reader).Descendants().ToList();
                string? Literal(string name) => elements
                    .Where(e => e.Name.LocalName == name && !e.AncestorsAndSelf().Any(a => a.Attribute("Condition") != null))
                    .Select(e => e.Value.Trim()).FirstOrDefault();
                var artifacts = Literal("ArtifactsPath");
                if (!string.Equals(Literal("UseArtifactsOutput"), "true", StringComparison.OrdinalIgnoreCase) || artifacts == null)
                    return null;
                const string thisDirectory = "$(MSBuildThisFileDirectory)";
                if (artifacts.StartsWith(thisDirectory, StringComparison.Ordinal))
                    artifacts = Path.Combine(dir, artifacts[thisDirectory.Length..]);
                else if (artifacts.Contains("$(", StringComparison.Ordinal) || !Path.IsPathRooted(artifacts))
                    return null;
                return Path.Combine(Path.GetFullPath(artifacts), "obj", Path.GetFileNameWithoutExtension(projectPath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException
                or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                return null;
            }
        }
        return null;
    }

    // A file at a moved location counts only when it records this very project.
    private static bool IsAssetsFileOf(System.Text.Json.JsonElement root, string projectPath)
    {
        var recorded = root.TryGetProperty("project", out var project) && project.ValueKind == System.Text.Json.JsonValueKind.Object
            && project.TryGetProperty("restore", out var restore) && restore.ValueKind == System.Text.Json.JsonValueKind.Object
            && restore.TryGetProperty("projectPath", out var path) && path.ValueKind == System.Text.Json.JsonValueKind.String
                ? path.GetString()
                : null;
        return recorded != null && string.Equals(NormalizePath(recorded), NormalizePath(projectPath), StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyCollection<string> WarningsOf(System.Text.Json.JsonElement root)
    {
        if (!root.TryGetProperty("logs", out var logs) || logs.ValueKind != System.Text.Json.JsonValueKind.Array)
            return [];
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        var others = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in logs.EnumerateArray())
        {
            if (entry.ValueKind == System.Text.Json.JsonValueKind.Object
                && entry.TryGetProperty("message", out var text) && text.ValueKind == System.Text.Json.JsonValueKind.String
                && text.GetString()?.Trim() is { Length: > 0 } message)
            {
                var isWarning = entry.TryGetProperty("level", out var level)
                    && level.ValueKind == System.Text.Json.JsonValueKind.String
                    && string.Equals(level.GetString(), "Warning", StringComparison.OrdinalIgnoreCase);
                (isWarning ? warnings : others).Add(message);
            }
        }
        // A message also recorded at another level (an error under another target graph) is never reclassified.
        warnings.ExceptWith(others);
        return warnings;
    }

    private static string? VariantFramework(Project project, IReadOnlyList<string> expected)
    {
        var suffix = ProjectIdentityFactory.ExtractParentheticalSuffix(project.Name);
        if (suffix != null && ProjectIdentityFactory.LooksLikeTfm(suffix))
            return suffix;
        return expected.Count == 1 ? expected[0] : null;
    }

    internal static IReadOnlyList<string> ReadExpectedFrameworks(string? path)
    {
        if (path == null) return [];
        try
        {
            var xml = System.Xml.Linq.XDocument.Load(path);
            var properties = xml.Descendants().Where(e =>
                e.Name.LocalName is "TargetFramework" or "TargetFrameworks").ToList();
            if (properties.Any(e => e.AncestorsAndSelf().Any(a => a.Attribute("Condition") != null)
                                    || e.Value.Contains("$(", StringComparison.Ordinal)))
                return [];
            return properties.SelectMany(e => e.Value.Split(';',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Where(ProjectIdentityFactory.LooksLikeTfm).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            return []; // Failure diagnostics, not a static XML guess, remain authoritative.
        }
    }

    // File names that occur more than once across the declared projects — a failure diagnostic that only
    // mentions such a name cannot be attributed to a single project without ambiguity, so we refuse the
    // file-name fallback for them (a monorepo routinely has several 'Build.csproj'/'Utils.csproj').
    private static HashSet<string> AmbiguousFileNames(IReadOnlyList<string> declared)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in declared)
        {
            var name = Path.GetFileName(path);
            counts[name] = counts.TryGetValue(name, out var c) ? c + 1 : 1;
        }
        return counts.Where(kv => kv.Value > 1)
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // Fills in each failure's owning-project path from its typed ProjectId when the path was not already
    // resolvable at event time (the project may only appear in the solution once loading finishes).
    private static List<LoadFailure> ResolveFailurePaths(
        IReadOnlyCollection<LoadFailure> failures, Solution solution)
    {
        var resolved = new List<LoadFailure>(failures.Count);
        foreach (var failure in failures)
        {
            if (failure.ProjectPath == null && failure.ProjectId != null)
            {
                var filePath = solution.GetProject(failure.ProjectId)?.FilePath;
                resolved.Add(filePath != null ? failure with { ProjectPath = NormalizePath(filePath) } : failure);
            }
            else
            {
                resolved.Add(failure);
            }
        }
        return resolved;
    }

    // Surfaces the honest completeness caveat: FAILURE diagnostics that could not be tied to any declared
    // project (e.g. an ambiguous shared file name we refused to guess at) are still reported raw, but the
    // structured skipped list may be incomplete — say so rather than silently dropping them.
    private static void ReportUnattributedFailures(
        IReadOnlyList<LoadFailure> failures, HashSet<LoadFailure> attributed, Action<string>? onDiagnostic)
    {
        var unattributed = failures.Count(f => !attributed.Contains(f));
        if (unattributed > 0)
            onDiagnostic?.Invoke(
                $"Note: {unattributed} load-failure diagnostic(s) could not be attributed to a specific " +
                "declared project; the skipped-project list may be incomplete (see the raw diagnostics above).");
    }

    private static Dictionary<string, List<Project>> LoadedProjectsByPath(Solution solution)
    {
        var map = new Dictionary<string, List<Project>>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in solution.Projects)
        {
            if (project.FilePath == null)
                continue;
            var key = NormalizePath(project.FilePath);
            if (!map.TryGetValue(key, out var variants))
                map[key] = variants = new List<Project>();
            variants.Add(project);
        }
        return map;
    }

    // Attributes a FAILURE diagnostic to a declared project, most reliable signal first:
    //   1. the diagnostic's typed owning-project path (from a ProjectDiagnostic's ProjectId) matches;
    //   2. an UNTYPED diagnostic message quotes the project's absolute path;
    //   3. an UNTYPED message mentions the project's file name AND that name is unique among declared
    //      projects.
    // Passes 2 and 3 deliberately ignore failures that already carry a resolved owning project: such a
    // diagnostic is attributable ONLY to its own project (pass 1), never to a sibling it merely mentions
    // (e.g. project A's failure naming a referenced B.csproj must not mark a valid empty B as skipped).
    // Records the chosen failure in <paramref name="attributed"/> and returns it, or null if none matched.
    private static LoadFailure? AttributeFailure(
        string projectPath, IReadOnlyList<LoadFailure> failures, HashSet<string> ambiguousFileNames,
        HashSet<LoadFailure> attributed)
    {
        var fullPath = NormalizePath(projectPath);
        var fileName = Path.GetFileName(projectPath);

        foreach (var failure in failures)
            if (failure.ProjectPath != null &&
                string.Equals(failure.ProjectPath, fullPath, StringComparison.OrdinalIgnoreCase))
                return Attribute(failure, attributed);

        foreach (var failure in failures)
            if (failure.ProjectPath == null && failure.ProjectId == null &&
                MentionsName(failure.Message, fullPath))
                return Attribute(failure, attributed);

        if (!ambiguousFileNames.Contains(fileName))
            foreach (var failure in failures)
                if (failure.ProjectPath == null && failure.ProjectId == null &&
                    MentionsName(failure.Message, fileName))
                    return Attribute(failure, attributed);

        return null;
    }

    // A name counts only as a whole token: 'Mcp.csproj' is not mentioned by '.../Sextant.Mcp.csproj'.
    private static bool MentionsName(string message, string name)
    {
        for (var i = message.IndexOf(name, StringComparison.OrdinalIgnoreCase); i >= 0;
             i = message.IndexOf(name, i + 1, StringComparison.OrdinalIgnoreCase))
        {
            var before = i == 0 ? ' ' : message[i - 1];
            var end = i + name.Length;
            var after = end >= message.Length ? ' ' : message[end];
            // A '.' ending a sentence (followed by nothing or whitespace) is a boundary, not part of a longer name.
            var sentenceEnd = after == '.' && (end + 1 >= message.Length || char.IsWhiteSpace(message[end + 1]));
            if (!IsNameChar(before) && (sentenceEnd || !IsNameChar(after)))
                return true;
        }
        return false;

        static bool IsNameChar(char ch) => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-';
    }

    private static LoadFailure Attribute(LoadFailure failure, HashSet<LoadFailure> attributed)
    {
        attributed.Add(failure);
        return failure;
    }

    private static void RegisterFailureSink(
        MSBuildWorkspace workspace, ConcurrentQueue<LoadFailure> failures, Action<string>? onDiagnostic)
    {
        workspace.RegisterWorkspaceFailedHandler(e =>
        {
            if (e.Diagnostic.Kind != WorkspaceDiagnosticKind.Failure)
                return;

            // Prefer the diagnostic's typed owning project (when Roslyn reports a ProjectDiagnostic) so
            // attribution keys on project identity, not brittle message-substring matching. The path may
            // not be resolvable yet (the project can be absent from CurrentSolution at event time), so we
            // also carry the ProjectId for a late resolve in ReconcileLoads.
            ProjectId? projectId = null;
            string? projectPath = null;
            if (e.Diagnostic is ProjectDiagnostic projectDiagnostic)
            {
                projectId = projectDiagnostic.ProjectId;
                var filePath = workspace.CurrentSolution.GetProject(projectId)?.FilePath;
                if (filePath != null)
                    projectPath = NormalizePath(filePath);
            }

            failures.Enqueue(new LoadFailure(projectId, projectPath, e.Diagnostic.Message));
            // Forward the raw message so downstream consumers (e.g. SolutionEvaluationProbe) still see it.
            onDiagnostic?.Invoke(e.Diagnostic.Message);
        });
    }

    // A captured WorkspaceFailed FAILURE diagnostic: the owning project's typed id and/or absolute path
    // when Roslyn reported it (else null), plus the raw human-readable message.
    internal sealed record LoadFailure(ProjectId? ProjectId, string? ProjectPath, string Message);

    private static string Describe(Exception ex) => $"{ex.GetType().Name}: {ex.Message}";

    // A process-fatal exception is never "one bad project" — it must abort the whole load rather than be
    // masked as a per-project skip. Used as an exception filter so these propagate untouched.
    private static bool IsFatal(Exception ex) =>
        ex is OutOfMemoryException or InsufficientMemoryException or AccessViolationException;

    private static string NormalizePath(string path) => Path.GetFullPath(path);

    /// <summary>Seam over the accumulating workspace so the per-project isolation loop can be tested
    /// with a fake loader (one project deliberately throwing) — no real MSBuild required.</summary>
    internal interface IWorkspaceProjectLoader
    {
        Solution CurrentSolution { get; }
        bool IsLoaded(string projectPath);
        Task OpenProjectAsync(string projectPath, CancellationToken cancellationToken);
    }

    private sealed class MSBuildWorkspaceProjectLoader(MSBuildWorkspace workspace) : IWorkspaceProjectLoader
    {
        public Solution CurrentSolution => workspace.CurrentSolution;

        public bool IsLoaded(string projectPath) =>
            workspace.CurrentSolution.Projects.Any(
                p => p.FilePath != null &&
                     string.Equals(NormalizePath(p.FilePath), NormalizePath(projectPath), StringComparison.OrdinalIgnoreCase));

        public Task OpenProjectAsync(string projectPath, CancellationToken cancellationToken) =>
            workspace.OpenProjectAsync(projectPath, cancellationToken: cancellationToken);
    }
}

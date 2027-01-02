using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Sextant.Core;
using Sextant.Store;
using Microsoft.CodeAnalysis;
using Microsoft.Data.Sqlite;

namespace Sextant.Indexer;

public sealed class IndexOrchestrator
{
    private readonly IndexDatabase _db;
    private readonly Action<string>? _log;
    private readonly bool _useDocumentExtractor;
    private readonly ExtractionParallelismOptions _parallelism;
    private readonly IndexProfileDescriptor _profile;
    private readonly IGitStateProbe _gitStateProbe;

    public IndexOrchestrator(
        IndexDatabase db,
        Action<string>? log = null,
        bool useDocumentExtractor = false,
        ExtractionParallelismOptions? parallelism = null,
        IndexProfileDescriptor? profile = null,
        IGitStateProbe? gitStateProbe = null)
    {
        _db = db;
        _log = log;
        _useDocumentExtractor = useDocumentExtractor;
        _parallelism = parallelism ?? ExtractionParallelismOptions.Default;
        // Default to the "everything on" profile so a construction that does not specify one keeps the
        // pre-profile behavior of building every optional feature (behavior-preserving for tests and
        // any direct caller). Production entry points pass the configured profile explicitly.
        _profile = profile ?? IndexProfileDescriptor.Full;
        // The git-state probe (issue #49) pins HEAD/tree/status for a pass and re-verifies it before
        // publish. Defaults to the real git-backed probe; tests inject a fake to simulate a mid-pass move.
        _gitStateProbe = gitStateProbe ?? GitStateProbe.Default;
    }

    /// <summary>
    /// Discovers the submodules under a repository root (defaults to <see cref="SubmoduleDiscovery.DiscoverAsync"/>,
    /// which runs git). Tests substitute a fixed list so the Phase-12 provider path runs over an in-memory
    /// workspace without a real submodule checkout.
    /// </summary>
    internal Func<string, Task<List<SubmoduleInfo>>> SubmoduleDiscoverer
    {
        get => root => _discoverSubmodules(root, null);
        init => _discoverSubmodules = (root, _) => value(root);
    }

    // The default reports git failures; a substituted discoverer has none to report.
    private Func<string, Action<GitCallFailure>?, Task<List<SubmoduleInfo>>> _discoverSubmodules =
        SubmoduleDiscovery.DiscoverAsync;

    /// <summary>
    /// Where the run keeps the bytes of every source file it hashes (issue #244), so each published snapshot serves
    /// its own source text even after the checkout moves to another commit. Null (the default, the local
    /// CLI/daemon) keeps nothing; the index service's worker sets it.
    /// </summary>
    public SourceTextStore? SourceTexts { get; init; }

    /// <summary>
    /// The service can lend its single writer while the local run does no catalog work. Only the
    /// sequential consumer opens these scopes, outside transactions and with no live readers.
    /// Disposal waits for any borrower before the next catalog access, including on unwind.
    /// </summary>
    public Func<IAsyncDisposable>? LendWriter { get; init; }

    /// <summary>Like <see cref="LendWriter"/>, with the run ID whose staging rows the borrower
    /// must leave alone. Takes precedence when both callbacks are supplied.</summary>
    public Func<long, IAsyncDisposable>? LendWriterForRun { get; init; }

    /// <summary>Also identifies repositories whose provider rows this run may reuse. The set
    /// is stable until the loan returns. Takes precedence over the other lending callbacks.</summary>
    public Func<long, IReadOnlySet<long>, IAsyncDisposable>? LendWriterWithProviders { get; init; }

    /// <summary>One non-generated document paired with its project's compilation, the unit of parallel
    /// per-document extraction. The semantic model is built inside the worker so each model is used on
    /// a single thread; the compilation is immutable and safely shared.</summary>
    private readonly record struct OccurrenceDoc(
        Compilation Compilation, SyntaxTree Tree, Func<IAssemblySymbol, long?> ResolveTargetProject);

    public async Task IndexSolutionAsync(
        Solution solution,
        IProgress<IndexingProgress>? progress = null,
        IndexingMetrics? metrics = null,
        CancellationToken cancellationToken = default,
        IReadOnlySet<string>? projectCanonicalFilter = null,
        SnapshotContext? snapshotContext = null,
        bool enableSnapshots = true,
        OverlayContext? overlay = null,
        string? workingTreeDelta = null,
        string? fallbackReason = null,
        GitStatePin? gitStatePin = null,
        IReadOnlyList<SolutionMembership>? solutionMembership = null,
        CompileCostHints? compileCostHints = null)
    {
        var totalStopwatch = Stopwatch.StartNew();
        var phaseStopwatch = new Stopwatch();
        PhaseMetric? currentPhase = null;
        // Issue #267: each phase's CPU time (this process and its exited children) beside its wall-clock time.
        var phaseCpu = default(ProcessCpuClock);

        void StampCpu(PhaseMetric phase)
        {
            var (self, children) = ProcessCpuClock.Now().Since(phaseCpu);
            phase.CpuMs = self;
            phase.ChildCpuMs = children;
        }

        void StartPhase(string phaseName)
        {
            // Finish (and stamp Completed) the previous phase *before* honoring cancellation, so a
            // fully-finished phase is never left marked Running when cancellation lands between phases.
            FinishPhase();
            ThrowIfCancelled();
            currentPhase = new PhaseMetric { Name = phaseName };
            metrics?.Phases.Add(currentPhase);
            if (metrics != null)
                phaseCpu = ProcessCpuClock.Now();
            phaseStopwatch.Restart();
        }

        void FinishPhase()
        {
            if (currentPhase == null) return;
            phaseStopwatch.Stop();
            currentPhase.DurationMs = phaseStopwatch.ElapsedMilliseconds;
            if (metrics != null)
                StampCpu(currentPhase);
            currentPhase.Status = IndexRunStatus.Completed;
            currentPhase = null;
        }

        void EnterProject()
        {
            ThrowIfCancelled();
            if (currentPhase != null) currentPhase.ProjectsProcessed++;
        }

        // Cooperative cancellation point. Before unwinding it records the interrupted phase's
        // partial duration + Cancelled status and the run-level Cancelled outcome, so per-phase and
        // per-run metrics recorded up to this point survive the cancellation.
        void ThrowIfCancelled()
        {
            if (!cancellationToken.IsCancellationRequested) return;
            if (currentPhase is { Status: IndexRunStatus.Running })
            {
                phaseStopwatch.Stop();
                currentPhase.DurationMs = phaseStopwatch.ElapsedMilliseconds;
                if (metrics != null)
                    StampCpu(currentPhase);
                currentPhase.Status = IndexRunStatus.Cancelled;
            }
            if (metrics != null)
            {
                totalStopwatch.Stop();
                metrics.TotalDurationMs = totalStopwatch.ElapsedMilliseconds;
                metrics.Status = IndexRunStatus.Cancelled;
                metrics.FailureReason = "cancelled";
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        ThrowIfCancelled();

        var conn = _db.GetConnection();
        var projectStore = new ProjectStore(conn);
        var symbolStore = new SymbolStore(conn);
        var referenceStore = new ReferenceStore(conn);
        var callGraphStore = new CallGraphStore(conn);
        var relationshipStore = new RelationshipStore(conn);
        var dependencyStore = new ProjectDependencyStore(conn);
        var snapshotDependencyStore = new SnapshotDependencyStore(conn);
        var apiSurfaceStore = new ApiSurfaceStore(conn);

        // One shared file/version engine for the whole run. All stores that resolve a source path to a
        // file_version_id (symbols, occurrences, comments) route through it so path→id resolution is
        // single-sourced, cached, and — because it is only touched by the sequential symbol phase and
        // the single occurrence-persistence consumer — deterministic (Phase 6).
        var fileStore = new FileStore(conn) { SourceTexts = SourceTexts };
        symbolStore.Files = fileStore;
        referenceStore.Files = fileStore;
        callGraphStore.Files = fileStore;
        relationshipStore.Files = fileStore;

        var solutionStore = new SolutionStore(conn);
        var runStore = new IndexRunStore(conn);

        // Map each Roslyn project instance to its stored logical-project row. Keyed by the Roslyn
        // ProjectId (unique per instance) rather than the csproj file path, so the multiple
        // evaluated-TFM instances of one multi-targeted csproj map to distinct logical projects
        // instead of collapsing onto a single id (which would make DeleteByProject cross-TFM).
        var projectRoslynToId = new Dictionary<ProjectId, long>();
        // The repository-relative path and target framework of every NON-provider project version this run
        // indexes, and the binding counts persisted for each, folded into the recorded coverage at publish.
        var bindingProjectPaths = new Dictionary<long, (string Path, string? TargetFramework, string? CheckoutPath)>();
        var bindingCounts = new Dictionary<long, BindingCounter>();
        // The same for the provider project versions this run EXTRACTS (a reused provider keeps its recorded
        // block), kept apart so the parent's binding block never counts a provider's projects (issue #233).
        var providerBindingPaths = new Dictionary<long, (string Path, string? TargetFramework)>();
        var providerBindingCounts = new Dictionary<long, BindingCounter>();
        // Logical-project rows this run is responsible for (re)building. For a full index it is every
        // registered project; for an incremental rebuild the orchestrator is handed a canonical-id
        // filter naming the invalidated project closure, and only those projects are reset and
        // re-extracted. Registration and dependency recording always cover every project so the
        // cross-project reference/usage mapping and the dependency graph stay complete.
        var processSet = new HashSet<ProjectId>();
        var catalog = new SymbolCatalog();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Feature gates (Phase 8). Calls, references, and relationships are core and always built; the
        // profile only gates the optional add-ons. Dataflow rows (argument/return flow) are the deep
        // profile's extended evidence; comments are their own phase. When a feature is off the indexer
        // does not persist its rows so the optional tables stay empty and the run is cheaper.
        var persistDataflow = _profile.Has(IndexFeature.Dataflow);
        var extractComments = _profile.Has(IndexFeature.Comments);

        // Open a staging generation and a single bounded, batched write session for the whole run.
        // The session replaces per-row implicit transactions with a small number of explicit,
        // project-bounded batches; the run scope keeps the previous complete generation visible until
        // this one is published, and abandons the staging generation if the run fails or is cancelled.
        using var runScope = runStore.BeginScope(
            metrics?.Mode ?? "full", now,
            _profile.ConfigurationHash, _profile.Profile, (long)_profile.Features);
        using var session = _db.BeginWriteSession(
            detail: snapshotContext is null ? null : $"repository={snapshotContext.RepositoryRemoteUrl} branch={snapshotContext.BranchName} commit={snapshotContext.CommitSha}");
        Func<IAsyncDisposable>? lendWriter = LendWriterForRun is { } lend ? () => lend(runScope.RunId) : LendWriter;
        var providerRepositories = new HashSet<long>();
        if (LendWriterWithProviders is { } lendWithProviders)
            lendWriter = () => lendWithProviders(runScope.RunId, providerRepositories);
        // A checkpoint without a long computation still admits an already queued borrower. Never
        // interrupt an open batch, including the final transaction that selects the snapshot.
        ValueTask YieldBetweenBatches() => LendIfIdle()?.DisposeAsync() ?? ValueTask.CompletedTask;
        // The session is a raw BEGIN on the shared connection: a publish that borrowed the writer while it
        // is open would write inside this run's transaction. Lend only while no batch is open.
        IAsyncDisposable? LendIfIdle() => !session.IsOpen ? lendWriter?.Invoke() : null;

        using var symbolInsert = symbolStore.CreateInsertCommand();
        using var referenceInsert = referenceStore.CreateInsertCommand();
        using var relationshipInsert = relationshipStore.CreateInsertCommand();
        using var callGraphInsert = callGraphStore.CreateInsertCommand();
        var argumentFlowStore = new ArgumentFlowStore(conn);
        var returnFlowStore = new ReturnFlowStore(conn);
        using var argumentFlowInsert = argumentFlowStore.CreateInsertCommand();
        using var returnFlowInsert = returnFlowStore.CreateInsertCommand();
        // No transaction is open yet: the git probes below run outside the write lock. Every write section Begin()s
        // and ends with Release() (or Complete() at the publish), so the lock is held only while rows are written
        // (issue #344).

        // Discover submodules from the repo root
        var submodules = new List<SubmoduleInfo>();
        var repoRoot = ResolveRepoRoot(solution, snapshotContext);
        if (repoRoot != null)
        {
            await using var publish = LendIfIdle();
            submodules = string.IsNullOrEmpty(snapshotContext?.CheckoutDir)
                ? await SubmoduleDiscoverer(repoRoot)
                : await CheckoutSubmoduleDiscovery.DiscoverVerifiedAsync(_discoverSubmodules, repoRoot, cancellationToken);
            if (submodules.Count > 0)
                _log?.Invoke($"Discovered {submodules.Count} submodule(s)");
        }

        // Phase 9 snapshot coordination. Resolve the repository/commit coordinates (git, or injected for
        // tests); when none can be resolved this stays the pre-Phase-9 mutable-row path (legacy DB, or a
        // no-git temp workspace), so existing behavior and the temp-dir test suite are unchanged.
        // enableSnapshots is a caller override: a multi-solution repo shares ONE snapshot identity across
        // its solutions (commit+tree+schema+analyzer+config+toolchain — no solution component), so the
        // daemon disables snapshots there to avoid solution 2+ idempotently attaching to solution 1's
        // snapshot and silently skipping its own indexing. An explicitly injected snapshotContext always
        // wins (tests), so this only gates the auto-resolved git path.
        var isFullIndex = projectCanonicalFilter == null;
        var effectiveCtx = snapshotContext ?? (enableSnapshots ? TryResolveSnapshotContext(repoRoot) : null);

        // Issue #49: pin the git state (HEAD/tree/working-tree status) this pass is bound to and
        // re-verify it right before the atomic publish, so a mid-pass HEAD or working-tree move aborts
        // the pass instead of publishing a torn generation. A baseline threaded in by the reconciler
        // (captured before ITS status read) is authoritative; otherwise, on the auto-resolved git path
        // (no injected snapshotContext, a real repo root), capture the baseline here BEFORE the
        // extraction phases read any source bytes. When a snapshotContext is injected (tests) with no
        // pin, verification is skipped so the snapshot test suite stays byte-identical.
        var gitStateBaseline = gitStatePin;
        if (gitStateBaseline == null && effectiveCtx != null && snapshotContext == null && repoRoot != null)
            gitStateBaseline = _gitStateProbe.Capture(repoRoot);

        // The guard is active when a git-backed identity is in play AND a pin is expected for this pass:
        // the reconciler threads one, and the auto git path (no injected context) captured one just above.
        // An injected snapshotContext with NO pin (the snapshot unit-test path) is intentionally unguarded,
        // so those runs stay byte-identical.
        var gitStateGuardActive = effectiveCtx != null && repoRoot != null
            && (gitStatePin != null || snapshotContext == null);

        // Issue #49 (fail-closed anchoring): the baseline pin MUST exist and anchor to the EXACT commit/
        // tree that feeds the snapshot identity (effectiveCtx). A null capture — or a HEAD/tree that
        // disagrees with effectiveCtx — means git moved between context resolution and the pin capture, so
        // the snapshot identity (commit X) would disagree with the state its sources are read at. Abort
        // BEFORE any work rather than publish a torn generation; the bounded retry re-resolves both
        // together over the settled tree. effectiveCtx.CommitSha/TreeSha come from the same `rev-parse`
        // commands as the pin, so on a stable tree they are byte-equal and this never spuriously fires.
        if (gitStateGuardActive
            && (gitStateBaseline == null
                || !string.Equals(gitStateBaseline.Head, effectiveCtx!.CommitSha, StringComparison.Ordinal)
                || (effectiveCtx.TreeSha != null
                    && !string.Equals(gitStateBaseline.Tree, effectiveCtx.TreeSha, StringComparison.Ordinal))))
        {
            if (metrics != null)
            {
                totalStopwatch.Stop();
                metrics.TotalDurationMs = totalStopwatch.ElapsedMilliseconds;
                metrics.Status = IndexRunStatus.Cancelled;
                metrics.FailureReason = "git state moved before indexing began; aborted without publishing (issue #49)";
            }
            throw new GitStateMovedException(
                "The git HEAD/tree could not be pinned to the resolved snapshot context before indexing " +
                "(it moved or was unavailable); the pass was aborted before publishing. A subsequent pass " +
                "over the stable tree will publish the correct snapshot (issue #49).");
        }

        // Fingerprinting reads workspace texts and may run generators. Keep it outside the writer lock.
        var reuseEnabled = isFullIndex && _useDocumentExtractor && workingTreeDelta == null
            && effectiveCtx is { Coverage: { UnattributedLoadFailures: 0 }, RebuildGeneration: null }
            && Environment.GetEnvironmentVariable("SEXTANT_SERVICE_PROJECT_REUSE")?.ToLowerInvariant() is not ("false" or "0" or "off");
        var projectInputs = reuseEnabled ? new ProjectInputs(_profile.ConfigurationHash, effectiveCtx!, submodules, repoRoot) : null;
        Dictionary<ProjectId, string> inputs;
        await using (LendIfIdle())
            inputs = projectInputs == null ? [] : await projectInputs.ComputeAsync(solution, cancellationToken);
        var reuse = new ProjectReuse(conn, inputs, projectInputs?.Failures, effectiveCtx?.CheckoutDir ?? repoRoot);

        // Everything from here to the end of registration writes (snapshot/project rows). The batch is released before
        // the first compilation.
        session.Begin();
        SnapshotStore? snapshotStore = null;
        long? repositoryId = null;
        long? commitId = null;
        long? activeSnapshotId = null;
        var isOverlayRun = false;
        var rebuildOriginalIdentities = new Dictionary<long, string>();
        if (effectiveCtx != null)
        {
            snapshotStore = new SnapshotStore(conn);
            repositoryId = snapshotStore.EnsureRepository(effectiveCtx.RepositoryRemoteUrl, now);
            commitId = snapshotStore.EnsureCommit(repositoryId.Value, effectiveCtx.CommitSha, effectiveCtx.TreeSha, now);

            if (isFullIndex)
            {
                var identity = new SnapshotIdentity
                {
                    RepositoryRemoteUrl = effectiveCtx.RepositoryRemoteUrl,
                    CommitSha = effectiveCtx.CommitSha,
                    TreeSha = effectiveCtx.TreeSha,
                    SchemaVersion = IndexDatabase.SnapshotSchemaVersion,
                    AnalyzerVersion = IndexConfigurationHash.AnalyzerVersion,
                    ConfigHash = _profile.ConfigurationHash,
                    ToolchainFingerprint = ToolchainFingerprint.Current,
                    // A full LOCAL index over a DIRTY working tree (Phase-10 fallback: no compatible base)
                    // carries the working-tree delta so it never claims identity with the clean base
                    // commit's snapshot (issue #43). Null for a genuine clean-HEAD full index.
                    WorkingTreeDelta = workingTreeDelta,
                    // Phase-15 worker-capability fingerprint: null in local/single-node runs (identity
                    // unchanged), set by the routing service so a snapshot built under one capability set
                    // is never silently reused under an incompatible one.
                    CapabilityFingerprint = effectiveCtx.CapabilityFingerprint,
                    // Issue #113: the service's non-default SDK-pin policy (null locally / by default).
                    SdkPinPolicy = effectiveCtx.SdkPinPolicy,
                    RestorePolicy = effectiveCtx.RestorePolicy,
                    RebuildGeneration = effectiveCtx.RebuildGeneration,
                    // A full index is never an overlay; for a dirty fallback this keeps its identity
                    // distinct from an overlay of the same dirty tree (issue #47). Ignored when the tree
                    // is clean (delta null → discriminator not folded).
                    IsOverlay = false
                };
                var (snapId, existed, status) = snapshotStore.BeginPending(
                    identity, repositoryId.Value, commitId, runScope.RunId, now, fallbackReason: fallbackReason);
                rebuildOriginalIdentities[snapId] = (identity with { RebuildGeneration = null }).Hash;
                if (existed && (status == SnapshotStatus.Complete || status == SnapshotStatus.Superseded))
                {
                    // A snapshot for this exact identity (commit + tree + schema + analyzer + config +
                    // toolchain) already holds valid, immutable data. NEVER rebuild it: for a Complete one
                    // this is the idempotent duplicate-publish case (criterion 3); for a Superseded one this
                    // is a branch rollback / re-checkout of an older commit (criterion 2), where rebuilding
                    // would both mutate an immutable snapshot AND fail the guarded pending→complete publish.
                    // Instead re-select it — (re)point the branch at it and restore Complete status — inside
                    // this still-open write transaction, commit, and abandon the (empty) staging run on
                    // dispose so the reused snapshot keeps its original generation.
                    SelectExistingSnapshot(snapshotStore, repositoryId.Value, effectiveCtx, snapId, now);
                    // Reuse never touches the immutable snapshot, so coverage is NOT backfilled from the
                    // current checkout (it may describe different bytes). A recorded verdict that disagrees
                    // with the freshly computed one is logged; the recorded verdict stays authoritative.
                    WarnOnCoverageMismatch(conn, snapId, effectiveCtx);
                    session.Complete();
                    _log?.Invoke($"Snapshot {snapId} for commit {effectiveCtx.CommitSha} already indexed; " +
                                 $"re-selected for branch '{effectiveCtx.BranchName}' without rebuild (idempotent).");
                    return;
                }
                activeSnapshotId = snapId;
                if (!existed)
                    reuse.SelectParent(snapshotStore, repositoryId.Value, effectiveCtx, _profile.ConfigurationHash);
                else
                    snapshotStore.PrepareProjectRetry(snapId);
                // A retried snapshot that exists but is NOT complete/superseded (a prior Partial or Failed
                // generation for this exact identity, or a Pending one abandoned by a crash) is about to be
                // rebuilt from scratch below. Reset it to pending so the guarded pending→complete publish
                // succeeds instead of tripping the "was not pending at publish" guard.
                if (existed)
                    snapshotStore.RestageForRun(snapId, runScope.RunId);
                // Any coverage recorded for an earlier generation of this identity describes data that is
                // about to be rebuilt; drop it so the publish records the coverage of THIS build.
                if (existed)
                    new SnapshotCoverageStore(conn).Delete(snapId);
            }
            else
            {
                if (overlay != null)
                {
                    // Phase-10 overlay (issue #44): stage a FRESH snapshot layered on the committed base
                    // rather than mutating the base in place. Its identity = the base commit identity +
                    // the working-tree delta digest (issue #43), so a dirty tree never collides with the
                    // clean base commit's snapshot, and the same dirty state re-selects idempotently.
                    var overlayIdentity = new SnapshotIdentity
                    {
                        RepositoryRemoteUrl = effectiveCtx.RepositoryRemoteUrl,
                        CommitSha = effectiveCtx.CommitSha,
                        TreeSha = effectiveCtx.TreeSha,
                        SchemaVersion = IndexDatabase.SnapshotSchemaVersion,
                        AnalyzerVersion = IndexConfigurationHash.AnalyzerVersion,
                        ConfigHash = _profile.ConfigurationHash,
                        ToolchainFingerprint = ToolchainFingerprint.Current,
                        WorkingTreeDelta = overlay.WorkingTreeDelta,
                        // An overlay is distinct from a full-local fallback for the same dirty tree (#47).
                        IsOverlay = true,
                        // Phase-15 worker-capability fingerprint (null in local/single-node runs).
                        CapabilityFingerprint = effectiveCtx.CapabilityFingerprint,
                        // Issue #113 SDK-pin policy (null on every local run).
                        SdkPinPolicy = effectiveCtx.SdkPinPolicy,
                        RestorePolicy = effectiveCtx.RestorePolicy,
                        RebuildGeneration = effectiveCtx.RebuildGeneration
                    };
                    var (overlayId, overlayExisted, overlayStatus) = snapshotStore.BeginPending(
                        overlayIdentity, repositoryId.Value, commitId, runScope.RunId, now,
                        baseSnapshotId: overlay.BaseSnapshotId);
                    rebuildOriginalIdentities[overlayId] = (overlayIdentity with { RebuildGeneration = null }).Hash;
                    if (overlayExisted && (overlayStatus == SnapshotStatus.Complete || overlayStatus == SnapshotStatus.Superseded))
                    {
                        // This exact dirty state was already built as an overlay: re-select it without
                        // rebuilding (criterion 3 idempotent restart), never touching the base. Use the
                        // overlay-aware re-select so re-pointing the branch supersedes only a stale
                        // OVERLAY it may currently target — never the committed base (issue #44): the
                        // branch can legitimately point at the base here (e.g. built overlay-X, reverted
                        // to clean so the branch rolled back to the base, then re-applied the identical
                        // edit), and superseding it would break every later base lookup.
                        SelectExistingOverlay(snapshotStore, repositoryId.Value, effectiveCtx, overlayId, now);
                        session.Complete();
                        _log?.Invoke($"Overlay {overlayId} for the current working-tree delta already exists; " +
                                     $"re-selected for branch '{effectiveCtx.BranchName}' without rebuild (idempotent).");
                        return;
                    }
                    activeSnapshotId = overlayId;
                    isOverlayRun = true;
                    if (overlayExisted)
                        snapshotStore.RestageForRun(overlayId, runScope.RunId);
                    // A baseless overlay carries its remote base's coverage (issue #119); an earlier
                    // generation's row is about to be superseded by this build's publish.
                    if (overlayExisted)
                        new SnapshotCoverageStore(conn).Delete(overlayId);
                }
                else
                {
                    // Legacy (pre-Phase-10) incremental: mutate the selected working-head snapshot in
                    // place. Only reachable when a caller drives incremental WITHOUT an overlay context
                    // (e.g. the direct IncrementalIndexer test path); the Phase-10 reconciler always
                    // supplies an overlay so a published base snapshot is never mutated.
                    activeSnapshotId = snapshotStore.GetSelectedSnapshotId();
                }
            }
        }

        // Phase 1: Register all projects (using submodule remote URL when applicable)
        var projectList = solution.Projects.ToList();
        var totalProjects = projectList.Count;
        var projectIndex = 0;
        if (metrics != null) metrics.ProjectCount = totalProjects;

        StartPhase(IndexPhaseNames.RegisteringProjects);
        _log?.Invoke("Registering projects...");
        progress?.Report(new IndexingProgress
        {
            Phase = "registering_projects",
            Description = $"Registering {totalProjects} projects",
            ProjectIndex = 0,
            ProjectCount = totalProjects
        });
        // Phase 12: a git SUBMODULE shared across repositories is indexed ONCE into a deduplicated
        // PROVIDER snapshot (keyed by submodule remote + pinned commit), and each parent records a
        // dependency EDGE into it instead of copying the provider's semantic rows. These maps route
        // submodule projects to their provider snapshot during registration and carry the information
        // the publish/edge/catalog steps below need. All keyed by the pinned commit (+dirty) so the
        // same pin used by two projects/parents resolves to one provider snapshot.
        var providerSnapshotByPin = new Dictionary<string, (long snapshotId, long repoId, bool complete)>(StringComparer.Ordinal);
        var providerSnapshotsToPublish = new HashSet<long>();
        var providerProjectInfo = new Dictionary<long, (long snapshotId, long repoId, string commit, bool dirty)>();
        var sharedProjectsToLoadIntoCatalog = new List<long>();
        // Issue #162: the checkout-relative submodule path(s) each provider snapshot was routed from this
        // run, so its publish can record the worker-computed coverage of THAT provider subtree.
        var providerSubmodulePaths = new Dictionary<long, SortedSet<string>>();

        // Get-or-create the deduplicated provider snapshot for a submodule pin (Phase 12). Reuses an
        // already-complete provider generation (dedup — criterion 1); otherwise stages a fresh pending
        // one this run publishes. A DIRTY submodule (its checked-out tree differs from the recorded pin,
        // issue #48) folds a marker into the identity so it is never conflated with the clean pinned
        // commit. Only meaningful when snapshots are active.
        (long snapshotId, long repoId, bool complete) EnsureProviderSnapshot(SubmoduleInfo sub)
        {
            var pinKey = $"{sub.RemoteUrl}@{sub.CommitSha}{(sub.IsDirty ? "+dirty" : "")}";
            if (!providerSnapshotByPin.TryGetValue(pinKey, out var result))
            {
                result = StageProviderSnapshot(sub);
                providerSnapshotByPin[pinKey] = result;
            }
            if (!providerSubmodulePaths.TryGetValue(result.snapshotId, out var paths))
                providerSubmodulePaths[result.snapshotId] = paths = new SortedSet<string>(StringComparer.Ordinal);
            paths.Add(NormalizeSubmodulePath(sub.Path));
            return result;
        }

        (long snapshotId, long repoId, bool complete) StageProviderSnapshot(SubmoduleInfo sub)
        {
            var providerRepoId = snapshotStore!.EnsureProviderRepository(sub.RemoteUrl, now);
            // Provider edges are published much later. The pin can also resolve to an existing
            // primary snapshot, so neither snapshot_dependencies nor is_provider is sufficient.
            providerRepositories.Add(providerRepoId);
            var providerCommitId = snapshotStore.EnsureCommit(providerRepoId, sub.CommitSha, null, now);
            var providerIdentity = new SnapshotIdentity
            {
                RepositoryRemoteUrl = sub.RemoteUrl,
                CommitSha = sub.CommitSha,
                TreeSha = null,
                SchemaVersion = IndexDatabase.SnapshotSchemaVersion,
                AnalyzerVersion = IndexConfigurationHash.AnalyzerVersion,
                ConfigHash = _profile.ConfigurationHash,
                ToolchainFingerprint = ToolchainFingerprint.Current,
                // A dirty submodule tree is never the clean pinned commit (issue #48): fold a delta marker
                // so the provider identity_hash differs from the clean pin's and the two never collide.
                WorkingTreeDelta = sub.IsDirty ? "submodule-dirty" : null,
                IsOverlay = false,
                // Phase-15 worker-capability fingerprint (null in local/single-node runs).
                CapabilityFingerprint = effectiveCtx.CapabilityFingerprint,
                // Issue #113: a submodule's projects load in the SAME MSBuild load, under the same SDK-pin
                // policy, so a provider built with the override disabled is never reused once it is enabled.
                SdkPinPolicy = effectiveCtx.SdkPinPolicy,
                RestorePolicy = effectiveCtx.RestorePolicy,
                RebuildGeneration = effectiveCtx.RebuildGeneration
            };
            var (provId, provExisted, provStatus) = snapshotStore.BeginPending(
                providerIdentity, providerRepoId, providerCommitId, runScope.RunId, now, isProvider: true);
            rebuildOriginalIdentities[provId] = (providerIdentity with { RebuildGeneration = null }).Hash;
            var complete = provExisted && (provStatus == SnapshotStatus.Complete || provStatus == SnapshotStatus.Superseded);
            if (!complete)
            {
                // Newly staged, or a prior partial/failed/abandoned provider generation to rebuild: reset
                // to pending so the guarded pending->complete publish succeeds, and publish it this run.
                if (provExisted)
                    snapshotStore.RestageForRun(provId, runScope.RunId);
                // Coverage recorded for an earlier generation of this identity describes a build that is
                // being redone; drop it so this run's publish records its own (issue #162), exactly like
                // a rebuilt parent snapshot.
                if (provExisted)
                    new SnapshotCoverageStore(conn).Delete(provId);
                providerSnapshotsToPublish.Add(provId);
            }
            return (provId, providerRepoId, complete);
        }

        var registrationOrder = reuseEnabled && submodules.Count > 0
            ? solution.GetProjectDependencyGraph().GetTopologicallySortedProjects(cancellationToken).Select(id => solution.GetProject(id)!)
            : solution.Projects;
        foreach (var project in registrationOrder)
        {
            EnterProject();
            if (project.FilePath == null) continue;

            var identity = ProjectIdentityFactory.Create(project, submodules, repoRoot);
            var inFilter = projectCanonicalFilter == null || projectCanonicalFilter.Contains(identity.CanonicalId);

            long projectId;
            var extractThisProject = inFilter;

            // Phase 12: a project that lives inside a git SUBMODULE is routed to a deduplicated PROVIDER
            // snapshot (submodule remote + pinned commit), NOT mapped into this parent's snapshot. The
            // first parent to pin a commit extracts the provider once; later parents REUSE it (skip
            // re-extraction — criterion 1) and only re-load its stable symbol keys into the in-run
            // catalog so their cross-repo occurrences still resolve. Each parent's pin becomes a
            // snapshot_dependencies edge recorded after Phase 6.
            var containingSubmodule = repoRoot != null && snapshotStore != null && activeSnapshotId != null
                ? SubmoduleDiscovery.FindContainingSubmodule(project.FilePath, submodules, repoRoot)
                : null;
            if (containingSubmodule != null)
            {
                var (providerSnapId, providerRepoId, providerComplete) = EnsureProviderSnapshot(containingSubmodule);
                var providerLogicalId = snapshotStore!.EnsureLogicalProject(
                    providerRepoId, identity.CanonicalId, identity.RepoRelativePath, identity.TargetFramework, now);

                if (providerComplete
                    && projectStore.GetSnapshotProjectRow(providerSnapId, providerLogicalId) is long reuseRowId)
                {
                    // DEDUP: the provider generation already holds this project version. Reuse its row,
                    // map it into the (already complete) provider snapshot idempotently, and DO NOT
                    // re-extract — the provider's immutable rows are shared as-is. Its stable symbol keys
                    // are loaded into the catalog below so this parent's occurrences into it still bind.
                    projectId = reuseRowId;
                    if (reuseEnabled)
                        reuse.RegisterProvider(projectId, providerSnapId, identity);
                    snapshotStore.MapProject(providerSnapId, projectId);
                    sharedProjectsToLoadIntoCatalog.Add(projectId);
                    extractThisProject = false;
                }
                else
                {
                    // The complete provider snapshot does NOT already hold this project version — a parent
                    // is referencing a submodule project no prior parent pinned (issue #53). Growing a
                    // PUBLISHED provider in place would let a concurrent reader observe a half-added
                    // project on a COMPLETE snapshot. Instead re-open the provider as a pending staging
                    // generation for THIS run and republish it atomically (the guarded pending->complete
                    // flip runs in the final write transaction, exactly like a rebuilt parent/overlay), so
                    // the provider is never mutated while complete and a crash leaves it recoverable rather
                    // than half-grown. Adding the new project version is additive: the provider's existing
                    // (published) project rows are never touched.
                    if (providerComplete && providerSnapshotsToPublish.Add(providerSnapId))
                        snapshotStore.RestageForRun(providerSnapId, runScope.RunId);
                    projectId = projectStore.UpsertSnapshotProject(identity, providerSnapId, providerLogicalId, now);
                    snapshotStore.MapProject(providerSnapId, projectId);
                    // Empty-grown-project guard (issue #58): a provider project pulled in ONLY as a late
                    // cross-repo reference may be OUTSIDE this run's project filter (incremental run), so
                    // `inFilter` would be false and the grown provider would republish with a mapped-but-
                    // never-extracted (empty) project version — a materially-incomplete provider silently
                    // marked complete. Growing the provider REQUIRES extracting the added project version,
                    // so force extraction here regardless of the filter.
                    extractThisProject = true;
                }

                providerProjectInfo[projectId] = (providerSnapId, providerRepoId, containingSubmodule.CommitSha, containingSubmodule.IsDirty);
                projectRoslynToId[project.Id] = projectId;
                if (extractThisProject)
                {
                    processSet.Add(project.Id);
                    providerBindingPaths[projectId] = (identity.RepoRelativePath, identity.TargetFramework);
                }
                _log?.Invoke($"  Submodule project: {project.Name} (id={projectId}, provider_snapshot={providerSnapId}, pin={containingSubmodule.CommitSha[..Math.Min(8, containingSubmodule.CommitSha.Length)]}, dirty={containingSubmodule.IsDirty})");
                continue;
            }

            if (activeSnapshotId is long snapId && snapshotStore != null && repositoryId is long repoId)
            {
                var logicalId = snapshotStore.EnsureLogicalProject(
                    repoId, identity.CanonicalId, identity.RepoRelativePath, identity.TargetFramework, now);

                if (overlay != null && !inFilter && overlay.BaseSnapshotId is null)
                {
                    // Remote-base overlay (issue #108): the committed base lives on a configured peer, not
                    // in this local catalog, so there is NO local base project-version row to SHARE for an
                    // unchanged, out-of-closure project. Omit it from this overlay entirely — no fresh row,
                    // no mapping into snapshot_projects, no extraction, and no projectRoslynToId entry — so
                    // a thin machine indexes ONLY its touched working-tree diff. The federated read planner
                    // unions this unchanged project from the remote base at query time. Skipping it from
                    // projectRoslynToId is safe: by the undirected-closure property every processed
                    // consumer's dependency endpoints are themselves in-closure, so no WRITTEN dependency
                    // edge or intra-closure occurrence target references an omitted project.
                    _log?.Invoke($"  Project (remote base, out-of-closure — federated from peer): {project.Name}");
                    continue;
                }

                if (reuseEnabled && submodules.Count > 0) reuse.BindDependencies(project, projectRoslynToId);
                if (reuse.Match(project.Id, bindingCounts) is long shared)
                {
                    projectId = shared;
                    snapshotStore.MapProject(snapId, shared);
                    sharedProjectsToLoadIntoCatalog.Add(shared);
                    extractThisProject = false;
                }
                else if (overlay != null && !inFilter && overlay.BaseSnapshotId is long localBaseId
                    && projectStore.GetSnapshotProjectRow(localBaseId, logicalId) is long baseRowId)
                {
                    // Out-of-closure project in a LOCAL-base overlay run: SHARE the base snapshot's existing,
                    // unchanged project-version row by mapping it into the overlay's snapshot_projects.
                    // No new row and no re-extraction, so the base snapshot stays byte-identical (issue
                    // #44). Safe because the undirected closure guarantees no reference edge crosses the
                    // boundary between shared and re-extracted projects (Phase-4 invariant).
                    projectId = baseRowId;
                    snapshotStore.MapProject(snapId, projectId);
                }
                else
                {
                    // Snapshot-tagged project version: a fresh (per-snapshot) row keyed by the commit-
                    // invariant logical identity, so distinct commits' versions coexist without
                    // overwriting (criterion 1) and the branch pointer stays out of the row key
                    // (criterion 2). In an overlay run this covers every closure project, plus the
                    // defensive case of an out-of-closure project with no base row to share (then force
                    // its extraction so the fresh row is not left empty).
                    projectId = projectStore.UpsertSnapshotProject(identity, snapId, logicalId, now);
                    snapshotStore.MapProject(snapId, projectId);
                    if (overlay != null && !inFilter)
                        extractThisProject = true;
                }
            }
            else
            {
                projectId = projectStore.Insert(identity, now);
            }
            projectRoslynToId[project.Id] = projectId;
            bindingProjectPaths[projectId] = (identity.RepoRelativePath, identity.TargetFramework, CheckoutRelativePath(BindingCheckoutRoot(effectiveCtx, repoRoot), project.FilePath, identity.RepoRelativePath));
            if (extractThisProject)
                processSet.Add(project.Id);
            _log?.Invoke($"  Project: {project.Name} (id={projectId}, tfm={identity.TargetFramework}, test={identity.IsTestProject})");
        }

        // Record solution → project mappings. A multi-solution union maps each selected solution's own projects:
        // its workspace solution is either file-less or a generated union file (issue #268), never a real solution.
        if (solutionMembership is { Count: > 1 })
            RecordSolutionMembership(solution, solutionMembership, projectRoslynToId, solutionStore, now);
        else if (solution.FilePath != null)
        {
            var solutionId = solutionStore.Upsert(solution.FilePath, Path.GetFileNameWithoutExtension(solution.FilePath), now);
            foreach (var pid in projectRoslynToId.Values)
                solutionStore.AddProjectMapping(solutionId, pid);
        }
        else if (solutionMembership is { Count: > 0 })
            RecordSolutionMembership(solution, solutionMembership, projectRoslynToId, solutionStore, now);
        session.Release();

        // Phase 2: Extract symbols from all projects
        StartPhase(IndexPhaseNames.ExtractingSymbols);
        _log?.Invoke("Extracting symbols...");
        projectIndex = 0;
        // Completeness gate (criterion 3): count processed projects whose Roslyn compilation could not be
        // produced (missing SDK/reference, broken evaluation). Such a project silently contributes zero
        // rows; publishing that as a complete branch head would serve an incomplete API surface. A full
        // index that hits any such failure is marked partial (diagnosable) and NOT selected below.
        var compilationFailures = 0;

        // The service worker's time budget (issue #245): when set, projects the budget cannot cover are left
        // out — registered but not indexed — and the gap is folded into the coverage at publish, so the
        // snapshot is published PARTIAL instead of the whole evaluation being aborted with nothing. Provider
        // (submodule) projects are never left out: a provider snapshot is shared and reused, so a mapped but
        // empty provider project would be reused empty. Null (local CLI/daemon) keeps indexing unbounded.
        var timeBudget = isFullIndex ? effectiveCtx?.TimeBudget : null;
        var budgetNotIndexed = new HashSet<ProjectId>();
        var budgetNotExtracted = new HashSet<long>();
        var budgetLock = new object();
        var symbolDeadline = timeBudget?.SymbolDeadline(timeBudget.Clock.GetUtcNow());
        var symbolProjectsAdmitted = 0;

        // True (and the project recorded as not fully extracted) when the extraction deadline has passed and
        // the project may be left without relationships, references, calls and comments.
        bool PastExtractionDeadline(long projectId)
        {
            if (timeBudget == null || providerProjectInfo.ContainsKey(projectId)
                || timeBudget.Clock.GetUtcNow() < timeBudget.ExtractionDeadline)
                return false;
            lock (budgetLock)
            {
                if (budgetNotExtracted.Add(projectId) && budgetNotExtracted.Count == 1)
                    _log?.Invoke("  Time budget: the extraction deadline passed; the remaining projects get no " +
                                 "relationships, references, calls or comments.");
            }
            return true;
        }

        // Whether a phase after the symbol phase skips the project because of the time budget.
        bool SkipForTimeBudget(Project project) =>
            budgetNotIndexed.Contains(project.Id)
            || (projectRoslynToId.TryGetValue(project.Id, out var budgetProjectId) && PastExtractionDeadline(budgetProjectId));

        // Issue #269: compile the projects ahead of the symbol walk, which is otherwise compile-bound on one core.
        string? HintKeyOf(Project project) =>
            projectRoslynToId.TryGetValue(project.Id, out var hintProjectId)
            && bindingProjectPaths.TryGetValue(hintProjectId, out var hintPath)
                ? CompileCostHints.KeyOf(hintPath.Path, hintPath.TargetFramework)
                : null;
        bool ExtractsSymbols(Project project) =>
            project.FilePath != null && projectRoslynToId.ContainsKey(project.Id) && processSet.Contains(project.Id);
        var windowsApply = _parallelism.CompilationWindow > 0 && solution.ProjectIds.Count > _parallelism.CompilationWindowMinProjects;
        var skeletons = _parallelism.CompilationSkeletons && windowsApply ? new SkeletonCache(solution, cancellationToken) : null;
        if (windowsApply && !_useDocumentExtractor)
            _log?.Invoke("  The legacy extractor reads every project from one solution: compilation windows bound the symbol phase only.");
        var symbolWindows = new CompilationWindows(
            solution, solution.Projects.Where(ExtractsSymbols).Select(p => p.Id).ToList(), _parallelism.CompilationWindow, skeletons, _parallelism.CompilationWindowMinProjects);
        await using var prefetch = new CompilationPrefetcher(
            solution.Projects.Where(ExtractsSymbols).ToList(), _parallelism.MaxParallelism, cancellationToken,
            compile: async (listed, token) =>
            {
                _ = await symbolWindows.CompileAsync(listed.Id, token).ConfigureAwait(false);
            },
            // A cost-hinted compile of a later project would build a later window while this one is in use.
            recordTimings: metrics != null, hints: symbolWindows.Enabled ? null : compileCostHints, keyOf: HintKeyOf,
            beforePermit: position => symbolWindows.WhenReached(position));
        if (compileCostHints is { Count: > 0 })
        {
            if (metrics != null)
                metrics.CompileHints = new CompileHintsMetric { Hinted = compileCostHints.Count, Promoted = prefetch.Promoted.Count };
            _log?.Invoke(
                $"  Compile cost hints: {compileCostHints.Count} project(s) hinted, {prefetch.Promoted.Count} compiled first" +
                (prefetch.Promoted.Count > 0
                    ? ": " + string.Join(", ", prefetch.Promoted.Select(p => $"{p.Key} ({p.CostMs} ms)"))
                    : "."));
        }

        // One project's symbol pass is its own method so that nothing it holds (the window's project, its compilation,
        // the symbols) stays reachable from this method's state once the project is done; the next window's release
        // can then actually free the previous one (issue #388).
        async Task ExtractSymbolsOfProjectAsync(Project listedProject)
        {
            Project project;
            await using (LendIfIdle())
                project = (await symbolWindows.OfAsync(listedProject.Id, cancellationToken)).Project ?? listedProject;
            symbolWindows.ReleaseBefore(symbolWindows.WindowOf(project.Id));
            symbolWindows.Reached(symbolWindows.WindowOf(project.Id));
            var projectId = projectRoslynToId[project.Id];
            prefetch.Reached();
            var reachedAtMs = metrics != null ? prefetch.NowMs : 0;
            var prefetchHit = metrics != null && prefetch.IsHit(project.Id);

            if (timeBudget != null && !providerProjectInfo.ContainsKey(projectId))
            {
                if (symbolProjectsAdmitted > 0 && timeBudget.Clock.GetUtcNow() >= symbolDeadline)
                {
                    if (budgetNotIndexed.Count == 0)
                    {
                        _log?.Invoke($"  Time budget: the symbol phase deadline passed after {symbolProjectsAdmitted} " +
                                     "project(s); the remaining projects are registered but not indexed.");
                        // The skipped projects need no compilation (a provider project still compiles on demand).
                        prefetch.Stop();
                    }
                    budgetNotIndexed.Add(project.Id);
                    // Clear whatever an earlier generation of this identity left in the row, so the project
                    // is published empty rather than with stale content.
                    session.Begin();
                    symbolStore.DeleteByProject(projectId);
                    fileStore.DeleteByProject(projectId);
                    session.Release();
                    return;
                }
                symbolProjectsAdmitted++;
            }

            EnterProject();
            projectIndex++;
            _log?.Invoke($"  {project.Name}...");
            progress?.Report(new IndexingProgress
            {
                Phase = IndexPhaseNames.ExtractingSymbols,
                Description = $"Extracting symbols from {project.Name}",
                CurrentProject = project.Name,
                ProjectIndex = projectIndex,
                ProjectCount = totalProjects
            });

            // Issue #267: time compilation apart from the symbol walk. The compilation is held until the walk ends,
            // so the extractor's own GetCompilationAsync returns this one rather than building it again.
            var projectWatch = Stopwatch.StartNew();
            Compilation? timedCompilation = null;
            long walkStartedMs = 0, walkEndedMs = 0;
            List<Sextant.Core.SymbolInfo> symbols;
            bool compilationAvailable;
            long compileMs;
            await using (LendIfIdle())
            {
                if (metrics != null) walkStartedMs = prefetch.NowMs;
                timedCompilation = await symbolWindows.CompileAsync(project.Id, cancellationToken);
                if (metrics != null) walkEndedMs = prefetch.NowMs;
                compileMs = projectWatch.ElapsedMilliseconds;

                (symbols, compilationAvailable) = await SymbolExtractor.ExtractFromProjectWithStatusAsync(
                    project, projectId, includeDocComments: _profile.Has(IndexFeature.DocumentationSearch),
                    maxParallelism: _parallelism.MaxParallelism, cancellationToken: cancellationToken);
            }
            var analyzedAt = projectWatch.ElapsedMilliseconds;
            if (!compilationAvailable)
            {
                compilationFailures++;
                _log?.Invoke($"    WARNING: {project.Name} produced no compilation; generation will be marked partial.");
            }

            // Compiling and walking the project take no write lock: the batch opens only now, so the lock is held for the
            // delete and the inserts alone (issue #344). Reset this logical (per-TFM) project's contributions before
            // inserting the fresh ones. Deleting the
            // project's symbols cascades its relationships, its outbound call occurrences, and every
            // inbound occurrence that targets them (target_symbol_id cascade); deleting the project's
            // files cascades its file_versions and, through them, the pure-reference occurrences and
            // comments located in this project's files (the outbound usages this project owns) and
            // clears fingerprints for files deleted/renamed away since the last run. Together the two
            // deletes clear exactly this project's owned rows — the usage-site production domain — so
            // they are all rebuilt from scratch below. The delete also drops the analyzed-hash captures,
            // so the capture below runs after it.
            session.Begin();
            symbolStore.DeleteByProject(projectId);
            fileStore.DeleteByProject(projectId);

            // Issue #35 (TOCTOU): capture each analyzed on-disk source file's raw-disk hash NOW, before
            // any symbol/occurrence resolves its file_version row, so the persisted content hash is the
            // bytes analyzed rather than whatever is on disk later at persist time.
            foreach (var document in project.Documents)
            {
                var docPath = document.FilePath;
                if (!string.IsNullOrEmpty(docPath) && !SymbolExtractor.IsGeneratedFile(docPath) && File.Exists(docPath))
                    fileStore.CaptureAnalyzedHash(projectId, docPath);
            }

            foreach (var symbol in symbols)
            {
                var id = symbolStore.Insert(symbolInsert, symbol);
                catalog.Add(projectId, symbol.SymbolKey, id);
                session.RowsWritten();
            }

            // Fingerprint every indexed (non-generated, on-disk) file so an unchanged daemon restart
            // short-circuits to zero work, and record the project's evaluation fingerprint so a later
            // catch-up can detect config/props/global.json/assets changes.
            SeedFileIndex(timedCompilation, projectId, fileStore, session, now);
            GC.KeepAlive(timedCompilation);
            projectStore.SetEvaluationFingerprint(projectId, EvaluationFingerprint.Compute(project.FilePath, repoRoot));

            session.Release();

            var compileWindow = metrics != null
                ? prefetch.CompileWindow(project.Id, reachedAtMs, walkStartedMs, walkEndedMs)
                : default;
            metrics?.RecordProject(new ProjectTiming
            {
                Phase = IndexPhaseNames.ExtractingSymbols,
                Project = project.Name,
                Key = bindingProjectPaths.TryGetValue(projectId, out var timingPath)
                    ? CompileCostHints.KeyOf(timingPath.Path, timingPath.TargetFramework)
                    : null,
                WallMs = projectWatch.ElapsedMilliseconds,
                CompileMs = compileMs,
                AnalyzeMs = analyzedAt - compileMs,
                PersistMs = projectWatch.ElapsedMilliseconds - analyzedAt,
                CompileRequestedAtMs = compileWindow.Requested,
                CompileStartedAtMs = compileWindow.Started,
                CompileEndedAtMs = compileWindow.Ended,
                CompileCostMs = metrics != null ? prefetch.CompileCostMs(project.Id, reachedAtMs, walkStartedMs, walkEndedMs) : null,
                CompilePrefetchHit = prefetchHit,
                Rows = symbols.Count
            });
            _log?.Invoke($"    {symbols.Count} symbols extracted");
        
        }

        foreach (var listedProject in solution.Projects)
        {
            if (ExtractsSymbols(listedProject))
                await ExtractSymbolsOfProjectAsync(listedProject);
        }
        symbolWindows.ReleaseAll();
        prefetch.Stop();

        // Fresh consumers must bind to the exact stored symbols of shared branch and provider projects.
        foreach (var sharedProjectId in sharedProjectsToLoadIntoCatalog)
            foreach (var (symbolKey, symbolId) in symbolStore.GetKeyIdPairsByProject(sharedProjectId))
                catalog.Add(sharedProjectId, symbolKey, symbolId);

        // Phase 3-5 (document-oriented): one pass over each processed project's documents emits
        // relationships, references, and call/dataflow contributions from a single cached semantic
        // model + root per document, replacing the legacy declaration-driven FindReferencesAsync
        // passes below. Occurrence ownership flips to the using document; cross-project references
        // still persist in_project_id = the using project and symbol_id = the target declaration, so
        // the Phase-4 incremental closure's cross-project connectivity
        // (ReferenceStore.GetCrossProjectPairs) — and therefore its correctness — is preserved because
        // every cross-project call/inheritance also emits a reference edge.
        if (_useDocumentExtractor)
        {
            StartPhase(IndexPhaseNames.ExtractingOccurrences);
            _log?.Invoke($"Extracting occurrences (document-oriented, parallelism={_parallelism.MaxParallelism})...");

            // Compilation-scoped exact resolution: map a bound occurrence target's containing assembly
            // to its exact indexed (per-TFM) project id. This restores parity with the legacy
            // declaration-anchored reference path — which bound each reference to the exact declared
            // symbol — for keys that are ambiguous across projects (a multi-targeted dependency several
            // of whose TFMs are indexed, or an extern-alias-duplicated assembly). Solution.GetProject
            // maps a source assembly symbol back to its originating project; results are memoized since
            // one assembly is the target of many occurrences. A null result (metadata / out-of-solution
            // assembly, or a project outside the indexed map) leaves the contribution to fall back to
            // key-only resolution in the persistence loops below.
            //
            // The cache is a ConcurrentDictionary because ResolveTargetProject is invoked from the
            // parallel per-document workers (it stamps each occurrence's exact TargetProjectId). Its
            // factory — Solution.GetProject over the immutable solution plus a read-only
            // projectRoslynToId lookup — is deterministic and side-effect-free, so a benign racing
            // double-computation yields the identical value: thread-safe and determinism-preserving.
            // Each project gets its own cache (issue #270: several projects are analyzed at once), created
            // when the project is produced and dropped with its documents, so it only ever retains assembly
            // symbols referenced by that project — all already rooted by that project's compilation —
            // rather than accumulating every processed project's assemblies.
            Func<IAssemblySymbol, long?> NewTargetProjectResolver(
                Solution owningSolution, IReadOnlyDictionary<IAssemblySymbol, ProjectId>? images)
            {
                var assemblyProjectCache = new ConcurrentDictionary<IAssemblySymbol, long?>(SymbolEqualityComparer.Default);
                return assembly => assemblyProjectCache.GetOrAdd(assembly, a =>
                {
                    var targetId = owningSolution.GetProject(a, cancellationToken)?.Id;
                    if (targetId == null && images != null && images.TryGetValue(a, out var imageOwner))
                        targetId = imageOwner;
                    return targetId != null && projectRoslynToId.TryGetValue(targetId, out var targetPid) ? targetPid : null;
                });
            }

            // Pure, CPU-bound per-document extraction run in parallel. Builds the document's semantic
            // model on the calling worker thread (one model per thread) and walks it once into a
            // fresh per-document contribution set; the catalog and SQLite are never touched here. The
            // linked token (not the outer request token) is threaded through so a consumer/worker
            // fault cancels in-flight analysis, not just externally-requested cancellation.
            DocumentContributionSet ExtractOne(OccurrenceDoc doc, CancellationToken ct)
            {
                // Issue #270: nothing the walk records depends on nullable reference types (every target is keyed by its
                // original definition's documentation ID), and the nullable flow analysis GetSymbolInfo otherwise runs
                // over each method body was over a third of the pass. SemanticModelOptions is experimental in Roslyn
                // (dotnet/roslyn#70609); the Roslyn version is pinned, so a change to it surfaces as a build break on
                // upgrade, and the canonical-output comparison in the determinism tests guards the result.
#pragma warning disable RSEXPERIMENTAL001
                var model = doc.Compilation.GetSemanticModel(doc.Tree, SemanticModelOptions.DisableNullableAnalysis);
#pragma warning restore RSEXPERIMENTAL001
                var root = doc.Tree.GetRoot(ct);
                var set = skeletons == null
                    ? new DocumentContributionSet()
                    : new DocumentContributionSet { IsStoredDeclaration = (pid, key) => catalog.TryResolveExact(key, pid, out _) };
                DocumentSemanticExtractor.ExtractDocument(
                    root, model, doc.Tree.FilePath, set, doc.ResolveTargetProject,
                    includeDataflow: persistDataflow);
                return set;
            }

            // Project descriptors in deterministic solution order. Each materializes its compilation and
            // non-generated documents just-in-time; the pipeline holds up to ProjectsInFlight of them at once
            // (issue #270), so peak memory stays bounded (criteria 2 & 6).
            var occurrenceWindows = new CompilationWindows(
                solution,
                solution.Projects
                    .Where(p => processSet.Contains(p.Id) && !budgetNotIndexed.Contains(p.Id) && projectRoslynToId.ContainsKey(p.Id))
                    .Select(p => p.Id).ToList(),
                _parallelism.CompilationWindow, skeletons, _parallelism.CompilationWindowMinProjects);
            var projectDescriptors =
                new List<Func<CancellationToken, Task<ProjectExtraction<OccurrenceDoc>>>>();
            foreach (var project in solution.Projects)
            {
                if (!processSet.Contains(project.Id)) continue;
                if (budgetNotIndexed.Contains(project.Id)) continue;
                if (!projectRoslynToId.TryGetValue(project.Id, out var ownerProjectId)) continue;

                var captured = project;
                var owner = ownerProjectId;
                projectDescriptors.Add(async ct =>
                {
                    // Checked as each project is produced, not when the list is built, so the deadline
                    // stops the phase where it actually passes.
                    if (PastExtractionDeadline(owner))
                        return new ProjectExtraction<OccurrenceDoc>(owner, captured.Name, new List<OccurrenceDoc>());
                    var window = await occurrenceWindows.OfAsync(captured.Id, ct);
                    occurrenceWindows.ReleaseBefore(occurrenceWindows.WindowOf(captured.Id) - 1);
                    var compilation = window.Project != null
                        ? await occurrenceWindows.CompileAsync(captured.Id, ct)
                        : await captured.GetCompilationAsync(ct);
                    var docs = new List<OccurrenceDoc>();
                    var resolveTargetProject = NewTargetProjectResolver(
                        window.Solution,
                        compilation != null ? CompilationWindows.SkeletonAssemblies(window, compilation) : null);
                    if (compilation != null)
                    {
                        foreach (var syntaxTree in compilation.SyntaxTrees)
                        {
                            if (SymbolExtractor.IsGeneratedFile(syntaxTree.FilePath))
                                continue;
                            docs.Add(new OccurrenceDoc(compilation, syntaxTree, resolveTargetProject));
                        }
                    }
                    return new ProjectExtraction<OccurrenceDoc>(owner, captured.Name, docs);
                });
            }

            // Single-consumer persistence: the only stage that touches the catalog and the SQLite
            // writer. Runs one project at a time, in the deterministic order the producer enqueued
            // them, so target resolution (and AmbiguousEdgeBindings counting) and rowid assignment stay
            // single-threaded and deterministic.
            var occurrenceProjectIndex = 0;
            Task PersistProject(ProjectContributions project, CancellationToken persistToken)
            {
                persistToken.ThrowIfCancellationRequested();
                var persistWatch = Stopwatch.StartNew();
                EnterProject();
                occurrenceProjectIndex++;
                progress?.Report(new IndexingProgress
                {
                    Phase = IndexPhaseNames.ExtractingOccurrences,
                    Description = $"Persisting occurrences from {project.Name}",
                    CurrentProject = project.Name,
                    ProjectIndex = occurrenceProjectIndex,
                    ProjectCount = totalProjects
                });

                long ownerProjectId = project.OwnerProjectId;
                var contributions = project.Contributions;
                long candidateOccurrences = 0;
                // The consumer idles on the channel between projects with no transaction open; each project's rows are
                // one batch, released below (issue #344).
                session.Begin();

                foreach (var rel in contributions.Relationships)
                {
                    // Compilation-scoped exact resolution for each endpoint that the extractor bound to a
                    // real owning project (#32): a relationship whose target key exists in several
                    // projects (two repos defining the same FQN, a multi-TFM dependency) binds the exact
                    // per-project row rather than a key-only lowest-id pick that would conflate them.
                    // Endpoints with no exact project (owner-local, or out-of-solution) fall back to
                    // key-only resolution, preserving parity for single-definition keys.
                    if (TryResolveTarget(catalog, reuse, rel.FromKey, rel.FromProjectId, ownerProjectId, out var fromId) &&
                        TryResolveTarget(catalog, reuse, rel.ToKey, rel.ToProjectId, ownerProjectId, out var toId))
                    {
                        relationshipStore.Insert(relationshipInsert, new RelationshipInfo
                        {
                            FromSymbolId = fromId,
                            ToSymbolId = toId,
                            Kind = rel.Kind,
                            LastIndexedAt = now
                        });
                        session.RowsWritten();
                    }
                }

                foreach (var reference in contributions.References)
                {
                    // Prefer the exact per-TFM target row when the extractor resolved the target's real
                    // owning project (compilation-scoped); fall back to key-only resolution (which
                    // deterministically picks and counts an ambiguity) only for targets outside the
                    // indexed set.
                    if (!TryResolveTarget(catalog, reuse, reference.TargetKey, reference.TargetProjectId,
                            ownerProjectId, out var targetId))
                        continue;

                    referenceStore.Insert(referenceInsert, new ReferenceInfo
                    {
                        SymbolId = targetId,
                        InProjectId = ownerProjectId,
                        FilePath = reference.FilePath,
                        Line = reference.Line,
                        ReferenceKind = reference.Kind,
                        AccessKind = reference.Access,
                        IsCandidate = reference.IsCandidate
                    });
                    session.RowsWritten();
                    if (reference.IsCandidate)
                        candidateOccurrences++;
                }

                foreach (var call in contributions.Calls)
                {
                    // The caller is the enclosing member of this document, so it resolves exactly in the
                    // owner project; the callee uses compilation-scoped exact resolution with key-only
                    // fallback (parity with the legacy call path for in-solution unique targets).
                    if (!catalog.TryResolveEdge(call.CallerKey, ownerProjectId, out var callerId) ||
                        !TryResolveTarget(catalog, reuse, call.CalleeKey, call.CalleeProjectId, ownerProjectId, out var calleeId))
                        continue;

                    var edgeId = callGraphStore.Insert(callGraphInsert, new CallGraphEdge
                    {
                        CallerSymbolId = callerId,
                        CalleeSymbolId = calleeId,
                        CallSiteFile = call.CallSiteFile,
                        CallSiteLine = call.CallSiteLine,
                        CallSiteColumn = call.CallSiteColumn,
                        LastIndexedAt = now,
                        IsCandidate = call.IsCandidate
                    }, ownerProjectId);
                    session.RowsWritten();
                    if (call.IsCandidate)
                        candidateOccurrences++;

                    var dfResult = call.Dataflow;
                    if (persistDataflow)
                    {
                        foreach (var arg in dfResult.Arguments)
                        {
                            argumentFlowStore.Insert(argumentFlowInsert, edgeId, arg.ParameterOrdinal, arg.ParameterName,
                                arg.ArgumentExpression, arg.ArgumentKind, arg.SourceSymbolFqn, now);
                            session.RowsWritten();
                        }

                        if (dfResult.ReturnDestination != null)
                        {
                            returnFlowStore.Insert(returnFlowInsert, edgeId, dfResult.ReturnDestination.DestinationKind,
                                dfResult.ReturnDestination.DestinationVariable,
                                dfResult.ReturnDestination.DestinationSymbolFqn, now);
                            session.RowsWritten();
                        }
                    }
                }

                if (contributions.UnboundNames > 0 || contributions.UnboundInvocations > 0)
                    _log?.Invoke($"  {project.Name}: {contributions.UnboundNames} of {contributions.NamesExamined} " +
                                 $"name(s) and {contributions.UnboundInvocations} invocation(s) did not bind; " +
                                 $"{candidateOccurrences} candidate occurrence(s) recorded");
                if (bindingProjectPaths.ContainsKey(ownerProjectId))
                {
                    if (!bindingCounts.TryGetValue(ownerProjectId, out var counter))
                        bindingCounts[ownerProjectId] = counter = new BindingCounter();
                    counter.NamesExamined += contributions.NamesExamined;
                    counter.UnboundNames += contributions.UnboundNames;
                    counter.UnboundNameSamples.MergeFrom(contributions.UnboundNameSamples);
                    counter.UnboundInvocations += contributions.UnboundInvocations;
                    counter.CandidateOccurrences += candidateOccurrences;
                }
                else if (providerBindingPaths.ContainsKey(ownerProjectId))
                {
                    if (!providerBindingCounts.TryGetValue(ownerProjectId, out var counter))
                        providerBindingCounts[ownerProjectId] = counter = new BindingCounter();
                    counter.NamesExamined += contributions.NamesExamined;
                    counter.UnboundNames += contributions.UnboundNames;
                    counter.UnboundNameSamples.MergeFrom(contributions.UnboundNameSamples);
                    counter.UnboundInvocations += contributions.UnboundInvocations;
                    counter.CandidateOccurrences += candidateOccurrences;
                }

                _log?.Invoke($"  {project.Name}: occurrences extracted");
                // Honour cancellation before publishing this project's batch so a mid-run cancel drops
                // the uncommitted rows (rolled back on session dispose) instead of committing them.
                persistToken.ThrowIfCancellationRequested();
                session.Release();
                // Issue #267: compile and analyze ran on the producer (overlapping earlier projects' persistence);
                // persistence is this consumer's time for the project.
                metrics?.RecordProject(new ProjectTiming
                {
                    Phase = IndexPhaseNames.ExtractingOccurrences,
                    Project = project.Name,
                    CompileMs = project.CompileMs,
                    AnalyzeMs = project.AnalyzeMs,
                    PersistMs = persistWatch.ElapsedMilliseconds,
                    WallMs = project.CompileMs + project.AnalyzeMs + persistWatch.ElapsedMilliseconds,
                    Rows = contributions.References.Count + contributions.Calls.Count + contributions.Relationships.Count
                });
                return Task.CompletedTask;
            }

            await ParallelExtractionPipeline.RunAsync(
                projectDescriptors, ExtractOne, PersistProject, _parallelism, cancellationToken,
                lendWriter == null ? null : () => LendIfIdle()!);
            occurrenceWindows.ReleaseAll();
            skeletons = null;
        }

        // Phase 3: Extract relationships (legacy declaration-driven path; skipped when the
        // document-oriented extractor above has already produced relationships/references/calls)
        if (!_useDocumentExtractor)
        {
        StartPhase(IndexPhaseNames.ExtractingRelationships);
        _log?.Invoke("Extracting relationships...");
        projectIndex = 0;
        progress?.Report(new IndexingProgress
        {
            Phase = "extracting_relationships",
            Description = "Extracting type relationships",
            ProjectIndex = 0,
            ProjectCount = totalProjects
        });
        foreach (var project in solution.Projects)
        {
            if (!processSet.Contains(project.Id) || SkipForTimeBudget(project)) continue;
            EnterProject();
            projectIndex++;
            progress?.Report(new IndexingProgress
            {
                Phase = "extracting_relationships",
                Description = $"Extracting relationships from {project.Name}",
                CurrentProject = project.Name,
                ProjectIndex = projectIndex,
                ProjectCount = totalProjects
            });
            Compilation? compilation;
            await using (LendIfIdle())
                compilation = await project.GetCompilationAsync(cancellationToken);
            if (compilation == null) continue;

            long? relProjectId = projectRoslynToId.TryGetValue(project.Id, out var relPid)
                ? relPid
                : null;

            foreach (var syntaxTree in compilation.SyntaxTrees)
            {
                ThrowIfCancelled();
                var semanticModel = compilation.GetSemanticModel(syntaxTree);
                var root = await syntaxTree.GetRootAsync(cancellationToken);

                foreach (var node in root.DescendantNodes())
                {
                    if (semanticModel.GetDeclaredSymbol(node, cancellationToken) is INamedTypeSymbol typeSymbol &&
                        !typeSymbol.IsImplicitlyDeclared &&
                        !SemanticSymbolKeyFactory.IsExcludedArtifact(typeSymbol))
                    {
                        var rels = RelationshipExtractor.ExtractRelationships(typeSymbol);
                        var instantiates = RelationshipExtractor.ExtractInstantiates(typeSymbol, compilation);
                        foreach (var (fromKey, toKey, kind) in rels.Concat(instantiates))
                        {
                            if (catalog.TryResolveEdge(fromKey, relProjectId, out var fromId) &&
                                catalog.TryResolveEdge(toKey, relProjectId, out var toId))
                            {
                                session.Begin();
                                relationshipStore.Insert(relationshipInsert, new RelationshipInfo
                                {
                                    FromSymbolId = fromId,
                                    ToSymbolId = toId,
                                    Kind = kind,
                                    LastIndexedAt = now
                                });
                                session.RowsWritten();
                            }
                        }
                    }
                }
            }
            session.Release();
        }

        // Phase 4: Extract references
        StartPhase(IndexPhaseNames.ExtractingReferences);
        _log?.Invoke("Extracting references...");
        projectIndex = 0;
        foreach (var project in solution.Projects)
        {
            if (!processSet.Contains(project.Id) || SkipForTimeBudget(project)) continue;
            EnterProject();
            projectIndex++;
            progress?.Report(new IndexingProgress
            {
                Phase = "extracting_references",
                Description = $"Extracting references from {project.Name}",
                CurrentProject = project.Name,
                ProjectIndex = projectIndex,
                ProjectCount = totalProjects
            });
            Compilation? compilation;
            await using (LendIfIdle())
                compilation = await project.GetCompilationAsync(cancellationToken);
            if (compilation == null) continue;

            long? refProjectId = projectRoslynToId.TryGetValue(project.Id, out var refPid)
                ? refPid
                : null;

            // No per-file reference clear here: the symbol phase already reset every processed
            // project (DeleteByProject), which cascade-deleted the references those symbols owned —
            // including cross-project usages that point INTO this project's declarations. Re-deleting
            // by usage file after inserts have begun is what dropped freshly-inserted cross-project
            // rows when a dependency was processed before its consumer (acceptance criterion 4).

            foreach (var syntaxTree in compilation.SyntaxTrees)
            {
                ThrowIfCancelled();
                if (SymbolExtractor.IsGeneratedFile(syntaxTree.FilePath))
                    continue;

                var semanticModel = compilation.GetSemanticModel(syntaxTree);
                var root = await syntaxTree.GetRootAsync(cancellationToken);

                foreach (var node in root.DescendantNodes())
                {
                    var declaredSymbol = semanticModel.GetDeclaredSymbol(node, cancellationToken);
                    if (declaredSymbol == null || declaredSymbol.IsImplicitlyDeclared)
                        continue;

                    // Only extract references for types and type members
                    if (SymbolExtractor.MapSymbolKind(declaredSymbol) == null ||
                        SemanticSymbolKeyFactory.IsExcludedArtifact(declaredSymbol))
                        continue;

                    var declKey = SemanticSymbolKeyFactory.DeclarationKey(declaredSymbol);
                    if (!catalog.TryResolveEdge(declKey, refProjectId, out var symbolId))
                        continue;

                    var refs = await ReferenceExtractor.ExtractReferencesAsync(
                        declaredSymbol, symbolId, solution, projectRoslynToId);

                    foreach (var refInfo in refs)
                    {
                        session.Begin();
                        referenceStore.Insert(referenceInsert, refInfo);
                        session.RowsWritten();
                    }
                }
            }

            // The legacy path drops unbound names, so measure them with the document walk (counts only, nothing
            // persisted) to let binding health mark a degraded project partial (issue #234).
            if (refProjectId is { } countedProjectId &&
                (bindingProjectPaths.ContainsKey(countedProjectId) || providerBindingPaths.ContainsKey(countedProjectId)))
            {
                var counter = new BindingCounter();
                foreach (var syntaxTree in compilation.SyntaxTrees)
                {
                    ThrowIfCancelled();
                    if (SymbolExtractor.IsGeneratedFile(syntaxTree.FilePath))
                        continue;
                    var countingSet = new DocumentContributionSet();
                    DocumentSemanticExtractor.ExtractDocument(
                        await syntaxTree.GetRootAsync(cancellationToken), compilation.GetSemanticModel(syntaxTree),
                        syntaxTree.FilePath, countingSet, includeDataflow: false);
                    counter.NamesExamined += countingSet.NamesExamined;
                    counter.UnboundNames += countingSet.UnboundNames;
                    counter.UnboundNameSamples.MergeFrom(countingSet.UnboundNameSamples);
                    counter.UnboundInvocations += countingSet.UnboundInvocations;
                }
                if (bindingProjectPaths.ContainsKey(countedProjectId))
                    bindingCounts[countedProjectId] = counter;
                else
                    providerBindingCounts[countedProjectId] = counter;
            }

            _log?.Invoke($"  {project.Name}: references extracted");
            session.Release();
        }
        }

        // Phase 4.5: Extract tagged comments (gated: standard+ profiles only)
        if (extractComments)
        {
        StartPhase(IndexPhaseNames.ExtractingComments);
        _log?.Invoke("Extracting tagged comments...");
        projectIndex = 0;
        var commentStore = new CommentStore(conn);
        commentStore.Files = fileStore;
        using var commentInsert = commentStore.CreateInsertCommand();
        foreach (var project in solution.Projects)
        {
            if (!processSet.Contains(project.Id) || SkipForTimeBudget(project)) continue;
            EnterProject();
            projectIndex++;
            progress?.Report(new IndexingProgress
            {
                Phase = "extracting_comments",
                Description = $"Extracting comments from {project.Name}",
                CurrentProject = project.Name,
                ProjectIndex = projectIndex,
                ProjectCount = totalProjects
            });
            // Comments need syntax only: parsing the documents never builds (and so never retains) a compilation,
            // which is what the windowed phases above exist to bound (issue #388), nor does it leave a tree cached
            // on the solution for every document of the repository (issue #492).
            if (!project.SupportsCompilation) continue;

            if (project.FilePath == null || !projectRoslynToId.TryGetValue(project.Id, out var commentProjectId))
                continue;

            // The symbol-phase reset already cascade-deleted this project's comments (comments FK to
            // file_version, and the project's file_versions were deleted there). Re-clear defensively
            // so a comment-only re-run still drops stale rows (files deleted/renamed away) before
            // re-extract; it is project-scoped (file_version → file → project_id), never cross-project.
            session.Begin();
            commentStore.DeleteByProject(commentProjectId);

            foreach (var document in project.Documents)
            {
                ThrowIfCancelled();
                if (SymbolExtractor.IsGeneratedFile(document.FilePath ?? string.Empty))
                    continue;

                // Parsing writes nothing, so a stretch of comment-free documents must not keep the write lock open.
                session.ReleaseIfHeldTooLong();
                await YieldBetweenBatches();
                var syntaxTree = await CommentExtractor.ParseUncachedAsync(document, cancellationToken);
                if (syntaxTree == null)
                    continue;

                var comments = CommentExtractor.ExtractComments(syntaxTree);
                foreach (var comment in comments)
                {
                    var enclosingSymbolId = ResolveEnclosingSymbol(comment.Line, comment.FilePath, commentProjectId, symbolStore);
                    session.Begin();
                    commentStore.Insert(commentInsert, commentProjectId, comment.FilePath, comment.Line, comment.Tag,
                                       comment.Text, enclosingSymbolId, now);
                    session.RowsWritten();
                }
            }

            _log?.Invoke($"  {project.Name}: comments extracted");
            session.Release();
            await YieldBetweenBatches();
        }
        }

        // Phase 5: Extract call graph and dataflow (legacy path; skipped when the document-oriented
        // extractor above has already produced call edges + dataflow)
        if (!_useDocumentExtractor)
        {
        StartPhase(IndexPhaseNames.ExtractingCallGraph);
        _log?.Invoke("Extracting call graph...");
        projectIndex = 0;
        foreach (var project in solution.Projects)
        {
            if (!processSet.Contains(project.Id) || SkipForTimeBudget(project)) continue;
            EnterProject();
            projectIndex++;
            progress?.Report(new IndexingProgress
            {
                Phase = "extracting_call_graph",
                Description = $"Extracting call graph from {project.Name}",
                CurrentProject = project.Name,
                ProjectIndex = projectIndex,
                ProjectCount = totalProjects
            });
            Compilation? compilation;
            await using (LendIfIdle())
                compilation = await project.GetCompilationAsync(cancellationToken);
            if (compilation == null) continue;

            long? callProjectId = projectRoslynToId.TryGetValue(project.Id, out var callPid)
                ? callPid
                : null;

            // No per-file call-edge clear here: the symbol phase's DeleteByProject already cascaded
            // this project's outbound call edges and the inbound edges targeting its methods. Deleting
            // by call-site file after inserts began would drop freshly-inserted cross-project edges.

            foreach (var syntaxTree in compilation.SyntaxTrees)
            {
                ThrowIfCancelled();
                if (SymbolExtractor.IsGeneratedFile(syntaxTree.FilePath))
                    continue;

                var semanticModel = compilation.GetSemanticModel(syntaxTree);
                var root = await syntaxTree.GetRootAsync(cancellationToken);

                foreach (var node in root.DescendantNodes())
                {
                    var declaredSymbol = semanticModel.GetDeclaredSymbol(node, cancellationToken);
                    if (declaredSymbol is not IMethodSymbol methodSymbol || declaredSymbol.IsImplicitlyDeclared)
                        continue;

                    var callerKey = SemanticSymbolKeyFactory.DeclarationKey(methodSymbol);
                    if (!catalog.TryResolveEdge(callerKey, callProjectId, out var callerSymbolId))
                        continue;

                    var edges = await CallGraphBuilder.BuildCallGraphAsync(methodSymbol, project);

                    foreach (var edge in edges)
                    {
                        if (catalog.TryResolveEdge(edge.CalleeKey, callProjectId, out var calleeSymbolId))
                        {
                            session.Begin();
                            var edgeId = callGraphStore.Insert(callGraphInsert, new CallGraphEdge
                            {
                                CallerSymbolId = callerSymbolId,
                                CalleeSymbolId = calleeSymbolId,
                                CallSiteFile = edge.CallSiteFile,
                                CallSiteLine = edge.CallSiteLine,
                                LastIndexedAt = now
                            });
                            session.RowsWritten();

                            // Extract and store dataflow for this call site
                            if (persistDataflow && edge.InvocationSyntax != null && edge.SemanticModel != null)
                            {
                                var dfResult = DataflowExtractor.ExtractFromInvocation(
                                    edge.InvocationSyntax, edge.SemanticModel);

                                foreach (var arg in dfResult.Arguments)
                                {
                                    argumentFlowStore.Insert(argumentFlowInsert, edgeId, arg.ParameterOrdinal, arg.ParameterName,
                                        arg.ArgumentExpression, arg.ArgumentKind, arg.SourceSymbolFqn, now);
                                    session.RowsWritten();
                                }

                                if (dfResult.ReturnDestination != null)
                                {
                                    returnFlowStore.Insert(returnFlowInsert, edgeId, dfResult.ReturnDestination.DestinationKind,
                                        dfResult.ReturnDestination.DestinationVariable,
                                        dfResult.ReturnDestination.DestinationSymbolFqn, now);
                                    session.RowsWritten();
                                }
                            }
                        }
                    }
                }
            }

            _log?.Invoke($"  {project.Name}: call graph extracted");
            session.Release();
        }
        }

        // Phase 6: Record project dependencies
        if (repoRoot != null)
        {
            StartPhase(IndexPhaseNames.RecordingDependencies);
            _log?.Invoke("Recording project dependencies...");
            progress?.Report(new IndexingProgress
            {
                Phase = "recording_dependencies",
                Description = "Recording project dependencies",
                ProjectIndex = totalProjects,
                ProjectCount = totalProjects
            });
            var deps = DependencyExtractor.ExtractDependencies(solution, projectRoslynToId, submodules, repoRoot);
            // Replace the dependency set for the projects this run actually (re)built. Registration
            // covers every project so the extractor can resolve every edge's endpoints, but only the
            // processed projects' consumer edges are cleared and re-inserted: for a full index that is
            // every project (identical to before); for an incremental/overlay run the out-of-closure
            // (shared base) projects' edges are left untouched, so an overlay never mutates a published
            // base snapshot's project_dependencies (issue #44). By the undirected-closure property a
            // processed consumer's dependencies are themselves processed, so no processed edge is lost.
            var processedProjectIds = new HashSet<long>();
            foreach (var project in solution.Projects)
                if (processSet.Contains(project.Id) && projectRoslynToId.TryGetValue(project.Id, out var procId))
                    processedProjectIds.Add(procId);

            session.Begin();
            foreach (var pid in processedProjectIds)
                dependencyStore.DeleteByConsumer(pid);
            foreach (var dep in deps)
            {
                if (dep.DependencyProjectId == 0)
                    continue; // Skip NuGet refs with no indexed project
                if (!processedProjectIds.Contains(dep.ConsumerProjectId))
                    continue; // Only (re)write edges for the processed consumers (issue #44 for overlays)
                dependencyStore.Insert(dep);
            }
            _log?.Invoke($"  {deps.Count} dependencies recorded");

            // Phase 12: persist a snapshot_dependencies edge for each submodule reference so a
            // cross-repository usage query can narrow to authorized consumers via this catalog before
            // searching the provider symbol's occurrences. The edge carries the parent's own pin and
            // dirty state (criterion 2: each parent retains its edge), keyed by consumer snapshot even
            // when the project version is shared so updating one parent's pin never rewrites another's (criterion 6).
            if (activeSnapshotId is long consumerSnapshotId)
            {
                foreach (var dep in deps)
                {
                    if (dep.ReferenceKind != "submodule_ref" || dep.DependencyProjectId == 0)
                        continue;
                    if (!processedProjectIds.Contains(dep.ConsumerProjectId) && !reuse.Reused.Contains(dep.ConsumerProjectId))
                        continue;
                    // A submodule_ref whose CONSUMER is itself a provider project is an INTRA-submodule
                    // project reference (one provider project referencing another in the same submodule),
                    // not a parent -> provider cross-repo edge. Recording it would attribute a provider
                    // project to THIS parent's snapshot and surface the provider's own internal reference
                    // as a cross-repository usage under the parent's branch/commit — skip it.
                    if (providerProjectInfo.ContainsKey(dep.ConsumerProjectId))
                        continue;
                    if (!providerProjectInfo.TryGetValue(dep.DependencyProjectId, out var prov))
                        continue;
                    snapshotDependencyStore.Insert(new SnapshotDependencyEdge
                    {
                        ConsumerSnapshotId = consumerSnapshotId,
                        ConsumerProjectId = dep.ConsumerProjectId,
                        ProviderSnapshotId = prov.snapshotId,
                        ProviderProjectId = dep.DependencyProjectId,
                        ProviderRepositoryId = prov.repoId,
                        ProviderCommitSha = prov.commit,
                        ReferenceKind = dep.ReferenceKind,
                        SubmoduleDirty = prov.dirty,
                        CreatedAt = now
                    });
                    session.RowsWritten();
                }
            }

            session.Release();
            await YieldBetweenBatches();
        }

        // Phase 7: Capture API surface snapshots for projects with inbound dependencies
        StartPhase(IndexPhaseNames.CapturingApiSurface);
        _log?.Invoke("Capturing API surface snapshots...");
        progress?.Report(new IndexingProgress
        {
            Phase = "capturing_api_surface",
            Description = "Capturing API surface snapshots",
            ProjectIndex = totalProjects,
            ProjectCount = totalProjects
        });
        var gitCommit = isFullIndex && effectiveCtx?.Coverage != null ? effectiveCtx.CommitSha : GetHeadCommit(repoRoot);
        if (gitCommit != null)
        {
            // Partition the projects this run rebuilt into those that still have inbound dependencies
            // and those that don't. Every rebuilt project's current-commit snapshot is purged first so
            // a project that lost its last consumer since the previous run does not keep a stale
            // current-commit snapshot (a fresh full index would not create one); snapshots captured at
            // other commits are historical and left untouched (criterion 7).
            var rebuiltProjectIds = new List<long>();
            var projectsWithConsumers = new HashSet<long>();
            var referencedProjects = solution.Projects.SelectMany(p => p.ProjectReferences).Select(r => r.ProjectId).ToHashSet();
            foreach (var project in solution.Projects)
            {
                if (!processSet.Contains(project.Id) && !reuse.Reused.Contains(projectRoslynToId.GetValueOrDefault(project.Id)))
                    continue;
                if (projectRoslynToId.TryGetValue(project.Id, out var pid))
                {
                    rebuiltProjectIds.Add(pid);
                    if (referencedProjects.Contains(project.Id))
                        projectsWithConsumers.Add(pid);
                }
            }

            session.Begin();
            foreach (var pid in rebuiltProjectIds)
                apiSurfaceStore.DeleteByProjectAndCommit(pid, gitCommit);

            foreach (var projectId in projectsWithConsumers)
            {
                // Get all public/protected symbols for this project
                var publicSymbols = symbolStore.GetByProjectAndAccessibility(projectId, ["public", "protected"]);
                foreach (var sym in publicSymbols)
                {
                    var sigHash = sym.SignatureHash ?? ComputeSignatureHash(sym.Signature ?? sym.FullyQualifiedName);
                    apiSurfaceStore.Insert(new ApiSurfaceSnapshot
                    {
                        ProjectId = projectId,
                        SymbolId = sym.Id,
                        SymbolKey = sym.SymbolKey,
                        FullyQualifiedName = sym.FullyQualifiedName,
                        Accessibility = SymbolStore.FormatAccessibility(sym.Accessibility),
                        SignatureHash = sigHash,
                        CapturedAt = now,
                        GitCommit = gitCommit
                    });
                    session.RowsWritten();
                }
            }
            _log?.Invoke($"  API surface captured for {projectsWithConsumers.Count} project(s)");
        }
        // The pinned-state re-verification below runs git; it must not hold the write lock.
        session.Release();
        await YieldBetweenBatches();
        ThrowIfCancelled();

        FinishPhase();

        // Issue #49: re-verify the pinned git state NOW — after every source byte has been read during
        // extraction and BEFORE any generation/snapshot pointer is flipped. If HEAD or the working tree
        // moved since the baseline capture (a mid-pass commit/checkout/rebase/stash/edit), abort the pass
        // WITHOUT publishing: throwing here unwinds before MarkComplete, so the write session rolls back
        // its open batch and the run scope abandons the staging generation on dispose (swept by
        // Recover()) — exactly like a crashed pass. No mixed-state generation is ever published; a
        // subsequent stable pass (bounded retry, else the periodic reconcile) publishes the correct
        // single-state snapshot. Only guards the snapshot path (a baseline is captured only when a
        // git-backed snapshot context is in play); the legacy mutable-row path is unaffected. A failed
        // re-capture (null) is treated fail-closed: the state cannot be proven stable, so the pass aborts.
        if (gitStateGuardActive)
        {
            var gitStateNow = _gitStateProbe.Capture(repoRoot);
            if (gitStateNow == null || !gitStateBaseline!.Matches(gitStateNow))
            {
                if (metrics != null)
                {
                    totalStopwatch.Stop();
                    metrics.TotalDurationMs = totalStopwatch.ElapsedMilliseconds;
                    metrics.Status = IndexRunStatus.Cancelled;
                    metrics.FailureReason = "git state moved mid-pass; index aborted without publishing (issue #49)";
                }
                throw new GitStateMovedException(
                    "The git HEAD or working tree moved during indexing; the pass was aborted before publishing " +
                    "so no mixed-state generation is committed. A subsequent pass over the stable tree will " +
                    "publish the correct snapshot (issue #49).");
            }
        }

        // Publish the generation atomically with the final batch of data: the completion pointer flip
        // enrols in the still-open write transaction, so a reader either sees the previous complete run
        // or this one — never a "complete" pointer without its committed data. If the guarded update
        // publishes no row (e.g. recovery abandoned this run under an unsupported second writer), abort
        // before committing so disposal rolls back the final batch and leaves the ledger consistent.
        // The publish is ONE transaction: it opens here, after the git re-verification, and only Complete() commits it.
        session.Begin();
        var completedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        // Completeness gate (criterion 3): if any processed project failed to produce a compilation, this
        // full-index generation is incomplete. Persist it as a diagnosable PARTIAL snapshot but do NOT
        // publish the run pointer or advance the branch — the previous complete generation stays selected
        // and readable, so a failed/partial snapshot is never served as a branch head. The (unpublished)
        // staging run is abandoned on dispose; a later re-index of the same commit resets the snapshot to
        // pending and retries. Only the snapshot path gates here; the legacy mutable-row path is unchanged.
        if ((isFullIndex || isOverlayRun) && compilationFailures > 0 && activeSnapshotId is long partialId && snapshotStore != null)
        {
            snapshotStore.MarkStatus(partialId, SnapshotStatus.Partial);
            session.Complete();
            if (metrics != null)
            {
                totalStopwatch.Stop();
                metrics.TotalDurationMs = totalStopwatch.ElapsedMilliseconds;
                metrics.Status = IndexRunStatus.Failed;
            }
            _log?.Invoke($"Index produced a PARTIAL snapshot: {compilationFailures} project(s) failed to compile. " +
                         "It is retained for diagnosis but was NOT selected; the previous complete generation " +
                         "remains the current head (criterion 3).");
            progress?.Report(new IndexingProgress
            {
                Phase = "partial",
                Description = "Index incomplete — partial snapshot not selected",
                ProjectIndex = totalProjects,
                ProjectCount = totalProjects
            });
            return;
        }

        if (runStore.MarkComplete(runScope.RunId, completedAt, projectRoslynToId.Count) != 1)
            throw new InvalidOperationException(
                $"Index run {runScope.RunId} was not in staging state at publish; aborting to avoid a false completion.");

        // Publish + select the snapshot in the SAME transaction as the data and the run pointer (full
        // index only; incremental mutates the working head in place). The branch pointer is advanced to
        // the snapshot ONLY after its status flips to complete, and both happen inside this still-open
        // write transaction, so a concurrent reader resolving the default branch sees exactly one
        // complete, selected snapshot — the previous one until this commit lands, then this one — never a
        // half-built pending generation and never a torn mix (criterion 7 / whole-generation isolation).
        if (isFullIndex && activeSnapshotId is long publishId && snapshotStore != null && repositoryId is long publishRepoId
            && effectiveCtx != null)
        {
            if (snapshotStore.MarkComplete(publishId, completedAt) != 1)
                throw new InvalidOperationException(
                    $"Snapshot {publishId} was not pending at publish; aborting to avoid a false completion.");

            // Record the worker-computed coverage in the SAME transaction as the publish (issue #119), so
            // no reader or crash can observe this service snapshot published without its coverage. The binding
            // health measured while persisting this run's occurrences is folded in: a project whose code did not
            // bind makes the verdict partial, because references and calls inside it may be missing. So is what the
            // time budget left out (issue #245), whose reason goes first.
            var publishCtx = WithTimeBudget(
                WithBindingHealth(effectiveCtx, bindingProjectPaths, bindingCounts,
                    providerSubmodulePaths.Values.SelectMany(p => p).ToList()),
                solution, solutionMembership, projectRoslynToId, budgetNotIndexed, budgetNotExtracted);
            if (publishCtx.Coverage is { TimeBudget: not null } budgeted)
                _log?.Invoke($"  {budgeted.Reasons[0]}");
            if (publishCtx.Coverage is { } summary)
            {
                var eligibility = reuseEnabled
                    ? reuse.Publish(publishId, solution, projectRoslynToId, bindingCounts, budgetNotIndexed,
                        budgetNotExtracted, providerProjectInfo.Keys.ToHashSet(), providerBindingCounts)
                    : "reuse_disabled";
                var indexed = processSet.Count - budgetNotIndexed.Count;
                publishCtx = publishCtx with { Coverage = summary with { ProjectsReused = reuse.ReusedCount, ProjectsIndexed = indexed } };
                _log?.Invoke($"Snapshot {publishId}: projects_reused={reuse.ReusedCount} projects_indexed={indexed} {eligibility}");
                if (reuse.RootSummary is { } roots) _log?.Invoke($"Snapshot {publishId}: {roots}");
            }
            RecordCoverage(conn, publishId, publishCtx, completedAt, rebuildOriginalIdentities[publishId]);

            AdvanceBranchToSnapshot(snapshotStore, publishRepoId, effectiveCtx, publishId, completedAt);

            // Reclaim the now-superseded pre-Phase-9 mutable rows (snapshot_id IS NULL) so the database
            // returns to ~1x, first re-pointing their historical api-surface snapshots onto the new
            // snapshot's project rows so those comparisons survive the sweep (criterion 5 + Condition E).
            ReconcileLegacyRows(conn, publishId);
        }

        // Phase-10 overlay publish (issue #44): publish the overlay generation and advance the branch to
        // it in the SAME transaction as the data and the run pointer, mirroring the full-index atomicity
        // so MCP never reads a half-updated overlay. CRUCIALLY, the base snapshot is NEVER superseded:
        // AdvanceBranchToOverlay only supersedes the branch's previous target when that target was itself
        // an overlay (a prior working-tree delta being replaced by a newer one), so the committed base
        // stays Complete and its shared rows remain readable.
        if (isOverlayRun && activeSnapshotId is long overlayPublishId && snapshotStore != null
            && repositoryId is long overlayRepoId && effectiveCtx != null)
        {
            if (snapshotStore.MarkComplete(overlayPublishId, completedAt) != 1)
                throw new InvalidOperationException(
                    $"Overlay snapshot {overlayPublishId} was not pending at publish; aborting to avoid a false completion.");

            // Issue #119: a BASELESS (remote-base) overlay has no local base row to read coverage from, so
            // the peer-reported base coverage is recorded on the overlay itself, in the publish transaction.
            // A local-base overlay reads its base's row instead and never records its own.
            if (overlay?.BaseSnapshotId is null)
                RecordCoverage(conn, overlayPublishId, effectiveCtx, completedAt, rebuildOriginalIdentities[overlayPublishId]);

            AdvanceBranchToOverlay(snapshotStore, overlayRepoId, effectiveCtx, overlayPublishId, completedAt);
        }

        // Phase 12: publish each deduplicated PROVIDER snapshot this run staged, in the SAME write
        // transaction as the parent generation and the run pointer, so a reader either sees the provider
        // fully committed or not at all. A provider that was already complete (reused via dedup) is never
        // in this set. Unlike the parent gate we do not throw when the guarded flip writes no row: a
        // provider generation is neutral shared infrastructure, and a concurrent/idempotent completion is
        // tolerable (it stays complete either way) rather than a reason to abort the parent publish.
        // Issue #162: each provider publish also records the worker-computed coverage of its subtree in
        // this transaction, so a direct ensure that later reuses the provider reports an honest verdict.
        if (snapshotStore != null)
        {
            foreach (var providerSnapshotId in providerSnapshotsToPublish)
            {
                if (snapshotStore.MarkComplete(providerSnapshotId, completedAt) != 1)
                    continue;
                _log?.Invoke($"  Published provider snapshot {providerSnapshotId} (deduplicated submodule).");
                if (effectiveCtx != null)
                    RecordProviderCoverage(conn, providerSnapshotId,
                        providerSubmodulePaths.GetValueOrDefault(providerSnapshotId), effectiveCtx, completedAt,
                        rebuildOriginalIdentities[providerSnapshotId],
                        providerBindingCounts
                            .Where(c => providerProjectInfo.TryGetValue(c.Key, out var info) && info.snapshotId == providerSnapshotId)
                            .Select(c => new ProjectBindingCounts(
                                providerBindingPaths[c.Key].Path, providerBindingPaths[c.Key].TargetFramework,
                                c.Value.NamesExamined, c.Value.UnboundNames, c.Value.UnboundInvocations,
                                c.Value.CandidateOccurrences, UnboundNameSamples: c.Value.UnboundNameSamples.Samples(effectiveCtx.CheckoutDir)))
                            .ToList(),
                        providerSubmodulePaths.Values.SelectMany(p => p).ToList());
            }
        }

        session.Complete();
        runScope.Detach();

        // Post-publish maintenance/provenance only: the generation is already durably published, so a
        // checkpoint or footprint failure must not turn a successful index into a reported failure.
        var finalWalBytes = _db.WalBytes;
        var finalShmBytes = _db.ShmBytes;
        try
        {
            _db.Checkpoint();
            runStore.RecordFootprint(runScope.RunId, _db.MainDbBytes, finalWalBytes, finalShmBytes);
        }
        catch (SqliteException ex)
        {
            _log?.Invoke($"  Post-publish maintenance (checkpoint/footprint) failed, index already published: {ex.Message}");
        }

        if (metrics != null)
        {
            // Stop the clock before collecting row metrics so the post-index aggregate queries
            // (a DISTINCT scan over every reference row) never inflate total_duration_ms.
            totalStopwatch.Stop();
            metrics.TotalDurationMs = totalStopwatch.ElapsedMilliseconds;
            // Issue #267: the scan covers the whole catalog, so only a caller that asked for row counts (the benchmark
            // harness) pays for it, and it never fails an index that is already published.
            if (metrics.CollectRowCounts)
            {
                try
                {
                    metrics.Rows = new IndexMetricsStore(conn).Collect();
                }
                catch (SqliteException ex)
                {
                    _log?.Invoke($"  Row metrics could not be collected, index already published: {ex.Message}");
                }
            }
            metrics.Status = IndexRunStatus.Completed;
        }

        if (catalog.AmbiguousEdgeBindings > 0)
        {
            _log?.Invoke($"  {catalog.AmbiguousEdgeBindings} edge(s) bound to a deterministic pick " +
                         "due to a key defined in multiple projects. References and call callees use " +
                         "compilation-scoped exact resolution, so these are residual key-only bindings: " +
                         "relationship endpoints, or a target that mapped to no indexed project.");
        }

        _log?.Invoke("Indexing complete.");
        progress?.Report(new IndexingProgress
        {
            Phase = "complete",
            Description = "Indexing complete",
            ProjectIndex = totalProjects,
            ProjectCount = totalProjects
        });
    }

    /// <summary>
    /// Records a content fingerprint in <c>file_index</c> for every non-generated, on-disk source file
    /// owned by this logical (per-TFM) project. Seeding this during a full index is what lets a later
    /// daemon restart short-circuit unchanged files to zero work, and gives the incremental path a
    /// per-file baseline to diff against. Files that are not present on disk (e.g. an in-memory
    /// ad-hoc workspace used in tests) are skipped — no stable content hash can be taken for them.
    /// </summary>
    private static void SeedFileIndex(
        Compilation? compilation,
        long projectId,
        FileStore fileStore,
        IndexWriteSession session,
        long now)
    {
        if (compilation == null) return;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var syntaxTree in compilation.SyntaxTrees)
        {
            var filePath = syntaxTree.FilePath;
            if (string.IsNullOrEmpty(filePath) || SymbolExtractor.IsGeneratedFile(filePath))
                continue;
            if (!File.Exists(filePath) || !seen.Add(filePath))
                continue;

            // Ensure a file_version exists for every on-disk source file, including those with no
            // top-level symbols. The symbol phase already seeded versions for files it touched;
            // select-existing-first reuses those rows (no re-hash), so this only adds the gaps and the
            // fingerprint hash is a raw SHA-256 taken from disk — the same bytes the daemon compares.
            fileStore.ResolveFileVersionId(projectId, filePath, contentHash: null, lastIndexedAt: now);
            session.RowsWritten();
        }
    }

    /// <summary>
    /// Records each selected solution's <c>solution → project</c> mapping for a multi-solution workspace
    /// (issue #124). The combined workspace has no solution file of its own (projects are opened
    /// individually), so membership is computed by <see cref="ComputeSolutionMembership"/> from the loader's
    /// static per-solution declared lists plus the loaded project-reference graph. A selected solution with
    /// no loaded project is still upserted (with no mappings) so a <c>solution:</c> scope over it fails
    /// CLOSED instead of being mistaken for an unknown solution.
    /// </summary>
    private static void RecordSolutionMembership(
        Solution solution,
        IReadOnlyList<SolutionMembership> membership,
        IReadOnlyDictionary<ProjectId, long> projectRoslynToId,
        SolutionStore solutionStore,
        long now)
    {
        foreach (var (solutionPath, projectIds) in ComputeSolutionMembership(solution, membership, projectRoslynToId))
        {
            var solutionId = solutionStore.Upsert(solutionPath, Path.GetFileNameWithoutExtension(solutionPath), now);
            foreach (var pid in projectIds)
                solutionStore.AddProjectMapping(solutionId, pid);
        }
    }

    /// <summary>
    /// For each selected solution, the registered (per-TFM) project ids it covers: every loaded project whose
    /// file the solution DECLARES (all of its TFM variants) plus everything reachable from those through the
    /// loaded <see cref="Project.ProjectReferences"/> graph. The transitive closure keeps parity with the
    /// single-solution path, which maps every workspace project (MSBuild loads referenced projects too), so
    /// adding an unrelated second solution never shrinks the first solution's scope; following the Roslyn
    /// references (not file paths) keeps membership per TFM. Declared-path matching uses the loader's own
    /// de-dup comparer so a mapping never disagrees with which project the union loaded. Ids are returned in
    /// ascending order per solution (deterministic).
    /// </summary>
    internal static IReadOnlyList<(string SolutionPath, IReadOnlyList<long> ProjectIds)> ComputeSolutionMembership(
        Solution solution,
        IReadOnlyList<SolutionMembership> membership,
        IReadOnlyDictionary<ProjectId, long> projectRoslynToId)
    {
        var projectsByPath = new Dictionary<string, List<Project>>(MultiSolutionLoader.ProjectPathComparer);
        foreach (var project in solution.Projects)
        {
            if (project.FilePath == null)
                continue;
            var full = Path.GetFullPath(project.FilePath);
            if (!projectsByPath.TryGetValue(full, out var variants))
                projectsByPath[full] = variants = [];
            variants.Add(project);
        }

        var result = new List<(string, IReadOnlyList<long>)>(membership.Count);
        foreach (var member in membership)
        {
            var visited = new HashSet<ProjectId>();
            var pending = new Queue<Project>();
            foreach (var declared in member.DeclaredProjects)
                if (projectsByPath.TryGetValue(Path.GetFullPath(declared), out var variants))
                    foreach (var variant in variants)
                        if (visited.Add(variant.Id))
                            pending.Enqueue(variant);

            var ids = new SortedSet<long>();
            while (pending.TryDequeue(out var project))
            {
                if (projectRoslynToId.TryGetValue(project.Id, out var pid))
                    ids.Add(pid);
                foreach (var reference in project.ProjectReferences)
                    if (solution.GetProject(reference.ProjectId) is { } referenced && visited.Add(referenced.Id))
                        pending.Enqueue(referenced);
            }
            result.Add((member.SolutionPath, ids.ToList()));
        }
        return result;
    }

    private static string? GetHeadCommit(string? repoRoot)
    {
        if (repoRoot == null) return null;
        try
        {
            var psi = new ProcessStartInfo(Sextant.Core.GitExecutable.Path, "rev-parse HEAD")
            {
                WorkingDirectory = repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process == null) return null;
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return process.ExitCode == 0 ? output : null;
        }
        catch { return null; }
    }

    private static string? RunGit(string repoRoot, string args)
    {
        try
        {
            var psi = new ProcessStartInfo(Sextant.Core.GitExecutable.Path, args)
            {
                WorkingDirectory = repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process == null) return null;
            var output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return process.ExitCode == 0 && output.Length > 0 ? output : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Resolves the repository/commit coordinates for the indexed working tree from git. Returns null
    /// when there is no git root or no HEAD commit (a legacy/no-git workspace), which keeps the
    /// orchestrator on the pre-Phase-9 mutable-row path.
    /// </summary>
    /// <summary>
    /// Advances a branch pointer to a just-published snapshot inside the caller's write transaction. The
    /// just-indexed branch is the working head, so when it is the default it becomes the SOLE default
    /// (demoting any sibling a prior full index left marked default; otherwise two is_default=1 rows would
    /// coexist and a scope-less query would resolve the older branch — criterion 6). Whatever the branch
    /// previously pointed at is superseded (never mutated — criterion 2), leaving exactly one complete,
    /// selected snapshot for the branch.
    /// </summary>
    public static void AdvanceBranchToSnapshot(
        SnapshotStore snapshotStore, long repositoryId, SnapshotContext ctx, long snapshotId, long completedAt)
    {
        // SVC-7: `branch_update: none` publishes (or re-selects) the snapshot but creates or moves NO branch
        // pointer, and wins over every other guard. Null/false for every local CLI/daemon run.
        if (ctx.SuppressBranchUpdate == true)
            return;
        if (snapshotStore.PreserveRebuildSelection(
            snapshotStore.GetBranchId(repositoryId, ctx.BranchName), snapshotId, ctx.BranchHeadSequence, completedAt))
            return;

        // SVC-6: a compare-and-swap on the pointer's current commit. A mismatch leaves the branch untouched —
        // no row is created and its default designation is not changed — so a stale push can neither move the
        // head nor re-create a retired branch. Null for every local CLI/daemon run.
        if (ctx.ExpectedHeadCommit is { } expectedHead)
        {
            // Issue #299: a branch the service retired as idle is re-created by an advance expecting its retired head.
            var guardedBranchId = snapshotStore.GetBranchId(repositoryId, ctx.BranchName);
            if (!snapshotStore.BranchHeadMatches(guardedBranchId, expectedHead, repositoryId, ctx.BranchName))
                return;
            var casOwnsDefault = snapshotStore.ShouldOwnDefault(
                repositoryId, ctx.BranchName, ctx.IsDefaultBranch, ctx.AllowImplicitDefault ?? true);
            var casBranchId = snapshotStore.EnsureBranch(repositoryId, ctx.BranchName, casOwnsDefault, completedAt);
            if (casOwnsDefault)
                snapshotStore.PromoteSoleDefaultBranch(repositoryId, casBranchId);
            snapshotStore.AdvanceBranchPointerIfHeadMatches(casBranchId, snapshotId, expectedHead, completedAt,
                preservePrevious: ctx.RebuildGeneration is not null);
            return;
        }

        // Decide default ownership BEFORE EnsureBranch (issue #104): whether the just-indexed branch owns
        // the repo default is decoupled from the "no branch name" heuristic — it is the ctx flag, or the
        // "first/sole consumer branch becomes default" safety net when the repo has no default yet (so a
        // service ensure that named this branch still leaves a snapshot the multi-tenant read selector can
        // resolve). Computing it first keeps the is_default transition monotonic (EnsureBranch then sets
        // the resolved value, so a re-ensured default is never demoted-then-re-promoted). For the local
        // path ctx.IsDefaultBranch is always true, so this short-circuits to the pre-#104 SQL byte-for-byte.
        // A caller that may not pick the default (AllowImplicitDefault false, issue #199) never gets the net.
        var ownsDefault = snapshotStore.ShouldOwnDefault(
            repositoryId, ctx.BranchName, ctx.IsDefaultBranch, ctx.AllowImplicitDefault ?? true);
        var branchId = snapshotStore.EnsureBranch(repositoryId, ctx.BranchName, ownsDefault, completedAt);
        if (ownsDefault)
            snapshotStore.PromoteSoleDefaultBranch(repositoryId, branchId);
        // Forward-only when the service ensure path supplies a head sequence (issue #84); unconditional
        // (byte-identical to the pre-#84 behavior) when it is null, which is every local CLI/daemon run.
        // The store method also supersedes the branch's previous target on a genuine advance.
        snapshotStore.AdvanceBranchPointerForwardOnly(branchId, snapshotId, ctx.BranchHeadSequence, completedAt);
    }

    /// <summary>
    /// Advances a branch pointer to a just-published OVERLAY (Phase 10, issue #44). Identical to
    /// <see cref="AdvanceBranchToSnapshot"/> EXCEPT it supersedes the branch's previous target only when
    /// that target was itself an overlay — a committed base snapshot is NEVER superseded, so it stays
    /// Complete and keeps serving the unchanged (shared) project rows the overlay layers on. Advancing
    /// from base→overlay therefore leaves the base Complete; advancing overlay→overlay supersedes the
    /// stale overlay so exactly one working-tree delta is selected at a time.
    /// </summary>
    private static void AdvanceBranchToOverlay(
        SnapshotStore snapshotStore, long repositoryId, SnapshotContext ctx, long overlaySnapshotId, long completedAt)
    {
        var branchId = snapshotStore.EnsureBranch(repositoryId, ctx.BranchName, ctx.IsDefaultBranch, completedAt);
        if (ctx.IsDefaultBranch)
            snapshotStore.PromoteSoleDefaultBranch(repositoryId, branchId);
        var previousSnapshot = snapshotStore.GetBranchSnapshotId(branchId);
        snapshotStore.SetBranchPointer(branchId, overlaySnapshotId, completedAt);
        if (previousSnapshot is long prev && prev != overlaySnapshotId
            && snapshotStore.GetById(prev)?.IsOverlay == true)
            snapshotStore.MarkStatus(prev, SnapshotStatus.Superseded);
    }

    /// <summary>
    /// Re-selects an existing, already-built immutable snapshot for a branch without rebuilding it — the
    /// idempotent duplicate-publish path (a Complete snapshot) and the branch-rollback / older-commit
    /// re-checkout path (a Superseded snapshot). Restores the snapshot to Complete (un-supersedes it) and
    /// (re)points the branch at it via <see cref="AdvanceBranchToSnapshot"/>. Never touches the snapshot's
    /// data rows, so the immutable snapshot stays byte-identical (criteria 1 &amp; 2). When the branch guard
    /// declines the pointer move (a lower #84 sequence, an SVC-6 head mismatch, or SVC-7
    /// <c>branch_update: none</c>) the snapshot is still restored to Complete, so it stays attached and
    /// resolvable by commit without becoming the branch head.
    /// </summary>
    private static void SelectExistingSnapshot(
        SnapshotStore snapshotStore, long repositoryId, SnapshotContext ctx, long snapshotId, long completedAt)
    {
        snapshotStore.MarkStatus(snapshotId, SnapshotStatus.Complete);
        AdvanceBranchToSnapshot(snapshotStore, repositoryId, ctx, snapshotId, completedAt);
    }

    // Persists the caller-computed coverage (issue #119) for a NEWLY published snapshot, inside the publish
    // transaction. A no-op when the caller computed none (local CLI/daemon). A fresh publish has no row yet,
    // so an existing one is an invariant violation (the snapshot id was reused under a stale row).
    private static void RecordCoverage(
        SqliteConnection conn, long snapshotId, SnapshotContext ctx, long recordedAt, string originalIdentityHash)
    {
        var coverage = WithRebuildProvenance(ctx, ctx.Coverage, originalIdentityHash);
        if (coverage is not null && !new SnapshotCoverageStore(conn).Record(snapshotId, coverage, recordedAt))
            throw new InvalidOperationException(
                $"Snapshot {snapshotId} already has a recorded coverage row at first publish (issue #119 invariant).");
    }

    private static SnapshotCoverage? WithRebuildProvenance(
        SnapshotContext ctx, SnapshotCoverage? coverage, string? originalIdentityHash)
    {
        if (ctx.RebuildGeneration is not { } generation)
            return coverage;
        return (coverage ?? throw new InvalidOperationException("A rebuild must record coverage.")) with
        {
            Rebuild = new SnapshotRebuild
            {
                Generation = generation,
                OriginalIdentityHash = originalIdentityHash
                    ?? throw new InvalidOperationException("A rebuild must record its original identity.")
            }
        };
    }

    // The root submodule discovery starts at: the worker's checkout when known, else the outermost git root over the
    // solution and its projects, so it never depends on which project is listed first (issue #373).
    internal static string? ResolveRepoRoot(Solution solution, SnapshotContext? ctx)
    {
        if (!string.IsNullOrEmpty(ctx?.CheckoutDir) && GitRemoteResolver.ResolveGitRoot(ctx.CheckoutDir) is { } checkoutRoot)
            return checkoutRoot;
        var paths = solution.FilePath is { Length: > 0 } sln
            ? new[] { sln }.Concat(solution.Projects.Select(p => p.FilePath).OfType<string>())
            : solution.Projects.Select(p => p.FilePath).OfType<string>();
        return GitRemoteResolver.ResolveOutermostGitRoot(paths);
    }

    /// <summary>
    /// Folds the binding health this run measured into the caller-computed coverage. Covers only the
    /// repository's own project versions (a Phase-12 provider's projects are not part of the parent's
    /// coverage). Unchanged when the caller computed no coverage (local CLI/daemon) or the run extracted nothing.
    /// </summary>
    // The project's path from the checkout root, as coverage names it (SnapshotCoverageBuilder.ReasonPath), when it
    // differs from the path relative to the project's own repository (a submodule project); otherwise null.
    internal static string? BindingCheckoutRoot(SnapshotContext? ctx, string? repoRoot) => ctx?.CheckoutDir ?? repoRoot;

    // checkoutRoot is the worker's checkout directory when known, else the first project's git root.
    internal static string? CheckoutRelativePath(string? checkoutRoot, string projectFile, string ownRelativePath)
    {
        if (checkoutRoot == null)
            return null;
        var relative = Path.GetRelativePath(checkoutRoot, projectFile).Replace('\\', '/');
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
               || string.Equals(relative, ownRelativePath, StringComparison.Ordinal)
            ? null
            : relative;
    }

    internal static SnapshotContext WithBindingHealth(
        SnapshotContext ctx, IReadOnlyDictionary<long, (string Path, string? TargetFramework, string? CheckoutPath)> projectPaths,
        IReadOnlyDictionary<long, BindingCounter> counts, IReadOnlyCollection<string>? providerPaths = null)
    {
        // A provider's projects belong to its own coverage row (issue #233), so a load issue under its submodule path
        // is reported there, never again in the parent's block.
        var loadIssues = ctx.ProjectLoadIssues;
        if (loadIssues is { Count: > 0 } && providerPaths is { Count: > 0 })
        {
            var prefixes = providerPaths.Select(p => NormalizeSubmodulePath(p) + "/").ToList();
            loadIssues = loadIssues
                .Where(i => !prefixes.Any(p => i.Key.Replace('\\', '/').StartsWith(p, StringComparison.Ordinal)))
                .ToDictionary(i => i.Key, i => i.Value, StringComparer.Ordinal);
        }
        if (ctx.Coverage is not { } coverage || (counts.Count == 0 && loadIssues is not { Count: > 0 }))
            return ctx;
        var projects = counts
            .Where(c => projectPaths.ContainsKey(c.Key))
            .Select(c =>
            {
                var (path, tfm, checkoutPath) = projectPaths[c.Key];
                return new ProjectBindingCounts(
                    path, tfm, c.Value.NamesExamined, c.Value.UnboundNames, c.Value.UnboundInvocations,
                    c.Value.CandidateOccurrences, checkoutPath, c.Value.UnboundNameSamples.Samples(ctx.CheckoutDir));
            });
        var health = BindingHealthBuilder.Build(projects, loadIssues, coverage.AllExclusions ?? coverage.Exclusions);
        return ctx with { Coverage = BindingHealthBuilder.Apply(coverage, health) };
    }

    /// <summary>
    /// Folds what the time budget left out into the caller-computed coverage (issue #245): the declared projects
    /// the loader did not open (<see cref="IndexTimeBudget.NotLoaded"/>), the project versions registered but not
    /// indexed (<paramref name="notIndexed"/>), and those indexed without relationships, references, calls or
    /// comments (<paramref name="notExtracted"/>). A selected solution is unfinished when it declares a project
    /// that was not loaded, or covers (declares or reaches through a project reference) a project version left
    /// out. A single-solution workspace has one solution covering every project. Unchanged when no budget was
    /// set, the caller computed no coverage, or nothing was left out.
    /// </summary>
    internal static SnapshotContext WithTimeBudget(
        SnapshotContext ctx, Solution solution, IReadOnlyList<SolutionMembership>? membership,
        IReadOnlyDictionary<ProjectId, long> projectRoslynToId, IReadOnlySet<ProjectId> notIndexed,
        IReadOnlySet<long> notExtracted)
    {
        if (ctx.TimeBudget is not { } budget || ctx.Coverage is not { } coverage)
            return ctx;
        var notLoaded = new HashSet<string>(budget.NotLoaded.Select(Path.GetFullPath), MultiSolutionLoader.ProjectPathComparer);
        if (notLoaded.Count == 0 && notIndexed.Count == 0 && notExtracted.Count == 0)
            return ctx;

        var leftOut = new HashSet<long>(notExtracted);
        foreach (var id in notIndexed)
            if (projectRoslynToId.TryGetValue(id, out var pid))
                leftOut.Add(pid);

        string Display(string path) => budget.CheckoutRoot is { } root
            ? Path.GetRelativePath(root, path).Replace('\\', '/')
            : Path.GetFileName(path);

        var unfinished = new List<string>();
        if (solution.FilePath != null && membership is not { Count: > 1 })
            unfinished.Add(Display(solution.FilePath));
        else if (membership is { Count: > 0 })
        {
            var covered = ComputeSolutionMembership(solution, membership, projectRoslynToId);
            for (var i = 0; i < membership.Count; i++)
            {
                if (membership[i].DeclaredProjects.Any(p => notLoaded.Contains(Path.GetFullPath(p)))
                    || covered[i].ProjectIds.Any(leftOut.Contains))
                    unfinished.Add(Display(membership[i].SolutionPath));
            }
        }

        var gap = TimeBudgetCoverageBuilder.Build(
            budget.Budget, notLoaded.Count, notIndexed.Count, notExtracted.Count, unfinished);
        return ctx with { Coverage = TimeBudgetCoverageBuilder.Apply(coverage, gap) };
    }

    /// <summary>The binding counts persisted for one project version during a run.</summary>
    internal sealed class BindingCounter
    {
        public long NamesExamined { get; set; }
        public long UnboundNames { get; set; }
        public UnboundNameCounts UnboundNameSamples { get; } = new();
        public long UnboundInvocations { get; set; }
        public long CandidateOccurrences { get; set; }
    }

    /// <summary>
    /// Records the coverage of a PROVIDER snapshot this run just published (issue #162), inside the publish
    /// transaction, from the worker-computed per-subtree verdicts. A no-op when the caller computed none
    /// (local CLI/daemon). Several submodule paths pinning the same commit share one provider: their verdicts
    /// merge worst-of, and a path the worker computed nothing for is recorded as partial rather than silently
    /// complete. Record-if-absent, never throws: a provider re-opened by #53 growth republishes the SAME
    /// snapshot id, and its first-publish verdict stays authoritative (coverage is immutable). A rebuilt
    /// provider had its stale row dropped when it was re-staged, so it records afresh.
    /// Binding health (issue #233) is measured like the parent's: <paramref name="bindingCounts"/> are the provider
    /// project versions this run extracted (provider-relative paths), the load issues under the submodule path(s)
    /// are re-keyed provider-relative, and the provider's own exclusions decide which degraded versions are not gaps.
    /// A provider reused from an earlier run is never in this set, so its stored block stays; one with no counts and
    /// no issues records no block, which reads as unknown. A load issue goes to the innermost provider whose path
    /// prefixes it (<paramref name="allProviderPaths"/>). A grown provider (#53) already has a row: the new projects'
    /// block is merged into it and the verdict updated.
    /// </summary>
    internal static void RecordProviderCoverage(
        SqliteConnection conn, long providerSnapshotId, IEnumerable<string>? submodulePaths, SnapshotContext ctx,
        long recordedAt, string? originalIdentityHash = null, IReadOnlyList<ProjectBindingCounts>? bindingCounts = null,
        IReadOnlyCollection<string>? allProviderPaths = null)
    {
        if (ctx.ProviderCoverage is not { } computed)
            return;
        var paths = (submodulePaths ?? []).ToList();
        var verdicts = new List<SnapshotCoverage>();
        foreach (var path in paths)
            verdicts.Add(computed.TryGetValue(path, out var coverage)
                ? coverage
                : new SnapshotCoverage
                {
                    Verdict = SnapshotCoverageVerdict.Partial,
                    Reasons = ["coverage was not computed for this provider's submodule, so it cannot be proven complete."]
                });
        if (verdicts.Count == 0)
            verdicts.Add(new SnapshotCoverage
            {
                Verdict = SnapshotCoverageVerdict.Partial,
                Reasons = ["the provider's submodule path is unknown, so its coverage cannot be proven complete."]
            });
        var merged = WorstOf(verdicts);
        if (bindingCounts != null)
        {
            var own = paths.Select(p => NormalizeSubmodulePath(p) + "/").ToList();
            var all = (allProviderPaths ?? paths).Select(p => NormalizeSubmodulePath(p) + "/").ToList();
            var issues = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, issue) in ctx.ProjectLoadIssues ?? new Dictionary<string, string>())
            {
                var normalized = key.Replace('\\', '/');
                // Only the innermost provider owning the path takes the issue (nested submodules).
                var innermost = all
                    .Where(p => normalized.StartsWith(p, StringComparison.Ordinal))
                    .OrderByDescending(p => p.Length)
                    .FirstOrDefault();
                if (innermost != null && own.Contains(innermost))
                    issues[normalized[innermost.Length..]] = issue;
            }
            if (bindingCounts.Count > 0 || issues.Count > 0)
            {
                var exclusions = verdicts.SelectMany(v => v.AllExclusions ?? v.Exclusions ?? []).ToList();
                var health = BindingHealthBuilder.Build(bindingCounts, issues, exclusions);
                var store = new SnapshotCoverageStore(conn);
                // A provider re-opened and republished with new projects (issue #53) keeps its row, but the new
                // projects' binding is folded in so a real unbound problem in them cannot read as complete.
                if (store.Get(providerSnapshotId) is { } recorded)
                {
                    var combined = recorded.Binding is { } before ? BindingHealthBuilder.Merge(before, health) : health;
                    var basis = recorded with
                    {
                        Reasons = recorded.Reasons.Where(r => !BindingHealthBuilder.IsBindingReason(r)).ToList()
                    };
                    store.Update(providerSnapshotId, BindingHealthBuilder.Apply(basis, combined));
                    return;
                }
                merged = BindingHealthBuilder.Apply(merged, health);
            }
        }
        new SnapshotCoverageStore(conn).Record(providerSnapshotId,
            WithRebuildProvenance(ctx, merged, originalIdentityHash)!, recordedAt);
    }

    // The worst of several coverage verdicts for one provider: complete only when every contributing path is
    // complete (then the first, since equal-commit checkouts describe the same tree); otherwise the first
    // partial one, carrying every distinct partial reason so no gap is hidden.
    private static SnapshotCoverage WorstOf(IReadOnlyList<SnapshotCoverage> verdicts)
    {
        var partials = verdicts.Where(v => v.IsPartial).ToList();
        if (partials.Count == 0)
            return verdicts[0];
        return partials[0] with { Reasons = partials.SelectMany(p => p.Reasons).Distinct(StringComparer.Ordinal).ToList() };
    }

    // `git submodule status` reports paths relative to the repository root with '/' separators; the worker keys
    // provider coverage the same way, so normalize defensively (a stray '\' or trailing '/') before the lookup.
    private static string NormalizeSubmodulePath(string path) => path.Replace('\\', '/').Trim('/');

    private void WarnOnCoverageMismatch(SqliteConnection conn, long snapshotId, SnapshotContext ctx)
    {
        if (ctx.Coverage is not { } computed)
            return;
        var recorded = new SnapshotCoverageStore(conn).Get(snapshotId);
        if (recorded is null)
            _log?.Invoke($"Snapshot {snapshotId} was reused without a recorded coverage verdict; coverage is unknown.");
        else if (!string.Equals(recorded.Verdict, computed.Verdict, StringComparison.Ordinal))
            _log?.Invoke($"Snapshot {snapshotId} recorded coverage '{recorded.Verdict}' but the current checkout " +
                         $"computes '{computed.Verdict}'; keeping the recorded (immutable) verdict.");
    }

    /// <summary>
    /// Re-selects an existing, already-built OVERLAY for a branch without rebuilding it — the Phase-10
    /// idempotent overlay path (restart with the same dirty state, or re-applying a working-tree delta
    /// that was previously built then superseded). Mirrors <see cref="SelectExistingSnapshot"/> but
    /// re-points the branch through <see cref="AdvanceBranchToOverlay"/>, so it supersedes only a stale
    /// OVERLAY the branch currently targets and NEVER the committed base (issue #44) — the branch may
    /// legitimately point at the base at this moment (delta built, reverted to clean, then re-applied).
    /// Never touches the overlay's data rows, so the immutable overlay stays byte-identical.
    /// </summary>
    private static void SelectExistingOverlay(
        SnapshotStore snapshotStore, long repositoryId, SnapshotContext ctx, long overlaySnapshotId, long completedAt)
    {
        snapshotStore.MarkStatus(overlaySnapshotId, SnapshotStatus.Complete);
        AdvanceBranchToOverlay(snapshotStore, repositoryId, ctx, overlaySnapshotId, completedAt);
    }

    internal static SnapshotContext? TryResolveSnapshotContext(string? repoRoot)
    {
        if (repoRoot == null) return null;
        var commit = GetHeadCommit(repoRoot);
        if (commit == null) return null;

        var rawRemote = GitRemoteResolver.ReadOriginRemote(repoRoot);
        var remote = rawRemote != null
            ? GitRemoteNormalizer.Normalize(rawRemote)
            : $"local://{Environment.MachineName}";
        var branch = RunGit(repoRoot, "rev-parse --abbrev-ref HEAD");
        if (string.IsNullOrEmpty(branch) || branch == "HEAD")
            branch = "HEAD"; // detached: a stable pointer name for the current checkout.

        return new SnapshotContext
        {
            RepositoryRemoteUrl = remote,
            CommitSha = commit,
            TreeSha = RunGit(repoRoot, "rev-parse HEAD^{tree}"),
            BranchName = branch,
            IsDefaultBranch = true
        };
    }

    /// <summary>
    /// One-time transition maintenance run inside the first snapshot's publish transaction: the
    /// pre-Phase-9 mutable rows (<c>snapshot_id IS NULL</c>) are now superseded by immutable snapshot
    /// rows, so reclaim them to keep the database at ~1x (Condition E). Their historical
    /// <c>api_surface_snapshots</c> are first re-pointed onto the newly-published snapshot's project rows
    /// (matched by logical canonical id) so API/semantic history survives the sweep (criterion 5); a
    /// legacy row still referenced by an un-re-pointable api snapshot is intentionally left in place
    /// rather than cascade-deleting that history. Idempotent: a no-op once no legacy rows remain.
    /// </summary>
    private static void ReconcileLegacyRows(SqliteConnection conn, long publishedSnapshotId)
    {
        using (var repoint = conn.CreateCommand())
        {
            repoint.CommandText = """
                UPDATE api_surface_snapshots
                   SET project_id = (
                       SELECT np.id FROM projects np
                       JOIN logical_projects lp ON lp.id = np.logical_project_id
                       WHERE np.snapshot_id = @snap
                         AND lp.canonical_id = (SELECT lg.canonical_id FROM projects lg
                                                 WHERE lg.id = api_surface_snapshots.project_id)
                       LIMIT 1)
                 WHERE project_id IN (SELECT id FROM projects WHERE snapshot_id IS NULL)
                   AND EXISTS (
                       SELECT 1 FROM projects np
                       JOIN logical_projects lp ON lp.id = np.logical_project_id
                       WHERE np.snapshot_id = @snap
                         AND lp.canonical_id = (SELECT lg.canonical_id FROM projects lg
                                                 WHERE lg.id = api_surface_snapshots.project_id));
                """;
            repoint.Parameters.AddWithValue("@snap", publishedSnapshotId);
            repoint.ExecuteNonQuery();
        }

        using var sweep = conn.CreateCommand();
        sweep.CommandText = """
            DELETE FROM projects
             WHERE snapshot_id IS NULL
               AND id NOT IN (SELECT project_id FROM api_surface_snapshots);
            """;
        sweep.ExecuteNonQuery();
    }

    private static string ComputeSignatureHash(string signature)
    {
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(signature));
        return Convert.ToHexStringLower(hashBytes);
    }

    /// <summary>
    /// Resolves an occurrence target (reference/call) to a stored symbol row. Prefers compilation-scoped
    /// exact resolution when the document extractor supplied the target's exact owning project
    /// (<paramref name="exactProjectId"/>) — restoring parity with the legacy declaration-anchored path
    /// and never counting an ambiguity — and falls back to key-only resolution (<see cref="SymbolCatalog.TryResolveEdge"/>,
    /// a deterministic pick that counts the ambiguity) for targets outside the indexed set.
    /// </summary>
    private static bool TryResolveTarget(SymbolCatalog catalog, ProjectReuse reuse, string targetKey, long? exactProjectId,
        long? ownerProjectId, out long symbolId)
    {
        if (exactProjectId is { } exact && catalog.TryResolveExact(targetKey, exact, out symbolId))
            return true;
        if (!catalog.TryResolveEdge(targetKey, ownerProjectId, out symbolId)) return false;
        if (ownerProjectId is long owner && !catalog.TryResolveExact(targetKey, owner, out _))
            reuse.UnverifiedBindings.Add(owner);
        return true;
    }

    private static long? ResolveEnclosingSymbol(int line, string filePath, long projectId, SymbolStore symbolStore)
    {
        // Scope to the comment's own logical (per-TFM) project so a shared source file does not attach
        // the comment to the sibling framework's identically-positioned symbol.
        var fileSymbols = symbolStore.GetByFile(filePath, projectId);
        var enclosing = fileSymbols
            .Where(s => s.LineStart <= line && s.LineEnd >= line)
            .OrderByDescending(s => s.LineStart)
            .FirstOrDefault();
        return enclosing?.Id;
    }
}

using Microsoft.Data.Sqlite;
using Sextant.Core;
using Sextant.Core.Platform;
using Sextant.Indexer;
using Sextant.Service.Restore;
using Sextant.Store;

namespace Sextant.Service.Contributions;

/// <summary>
/// Describes one client/CI contribution to capture: the solution to index, the exact committed coordinates
/// it was produced at, and the producing node's capability. The commit/tree/dirty facts are resolved by the
/// caller (the CLI reads them from git). A leased capture also checks the planned submodule pins.
/// </summary>
public sealed record ContributionCaptureRequest
{
    public ExternalPlan? Plan { get; init; }
    public string? CheckoutRoot { get; init; }
    public required string SolutionPath { get; init; }
    public required string RepositoryRemoteUrl { get; init; }
    public required string CommitSha { get; init; }
    public string? TreeSha { get; init; }
    public string? BranchName { get; init; }
    public bool IsDefaultBranch { get; init; }
    public bool WorkingTreeDirty { get; init; }
    public required ContributionProvenance Provenance { get; init; }

    /// <summary>The capability the producing node builds under (folded into the payload snapshot identity).</summary>
    public WorkerCapability Capability { get; init; } = WorkerCapability.LocalDefault;
}

/// <summary>
/// The CLIENT capture path (Phase 16): runs the in-process Roslyn indexer over an already-built checkout to
/// produce a self-contained payload catalog with a complete main snapshot and any providers, then builds the deterministic
/// contribution manifest and packs a content-addressed <see cref="ContributionArtifact"/>. This is the
/// environment that already HAS the required SDKs/workloads doing the semantic indexing at (or after)
/// compile time — directly answering "can client machines do some of the indexing?".
///
/// The payload snapshot is stamped with the node's capability fingerprint (via the snapshot context), so
/// the server's "declared == built" check passes and a Windows/macOS-produced contribution assembles ONLY
/// with compatible inputs (acceptance criterion 4). The whole artifact is content-addressed, so re-running
/// capture on the same clean commit yields an idempotent, no-op re-upload (criterion 2).
///
/// It requires a real MSBuild/Roslyn toolchain, so it is exercised by an env-gated smoke test; the manifest
/// derivation and artifact packing it delegates to are covered hermetically.
/// </summary>
public static class ContributionCapture
{
    internal static Func<string, IReadOnlyList<string>, string, Action<string>?, CancellationToken, Task<PackageRestoreOutcome>> PlanPackageRestore { get; set; } =
        static async (root, solutions, scratchDir, log, cancellationToken) =>
        {
            var runner = CreatePlanRestoreRunner(System.Reflection.Assembly.GetEntryAssembly()?.Location, log);
            var outcome = await runner.RunAsync(
                root, solutions, limit: null, cancellationToken, scratchDir, reuse: null).ConfigureAwait(false);
            log?.Invoke(outcome.Summary());
            return outcome;
        };

    internal static PackageRestoreRunner CreatePlanRestoreRunner(string? entryAssemblyPath, Action<string>? log)
    {
        const string setting = "SEXTANT_PACKAGE_SOURCE_CREDENTIALS_FILE";
        var value = SecretEnvironmentVariable.ReadFile(setting);
        if (value is null) return new PackageRestoreRunner(log: log);

        try
        {
            var credentials = PackageSourceCredential.ParseList(value);
            return new PackageRestoreRunner(log: log, sourceCredentials: credentials,
                credentialPluginPath: FeedCredentialPlugin.ResolvePath(entryAssemblyPath, setting));
        }
        catch (FormatException ex)
        {
            // ParseList identifies malformed entries by position only.
            throw new InvalidOperationException($"{setting} is invalid: {ex.Message}", ex);
        }
    }

    public static async Task<ContributionArtifact> CaptureAsync(
        ContributionCaptureRequest request,
        SextantConfiguration configuration,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(configuration);
        if (!File.Exists(request.SolutionPath))
            throw new FileNotFoundException($"solution not found: {request.SolutionPath}", request.SolutionPath);

        var scratchDir = Path.Combine(Path.GetTempPath(), $"sextant_capture_{Guid.NewGuid():N}");
        Directory.CreateDirectory(scratchDir);
        var payloadDbPath = Path.Combine(scratchDir, "payload.db");

        try
        {
            var context = new SnapshotContext
            {
                RepositoryRemoteUrl = request.RepositoryRemoteUrl,
                CommitSha = request.CommitSha,
                TreeSha = request.TreeSha,
                BranchName = request.BranchName ?? "main",
                IsDefaultBranch = request.IsDefaultBranch,
                // Stamp the producing node's capability so the payload snapshot records what it was built
                // under (the server verifies declared == built before assembling — criterion 4).
                CapabilityFingerprint = request.Capability.Fingerprint
            };

            string identityHash;
            using (var db = new IndexDatabase(payloadDbPath, IndexWriteOptions.FromConfiguration(configuration)))
            {
                db.RunMigrations();
                MultiSolutionLoadResult? load = null;
                if (request.Plan is { } plan)
                {
                    var root = request.CheckoutRoot!;
                    if (!SextantConfiguration.TryReadCheckoutSolutions(root, out var configured, out _))
                        throw new InvalidDataException("Invalid solution configuration.");
                    var selection = SolutionSelector.Select(root, configured);
                    // Name the first difference so a refused capture can be diagnosed on the worker. The repository is
                    // compared by identity: the CLI reports its normalized origin, the plan the URL the job was ensured with.
                    var configHash = IndexProfileDescriptor.FromConfiguration(configuration).ConfigurationHash;
                    var mismatch =
                        !selection.SolutionPaths.Select(p => Path.GetRelativePath(root, p).Replace('\\', '/')).SequenceEqual(plan.Solutions) ? "solutions"
                        : plan.Commit != request.CommitSha ? "commit"
                        : plan.Tree != request.TreeSha ? "tree"
                        : RemoteUrlIdentity.Normalize(plan.Repository) != RemoteUrlIdentity.Normalize(request.RepositoryRemoteUrl) ? "repository"
                        : plan.SextantVersion != ExternalPlan.BuildVersion ? $"sextant version ({ExternalPlan.BuildVersion})"
                        : !plan.MatchesProviders(root) ? "submodule pin or working tree"
                        : request.WorkingTreeDirty ? "dirty working tree"
                        : plan.SchemaVersion != IndexDatabase.SnapshotSchemaVersion ? "schema version"
                        : plan.AnalyzerVersion != IndexConfigurationHash.AnalyzerVersion ? "analyzer version"
                        : plan.ConfigHash != configHash ? $"profile ({configHash})"
                        : null;
                    if (mismatch is not null)
                        throw new InvalidDataException($"Checkout, version or profile differs from the capture plan: {mismatch}.");
                    var restore = await PlanPackageRestore(root, selection.SolutionPaths, scratchDir, log, cancellationToken).ConfigureAwait(false);
                    load = await MultiSolutionLoader.LoadAsync(selection.SolutionPaths, log, cancellationToken: cancellationToken,
                        scratchDirectory: scratchDir, platformPacks: PlatformPackOptions.ForJob(null, scratchDir, null, null),
                        enableAppleRestoreTargeting: true).ConfigureAwait(false);
                    var resolution = new CheckoutResolution { CheckoutDir = root, SelectedSolutions = selection.SolutionPaths,
                        Source = selection.Source, SkippedSolutions = selection.SkippedSolutions };
                    // Same restore-aware coverage as the service worker: a clean restore makes a platform
                    // reference-pack binding informational instead of a partial verdict.
                    var inventory = SnapshotCoverageBuilder.Inventory.Scan(root);
                    var built = SnapshotCoverageBuilder.Build(root, resolution, load, inventory,
                        platformRepairs: restore.PlatformRepairs, restore: restore);
                    var coverage = SnapshotCoverageBuilder.WithRestoreOutcome(built.Coverage, restore, built.Exclusions, built.Versions);
                    if (!load.Solution.Projects.Any(p => p.Documents.Any()))
                        throw new InvalidDataException("No project with source documents loaded.");
                    context = context with
                    {
                        CheckoutDir = root, Coverage = coverage,
                        ProviderCoverage = LocalIndexerSnapshotWorker.BuildProviderCoverage(
                            root, resolution, load, inventory, built, restore),
                        ProjectLoadIssues = restore.Projects.Count > 0 ? restore.ProjectLoadIssues() : null,
                        IncompleteProjects = load.DegradedProjects.Select(p => p.ProjectPath)
                            .Concat(load.SkippedProjects.Select(p => p.ProjectPath)).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    };
                }
                var solution = load?.Solution ?? await SolutionLoader.LoadSolutionAsync(request.SolutionPath, cancellationToken: cancellationToken).ConfigureAwait(false);
                using var workspace = load?.Solution.Workspace;
                var sources = load == null ? null : new SourceTextStore(Path.Combine(scratchDir, "sources"));
                var orchestrator = new IndexOrchestrator(
                    db, log, configuration.DocumentExtractor,
                    ExtractionParallelismOptions.FromConfiguration(configuration),
                    IndexProfileDescriptor.FromConfiguration(configuration)) { SourceTexts = sources };

                await orchestrator.IndexSolutionAsync(
                    solution, progress: null, metrics: null, cancellationToken: cancellationToken,
                    snapshotContext: context, solutionMembership: load?.Membership).ConfigureAwait(false);

                if (request.Plan is { } leased && !leased.MatchesProviders(request.CheckoutRoot!))
                    throw new InvalidDataException("A submodule changed during capture.");
                if (sources != null) PackSources(db.GetConnection(), sources);
                identityHash = ResolvePublishedIdentity(db.GetConnection(), context)
                    ?? throw new InvalidOperationException(
                        "indexing produced no complete snapshot for the requested commit; the checkout's " +
                        "committed state may differ from the declared commit.");
            }

            // The IndexDatabase is disposed (WAL checkpoint-truncated) before we open the payload afresh.
            // Canonicalize it first so wall-clock columns, producer-local paths, and SQLite page layout do
            // not leak machine/time identity into the payload bytes (issue #507).
            ContributionPayloadCanonicalizer.CanonicalizeFile(payloadDbPath, request.Plan == null ? null : request.CheckoutRoot);
            var manifest = BuildManifest(payloadDbPath, identityHash, request);
            var payloadBytes = await File.ReadAllBytesAsync(payloadDbPath, cancellationToken).ConfigureAwait(false);
            return ContributionArtifact.Create(manifest, payloadBytes);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(scratchDir);
        }
    }

    // A payload-only table keeps the service catalog and its schema identity unchanged.
    // Use the indexer's captured bytes, never paths supplied by an uploading worker.
    private static void PackSources(SqliteConnection db, SourceTextStore sources)
    {
        using var transaction = db.BeginTransaction();
        using var write = db.CreateCommand();
        write.Transaction = transaction;
        write.CommandText = "CREATE TABLE external_sources (hash BLOB PRIMARY KEY, content BLOB NOT NULL)";
        write.ExecuteNonQuery();
        write.CommandText = "INSERT INTO external_sources VALUES (@hash, @content)";
        var hash = write.Parameters.Add("@hash", SqliteType.Blob);
        var content = write.Parameters.Add("@content", SqliteType.Blob);
        using var read = db.CreateCommand();
        read.Transaction = transaction;
        read.CommandText = "SELECT content_hash FROM file_versions GROUP BY content_hash ORDER BY content_hash;";
        using (var reader = read.ExecuteReader())
            while (reader.Read())
            {
                var key = (byte[])reader[0];
                if (sources.TryGet(key) is not { } bytes) continue;
                hash.Value = key;
                content.Value = bytes;
                write.ExecuteNonQuery();
            }
        transaction.Commit();
    }

    private static ContributionManifest BuildManifest(
        string payloadDbPath, string identityHash, ContributionCaptureRequest request)
    {
        using var conn = OpenReadOnly(payloadDbPath);
        var provenance = request.Provenance with { WorkingTreeDirty = request.WorkingTreeDirty,
            CliVersion = request.Plan?.SextantVersion ?? request.Provenance.CliVersion };
        var main = ContributionManifestBuilder.Build(conn, identityHash, provenance, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (request.Plan == null) return main;
        var providers = ContributionManifestBuilder.Providers(conn, main);
        return providers.Length == 0 ? main : main with
        {
            Version = "3", ProviderRuntime = ToolchainRuntime.Current, ProviderCapability = request.Capability,
            PayloadSections = providers.Select(ContributionManifestBuilder.ProviderSection).ToArray()
        };
    }

    // Resolves the identity hash the orchestrator published under. It is the capability-ful snapshot the
    // context targeted; a completed snapshot carrying that exact capability + commit is the produced one.
    private static string? ResolvePublishedIdentity(SqliteConnection conn, SnapshotContext context)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.identity_hash
            FROM snapshots s
            JOIN commits c ON c.id = s.commit_id
            WHERE s.status = 'complete' AND s.is_provider = 0 AND c.commit_sha = @commit
            ORDER BY s.id DESC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("@commit", context.CommitSha);
        return cmd.ExecuteScalar() as string;
    }

    private static SqliteConnection OpenReadOnly(string path)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        conn.Open();
        return conn;
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // Best-effort scratch cleanup; a leftover temp dir is harmless.
        }
    }
}

using Microsoft.Data.Sqlite;
using Sextant.Core;
using Sextant.Core.Platform;
using Sextant.Store;

namespace Sextant.Service.Contributions;

// Validate payload ids and edges before staging. Target identities come from the service
// plan and local policy, just as in IndexOrchestrator.StageProviderSnapshot.
internal sealed record ExternalProviderInput(ExternalProvider Pin, SnapshotRow Source, SnapshotCoverage Coverage, IReadOnlyList<long> Projects)
{
    internal static List<ExternalProviderInput> Validate(SqliteConnection payload, ContributionManifest main,
        long source, ExternalPlan plan, ContributionValidator validator, string? token)
    {
        var snapshots = new SnapshotStore(payload);
        var parent = snapshots.GetById(source)!;
        var providers = ContributionManifestBuilder.Providers(payload, main);
        if (parent.IsProvider || providers.Length != plan.Providers.Length ||
            (main.Version == "3") != (providers.Length > 0))
            throw new InvalidDataException("provider set or artifact version differs from the plan");
        var inputs = new List<ExternalProviderInput>();
        if (providers.Length == 0) return inputs;
        if (!main.PayloadSections.SequenceEqual(providers.Select(ContributionManifestBuilder.ProviderSection)))
            throw new InvalidDataException("provider manifest sections differ from the payload");

        var remaining = plan.Providers.ToDictionary(p => (p.Repository, p.Commit));
        foreach (var provider in providers)
        {
            if (!remaining.Remove((provider.RepositoryRemoteUrl, provider.CommitSha), out var pin))
                throw new InvalidDataException("unexpected provider repository or commit");
            var row = snapshots.GetByIdentityHash(provider.PayloadSnapshotIdentityHash)!;
            var expected = new SnapshotIdentity
            {
                RepositoryRemoteUrl = pin.Repository, CommitSha = pin.Commit,
                SchemaVersion = plan.SchemaVersion, AnalyzerVersion = plan.AnalyzerVersion,
                ConfigHash = plan.ConfigHash, ToolchainFingerprint = main.ToolchainFingerprint,
                CapabilityFingerprint = main.CapabilityFingerprint
            };
            if (!row.IsProvider || row.RunId != parent.RunId || row.IsOverlay || row.WorkingTreeDelta != null ||
                row.TreeSha != null || row.IdentityHash != expected.Hash || row.ConfigHash != plan.ConfigHash ||
                row.CapabilityFingerprint != parent.CapabilityFingerprint || row.ToolchainFingerprint != parent.ToolchainFingerprint ||
                new SnapshotCoverageStore(payload).Get(row.Id) is not { } coverage)
                throw new InvalidDataException("provider snapshot identity, run or coverage mismatch");
            var result = validator.ValidateSnapshot(provider, payload, token);
            if (!result.Ok) throw new InvalidDataException($"provider validation failed ({result.Code})");
            var observed = provider.Projects.Select(p => new CoveredProject(p.RepoRelativePath, p.TargetFramework)).ToHashSet();
            var required = pin.Projects.ToHashSet();
            var ambiguous = pin.AmbiguousProjects.ToHashSet(StringComparer.Ordinal);
            if (observed.Count == 0 || observed.Count != provider.Projects.Count || !observed.IsSupersetOf(required) ||
                !ambiguous.SetEquals(observed.Except(required).Select(p => p.Path)))
                throw new InvalidDataException("provider project versions differ from the plan");
            inputs.Add(new(pin, row, coverage, snapshots.GetSnapshotProjectIds(row.Id)));
        }
        ValidateEdges(payload, source, inputs, plan);
        return inputs;
    }

    private static void ValidateEdges(SqliteConnection payload, long source, List<ExternalProviderInput> providers,
        ExternalPlan plan)
    {
        var snapshots = new SnapshotStore(payload);
        var projects = new ProjectStore(payload);
        var parent = snapshots.GetSnapshotProjectIds(source).ToHashSet();
        var owners = providers.SelectMany(p => p.Projects
            .Select(id => (id, provider: p))).ToDictionary(x => x.id, x => x.provider);
        if (parent.Overlaps(owners.Keys)) throw new InvalidDataException("provider project also mapped to parent");
        var edges = new SnapshotDependencyStore(payload).GetByConsumerSnapshot(source)
            .ToDictionary(e => (e.ConsumerProjectId, e.ProviderProjectId));
        // DependencyExtractor can only emit edges from loaded consumers. AcceptsProjects
        // separately requires evidence for each absent literal project/TFM. If even one
        // version survives, its unconditional path-level references are still required.
        var consumers = parent.ToDictionary(id => id, id => projects.GetById(id)!.Value.project.RepoRelativePath);
        var loaded = consumers.Values.ToHashSet(StringComparer.Ordinal);
        var required = plan.ProviderReferences.Where(r => loaded.Contains(r.Consumer)).ToHashSet();
        string ProjectPath(long id)
        {
            var path = projects.GetById(id)?.project.RepoRelativePath ?? $"project #{id}";
            return owners.TryGetValue(id, out var provider) ? provider.Pin.Path + "/" + path : path;
        }

        var dependencies = new ProjectDependencyStore(payload);
        foreach (var consumer in parent.Concat(owners.Keys))
        foreach (var dependency in dependencies.GetByConsumer(consumer))
        {
            if (owners.TryGetValue(consumer, out var from))
            {
                // A shared provider cannot safely acquire dependencies on a particular
                // parent or on a sibling whose pin a different parent can change.
                if (owners.GetValueOrDefault(dependency.DependencyProjectId) != from ||
                    dependency.ReferenceKind != "submodule_ref" || dependency.SubmodulePinnedCommit != from.Pin.Commit)
                    throw new InvalidDataException("provider dependency leaves its pinned subtree");
                continue;
            }
            var target = dependency.DependencyProjectId;
            if (!owners.TryGetValue(target, out var owner))
            {
                if (!parent.Contains(target) || dependency.ReferenceKind == "submodule_ref")
                    throw new InvalidDataException("unmapped provider dependency");
                continue;
            }
            if (!edges.Remove((consumer, target), out var edge) || edge.SubmoduleDirty ||
                edge.ProviderSnapshotId != owner.Source.Id || edge.ProviderRepositoryId != owner.Source.RepositoryId ||
                edge.ProviderCommitSha != owner.Pin.Commit || edge.ReferenceKind != "submodule_ref" ||
                dependency.ReferenceKind != edge.ReferenceKind || dependency.SubmodulePinnedCommit != owner.Pin.Commit)
                throw new InvalidDataException("missing or inconsistent provider edge");
            required.Remove((consumers[consumer], ProjectPath(target)));
        }
        if (edges.Count != 0 || required.Count != 0)
        {
            static string Sample(IEnumerable<(string Consumer, string Provider)> pairs) =>
                string.Join(", ", pairs.Take(5).Select(p => $"{p.Consumer} -> {p.Provider}"));
            var unmatched = edges.Keys.Select(e => (ProjectPath(e.ConsumerProjectId), ProjectPath(e.ProviderProjectId)));
            throw new InvalidDataException("provider references differ from the planned graph " +
                $"(planned references missing from payload: {required.Count} [{Sample(required)}], " +
                $"snapshot edges without project dependencies: {edges.Count} [{Sample(unmatched)}])");
        }
    }

    // Validate already established that every provider shares the parent's run and fingerprints.
    internal string? CompatibilityError(ContributionManifest manifest, SnapshotIdentity service)
    {
        // Only log bounded, single-line runtime values and fingerprints from the upload.
        static string Display(string? value) => value is { Length: > 0 and <= 128 } &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or '-' or '+') ? value : "<invalid>";
        static string Mismatch(string component, string? worker, string expected) =>
            $"new provider {component} differs (worker={Display(worker)}, service={Display(expected)})";

        var fingerprint = Source.ToolchainFingerprint;
        if (manifest.ProviderRuntime is not { } worker)
        {
            // Older captures have no way to distinguish an OS build change from a runtime change.
            if (fingerprint != service.ToolchainFingerprint)
                return Mismatch("toolchain fingerprint (no runtime metadata)", fingerprint, service.ToolchainFingerprint);
        }
        else
        {
            var local = ToolchainRuntime.Current;
            if (worker.OsFamily != local.OsFamily)
                return Mismatch("toolchain OS family", worker.OsFamily, local.OsFamily);
            // The host architecture is not compared: parents captured on another architecture are
            // already published under the service's identity, and source indexing does not depend on it.
            if (worker.FrameworkDescription != local.FrameworkDescription)
                return Mismatch("toolchain framework", worker.FrameworkDescription, local.FrameworkDescription);
            if (string.IsNullOrWhiteSpace(worker.OsDescription) || worker.Fingerprint() != fingerprint ||
                manifest.ToolchainFingerprint != fingerprint)
                return "new provider toolchain metadata does not match the payload fingerprint";
            if (local.OsFamily == "unknown" && fingerprint != service.ToolchainFingerprint)
                return Mismatch("toolchain fingerprint (unknown OS)", fingerprint, service.ToolchainFingerprint);
        }

        var advertised = manifest.ProviderCapability;
        if (advertised != null && (advertised.Fingerprint != Source.CapabilityFingerprint ||
            manifest.CapabilityFingerprint != Source.CapabilityFingerprint))
            return "new provider capability metadata does not match the payload fingerprint";

        if (service.CapabilityFingerprint is not { } expected || Source.CapabilityFingerprint == expected)
            return null;

        // Only relax an architecture difference when we can reconstruct both full identities.
        // Older captures and non-default service fingerprints have no comparable inputs.
        var localCapability = WorkerCapability.LocalDefault;
        if (advertised == null || localCapability.Fingerprint != expected)
            return Mismatch("capability fingerprint", Source.CapabilityFingerprint, expected);
        if ((advertised with { Architecture = localCapability.Architecture }).Fingerprint == expected)
            return null;

        return Mismatch($"capability fingerprint ({DifferingComponent(advertised, localCapability)})",
            Source.CapabilityFingerprint, expected);
    }

    private static string DifferingComponent(WorkerCapability worker, WorkerCapability service)
    {
        if (worker.OperatingSystem != service.OperatingSystem) return "OS";
        if (!worker.SdkFeatureBands.SequenceEqual(service.SdkFeatureBands)) return "SDK feature bands";
        if (!worker.InstalledWorkloads.SequenceEqual(service.InstalledWorkloads)) return "workloads";
        if (!worker.ReferencePacks.SequenceEqual(service.ReferencePacks)) return "reference packs";
        if (!worker.TargetPlatforms.SequenceEqual(service.TargetPlatforms)) return "target platforms";
        if (!worker.CustomToolLabels.SequenceEqual(service.CustomToolLabels)) return "custom tool labels";
        return "other capability inputs";
    }

    internal ProviderTarget Stage(SqliteConnection catalog, SnapshotStore snapshots, SnapshotIdentity identity,
        long run, long now, long? lendingRun)
    {
        var repo = snapshots.EnsureProviderRepository(Pin.Repository, now);
        var commit = snapshots.EnsureCommit(repo, Pin.Commit, null, now);
        var provider = identity with { RepositoryRemoteUrl = Pin.Repository, CommitSha = Pin.Commit, TreeSha = null };
        var (id, existed, status) = snapshots.BeginPending(provider, repo, commit, run, now, isProvider: true);
        if (!existed) return new(this, id, repo, Reused: false);
        if (snapshots.GetById(id) is not { IsProvider: true } row)
            throw new InvalidDataException("provider identity belongs to a non-provider snapshot");
        if (status is SnapshotStatus.Complete or SnapshotStatus.Superseded)
            return new(this, id, repo, Reused: true);

        // The only concurrent local run is the one lending the writer. A failed run can
        // leave even its ledger entry in staging if best-effort abandonment failed.
        if (lendingRun != null && row.RunId == lendingRun)
            throw new InvalidDataException("provider is being built by an in-flight local production");

        snapshots.RestageForRun(id, run);
        new SnapshotCoverageStore(catalog).Delete(id);
        DiscardUnpublishedProjects(catalog, id);
        return new(this, id, repo, Reused: false);
    }

    private static void DiscardUnpublishedProjects(SqliteConnection catalog, long snapshot)
    {
        // Local batches may have committed files and symbols that would collide with
        // the import. An interrupted provider growth can also have older projects still
        // used by published parents. Preserve those and their dependencies intact.
        using var cmd = catalog.CreateCommand();
        cmd.CommandText = """
            WITH RECURSIVE pinned(id) AS (
                SELECT d.provider_project_id FROM snapshot_dependencies d
                JOIN snapshots s ON s.id = d.consumer_snapshot_id
                WHERE d.provider_snapshot_id = @snapshot AND s.status IN ('complete', 'superseded')
                UNION
                SELECT d.dependency_project_id FROM project_dependencies d JOIN pinned p ON p.id = d.consumer_project_id
            )
            DELETE FROM projects WHERE snapshot_id = @snapshot AND id NOT IN (SELECT id FROM pinned)
                AND NOT EXISTS (SELECT 1 FROM snapshot_projects sp
                                WHERE sp.project_id = projects.id AND sp.snapshot_id <> @snapshot);
            """;
        cmd.Parameters.AddWithValue("@snapshot", snapshot);
        cmd.ExecuteNonQuery();
    }
}

internal sealed record ProviderTarget(ExternalProviderInput Input, long Snapshot, long Repository, bool Reused);

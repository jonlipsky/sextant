using Microsoft.CodeAnalysis;
using Microsoft.Data.Sqlite;
using Sextant.Core;
using Sextant.Store;

namespace Sextant.Indexer;

internal sealed class ProjectReuse(SqliteConnection connection, Dictionary<ProjectId, string> inputs,
    IReadOnlyDictionary<ProjectId, ProjectInputs.Failure>? failures, string? root)
{
    private readonly Dictionary<string, (long Id, IndexOrchestrator.BindingCounter Counts)> _parent = new();
    private long? _source;
    public string? RootSummary { get; private set; }
    // A key-only cross-project fallback has no proven dependency path to its target.
    public HashSet<long> UnverifiedBindings { get; } = [];
    public HashSet<long> Reused { get; } = [];

    private readonly HashSet<long> _reusedProviders = [];
    private readonly Dictionary<long, BindingHealth?> _providerHealth = [];
    private readonly HashSet<long> _degradedProviders = [];
    public int ReusedCount => Reused.Count + _reusedProviders.Count;

    public void RegisterProvider(long id, long snapshot, ProjectIdentity identity)
    {
        _reusedProviders.Add(id);
        // Deduplicated providers have no fresh binding counters in this run.
        if (!_providerHealth.TryGetValue(snapshot, out var health))
            _providerHealth[snapshot] = health = new SnapshotCoverageStore(connection).Get(snapshot)?.Binding;
        if (health?.Projects.Any(p => p.Degraded && p.Project == identity.RepoRelativePath
                && p.TargetFramework == identity.TargetFramework) == true)
            _degradedProviders.Add(id);
    }

    // A provider can be rebuilt at the same pin. Bind consumers to the actual registered
    // versions in dependency order so no shared occurrence points into a retired generation.
    public void BindDependencies(Project project, Dictionary<ProjectId, long> ids)
    {
        if (!inputs.TryGetValue(project.Id, out var hash) || !project.ProjectReferences.Any()) return;
        var versions = project.ProjectReferences.Select(r => ids[r.ProjectId]);
        inputs[project.Id] = hash + ":" + string.Join(",", versions);
    }

    public void SelectParent(SnapshotStore store, long repository, SnapshotContext context, string configuration)
    {
        if (inputs.Count == 0 || store.GetBranch(repository, context.BranchName)?.SnapshotId is not long id
            || store.GetById(id) is not { Status: SnapshotStatus.Complete, IsOverlay: false, WorkingTreeDelta: null } row
            || row.RepositoryId != repository || row.SchemaVersion != IndexDatabase.SnapshotSchemaVersion
            || row.ConfigHash != configuration || row.AnalyzerVersion != IndexConfigurationHash.AnalyzerVersion
            || row.ToolchainFingerprint != ToolchainFingerprint.Current || row.CapabilityFingerprint != context.CapabilityFingerprint)
            return;
        _source = id;
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT fingerprint, project_id, names_examined, unbound_names, unbound_invocations, candidate_occurrences
            FROM snapshot_project_inputs WHERE snapshot_id = @id;
            """;
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            _parent[reader.GetString(0)] = (reader.GetInt64(1), new IndexOrchestrator.BindingCounter
            {
                NamesExamined = reader.GetInt64(2), UnboundNames = reader.GetInt64(3),
                UnboundInvocations = reader.GetInt64(4), CandidateOccurrences = reader.GetInt64(5)
            });
    }

    public long? Match(ProjectId id, Dictionary<long, IndexOrchestrator.BindingCounter> counts)
    {
        if (!inputs.TryGetValue(id, out var hash) || !_parent.TryGetValue(hash, out var match)) return null;
        counts[match.Id] = match.Counts;
        Reused.Add(match.Id);
        return match.Id;
    }

    // Only publish a reusable fingerprint when every referenced version was also eligible. Otherwise
    // a healthy consumer could retain symbol ids belonging to a degraded dependency we must replace.
    public string Publish(long snapshot, Solution solution, Dictionary<ProjectId, long> ids,
        Dictionary<long, IndexOrchestrator.BindingCounter> counts, HashSet<ProjectId> skipped, HashSet<long> incomplete,
        HashSet<long>? providers = null, Dictionary<long, IndexOrchestrator.BindingCounter>? providerCounts = null)
    {
        var excluded = new Dictionary<string, int>();
        void Count(string reason) => excluded[reason] = excluded.GetValueOrDefault(reason) + 1;
        var roots = new Dictionary<ProjectId, string>();
        var dependencies = new HashSet<ProjectId>();
        var graph = solution.GetProjectDependencyGraph();
        var eligible = new HashSet<ProjectId>();
        foreach (var id in graph.GetTopologicallySortedProjects())
        {
            void Exclude(string reason, string? detail = null)
            {
                Count(reason);
                var failure = failures?.GetValueOrDefault(id);
                if (reason == "missing_input") Count($"missing_input.{failure?.Reason ?? "unknown"}");
                if (failure != null && failure.Reason != "dependency" && failure.Reason != reason)
                    detail = detail == null ? failure.ToString() : $"{detail}:{failure}";
                roots[id] = detail == null ? reason : $"{reason}:{detail}";
            }

            if (skipped.Contains(id)) { Exclude("skipped"); continue; }
            if (!ids.TryGetValue(id, out var pid)) { Exclude("unregistered"); continue; }
            if (incomplete.Contains(pid)) { Exclude("incomplete"); continue; }
            if (UnverifiedBindings.Contains(pid)) { Exclude("unverified_binding"); continue; }
            if (_degradedProviders.Contains(pid)) { Exclude("degraded"); continue; }
            var provider = providers?.Contains(pid) == true;
            var counter = (provider ? providerCounts : counts)?.GetValueOrDefault(pid) ?? new IndexOrchestrator.BindingCounter();
            if (BindingHealthBuilder.IsDegraded(counter.NamesExamined, counter.UnboundNames))
            {
                Exclude("degraded", $"unbound={counter.UnboundNames}/{counter.NamesExamined}");
                continue;
            }
            if (solution.GetProject(id)!.AllProjectReferences.Any(r => !eligible.Contains(r.ProjectId)))
            {
                Count("dependency");
                dependencies.Add(id);
                continue;
            }
            if (!inputs.TryGetValue(id, out var hash)) { Exclude("missing_input"); continue; }
            eligible.Add(id);
            // Provider rows belong exclusively to their provider snapshot. Their input hashes
            // flow into consumers, but the branch has no snapshot_projects mapping for them.
            if (provider) continue;
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO snapshot_project_inputs
                    (snapshot_id, project_id, fingerprint, reused_from_snapshot_id,
                     names_examined, unbound_names, unbound_invocations, candidate_occurrences)
                VALUES (@snapshot, @project, @hash, @source, @names, @unbound, @calls, @candidates);
                """;
            cmd.Parameters.AddWithValue("@snapshot", snapshot);
            cmd.Parameters.AddWithValue("@project", pid);
            cmd.Parameters.AddWithValue("@hash", hash);
            cmd.Parameters.AddWithValue("@source", Reused.Contains(pid) ? _source!.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("@names", counter.NamesExamined);
            cmd.Parameters.AddWithValue("@unbound", counter.UnboundNames);
            cmd.Parameters.AddWithValue("@calls", counter.UnboundInvocations);
            cmd.Parameters.AddWithValue("@candidates", counter.CandidateOccurrences);
            cmd.ExecuteNonQuery();
        }
        const int limit = 40;
        string Describe(KeyValuePair<ProjectId, string> entry)
        {
            var project = solution.GetProject(entry.Key)!;
            var path = project.FilePath is { } file && root != null
                ? Path.GetRelativePath(root, file).Replace('\\', '/') : project.FilePath ?? project.Name;
            var tfm = ProjectIdentityFactory.ResolveEvaluatedTargetFramework(project);
            // Count each consumer once per root, even when several paths lead to it.
            var blocked = graph.GetProjectsThatTransitivelyDependOnThisProject(entry.Key).Count(dependencies.Contains);
            var reason = entry.Value.Length > 256 ? entry.Value[..253] + "..." : entry.Value;
            return $"{path}({tfm})={reason} blocked={blocked}".ReplaceLineEndings(" ");
        }
        RootSummary = roots.Count == 0 ? null : "exclusion_roots=" +
            string.Join(", ", roots.Take(limit).Select(Describe)) +
            (roots.Count > limit ? $" +{roots.Count - limit} more" : "");
        return $"projects_eligible={eligible.Count} " +
            string.Join(" ", excluded.Select(pair => $"excluded_{pair.Key}={pair.Value}"));
    }
}

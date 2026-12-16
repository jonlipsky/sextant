using Microsoft.CodeAnalysis;
using Microsoft.Data.Sqlite;
using Sextant.Core;
using Sextant.Store;

namespace Sextant.Indexer;

internal sealed class ProjectReuse(SqliteConnection connection, Dictionary<ProjectId, string> inputs)
{
    private readonly Dictionary<string, (long Id, IndexOrchestrator.BindingCounter Counts)> _parent = new();
    private long? _source;
    // A key-only cross-project fallback has no proven dependency path to its target.
    public HashSet<long> UnverifiedBindings { get; } = [];
    public HashSet<long> Reused { get; } = [];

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
        Dictionary<long, IndexOrchestrator.BindingCounter> counts, HashSet<ProjectId> skipped, HashSet<long> incomplete)
    {
        var excluded = new Dictionary<string, int>();
        void Exclude(string reason) => excluded[reason] = excluded.GetValueOrDefault(reason) + 1;
        var eligible = new HashSet<ProjectId>();
        foreach (var id in solution.GetProjectDependencyGraph().GetTopologicallySortedProjects())
        {
            if (skipped.Contains(id)) { Exclude("skipped"); continue; }
            if (!ids.TryGetValue(id, out var pid)) { Exclude("unregistered"); continue; }
            if (incomplete.Contains(pid)) { Exclude("incomplete"); continue; }
            if (UnverifiedBindings.Contains(pid)) { Exclude("unverified_binding"); continue; }
            var counter = counts.GetValueOrDefault(pid) ?? new IndexOrchestrator.BindingCounter();
            if (BindingHealthBuilder.IsDegraded(counter.NamesExamined, counter.UnboundNames))
            {
                Exclude("degraded");
                continue;
            }
            if (solution.GetProject(id)!.AllProjectReferences.Any(r => !eligible.Contains(r.ProjectId)))
            {
                Exclude("dependency");
                continue;
            }
            if (!inputs.TryGetValue(id, out var hash)) { Exclude("missing_input"); continue; }
            eligible.Add(id);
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
        return $"projects_eligible={eligible.Count} " +
            string.Join(" ", excluded.Select(pair => $"excluded_{pair.Key}={pair.Value}"));
    }
}

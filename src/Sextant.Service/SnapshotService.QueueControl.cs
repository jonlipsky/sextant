using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sextant.Store;

namespace Sextant.Service;

public sealed partial class SnapshotService
{
    public QueueListResult ListQueue(string? repository, string? branch, int offset = 0, int limit = 100)
    {
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, 1000);
        var repositoryFilter = string.IsNullOrWhiteSpace(repository)
            ? null
            : Sextant.Core.RemoteUrlIdentity.Normalize(repository);
        var entries = new List<QueueListEntry>();

        ReadCatalog(conn =>
        {
            var repositories = new Dictionary<long, string>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id, remote_url FROM repositories;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    repositories[reader.GetInt64(0)] = reader.GetString(1);
            }

            foreach (var intent in new BranchIntentStore(conn).ListUnsettled())
            {
                if (!repositories.TryGetValue(intent.RepositoryId, out var url))
                    continue;
                var repo = Sextant.Core.RemoteUrlIdentity.Normalize(url);
                if (repositoryFilter is not null && !string.Equals(repo, repositoryFilter, StringComparison.Ordinal))
                    continue;
                if (!string.IsNullOrWhiteSpace(branch) && !string.Equals(intent.Branch, branch, StringComparison.Ordinal))
                    continue;

                string? commit = null;
                string? branchUpdate = null;
                if (intent.PayloadJson is not null)
                {
                    try
                    {
                        var request = JsonSerializer.Deserialize<EnsureSnapshotRequest>(intent.PayloadJson, ServiceJson.Options);
                        commit = request?.CommitSha;
                        branchUpdate = request?.BranchUpdate;
                    }
                    catch (JsonException) { }
                }
                entries.Add(new QueueListEntry
                {
                    Repository = repo,
                    Branch = intent.Branch,
                    Kind = intent.Kind,
                    Commit = commit,
                    AdmissionId = intent.AdmissionId,
                    JobId = null,
                    State = intent.State,
                    AdmittedAt = intent.AdmittedAt,
                    BranchUpdate = branchUpdate,
                    Lane = intent.Kind == "ensure" ? (intent.Branch == "main" ? "expedited" : "normal") : null,
                    Attempts = intent.Attempts,
                    LastError = intent.LastError
                });
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT seq, identity_hash, request_json, admitted_at FROM queued_ensures ORDER BY seq;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var seq = reader.GetInt64(0);
                    var hash = reader.GetString(1);
                    EnsureSnapshotRequest? request = null;
                    try { request = JsonSerializer.Deserialize<EnsureSnapshotRequest>(reader.GetString(2), ServiceJson.Options); }
                    catch (JsonException) { }
                    if (request is null)
                        continue;
                    var repo = Sextant.Core.RemoteUrlIdentity.Normalize(request.RepositoryRemoteUrl);
                    var branchName = request.BranchName ?? "main";
                    if (repositoryFilter is not null && !string.Equals(repo, repositoryFilter, StringComparison.Ordinal))
                        continue;
                    if (!string.IsNullOrWhiteSpace(branch) && !string.Equals(branchName, branch, StringComparison.Ordinal))
                        continue;
                    var intent = new BranchIntentStore(conn).GetByQueuedEnsureId(seq);
                    entries.Add(new QueueListEntry
                    {
                        Repository = repo,
                        Branch = branchName,
                        Kind = "ensure",
                        Commit = request.CommitSha,
                        AdmissionId = intent?.AdmissionId,
                        JobId = new SnapshotJobStore(conn).GetJobByIdentity(hash)?.Id,
                        State = "queued",
                        AdmittedAt = reader.GetInt64(3),
                        BranchUpdate = request.BranchUpdate,
                        Lane = request.SuppressesBranchUpdate ? "normal" : (branchName == "main" ? "expedited" : "normal"),
                        Attempts = 0,
                        LastError = null
                    });
                }
            }

            foreach (var job in ListUnfinishedSnapshotJobs(conn))
            {
                var repo = Sextant.Core.RemoteUrlIdentity.Normalize(job.RepositoryUrl);
                var branchName = job.BranchName ?? "main";
                if (repositoryFilter is not null && !string.Equals(repo, repositoryFilter, StringComparison.Ordinal))
                    continue;
                if (!string.IsNullOrWhiteSpace(branch) && !string.Equals(branchName, branch, StringComparison.Ordinal))
                    continue;
                entries.Add(new QueueListEntry
                {
                    Repository = repo,
                    Branch = branchName,
                    Kind = "job",
                    Commit = job.CommitSha,
                    AdmissionId = null,
                    JobId = job.Id,
                    State = job.Status,
                    AdmittedAt = job.CreatedAt,
                    BranchUpdate = null,
                    Lane = branchName == "main" ? "expedited" : "normal",
                    Attempts = job.Attempts,
                    LastError = job.LastError
                });
            }
            return true;
        });

        entries = entries
            .DistinctBy(e => $"{e.Kind}\0{e.AdmissionId}\0{e.JobId}\0{e.Repository}\0{e.Branch}")
            .OrderBy(e => e.AdmittedAt).ThenBy(e => e.JobId ?? 0).ToList();
        var total = entries.Count;
        var paged = entries.Skip(offset).Take(limit).ToList();
        var byRepository = paged.GroupBy(e => e.Repository, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (long)g.Count(), StringComparer.Ordinal);
        var byKind = paged.GroupBy(e => e.Kind, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (long)g.Count(), StringComparer.Ordinal);
        return new QueueListResult
        {
            Entries = paged,
            Summary = new QueueSummary { ByRepository = byRepository, ByKind = byKind },
            Total = total,
            Offset = offset,
            Limit = limit
        };
    }

    private static IReadOnlyList<SnapshotJobRow> ListUnfinishedSnapshotJobs(SqliteConnection conn)
    {
        var result = new List<SnapshotJobRow>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, identity_hash, repository_url, commit_sha, branch_name, status, snapshot_id, owner_token,
                   attempts, created_at, updated_at, started_at, completed_at, last_error, replaced_by_admission_id
            FROM snapshot_jobs
            WHERE status IN ('queued', 'running')
            ORDER BY id;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new SnapshotJobRow
            {
                Id = reader.GetInt64(0),
                IdentityHash = reader.GetString(1),
                RepositoryUrl = reader.GetString(2),
                CommitSha = reader.GetString(3),
                BranchName = reader.IsDBNull(4) ? null : reader.GetString(4),
                Status = reader.GetString(5),
                SnapshotId = reader.IsDBNull(6) ? null : reader.GetInt64(6),
                OwnerToken = reader.IsDBNull(7) ? null : reader.GetString(7),
                Attempts = reader.GetInt64(8) > int.MaxValue ? int.MaxValue : checked((int)reader.GetInt64(8)),
                CreatedAt = reader.GetInt64(9),
                UpdatedAt = reader.GetInt64(10),
                StartedAt = reader.IsDBNull(11) ? null : reader.GetInt64(11),
                CompletedAt = reader.IsDBNull(12) ? null : reader.GetInt64(12),
                LastError = reader.IsDBNull(13) ? null : reader.GetString(13),
                ReplacedByAdmissionId = reader.IsDBNull(14) ? null : reader.GetString(14)
            });
        }
        return result;
    }

    public async Task<QueueCancellationResult> CancelQueuedWorkAsync(
        QueueCancelRequest request, AuditCaller principal = default, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.Repository);
        Task turn;
        lock (_inFlightLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ThrowIfStopping();
            turn = TakeWriteTurnLocked(out _);
        }
        await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        QueueCancellationResult result;
        try
        {
            using var owner = EnterWriterTurn(turn);
            EnsureLeaseHeld();
            BeginRaw("cancel-queued-work");
            try
            {
                result = CancelQueuedWorkLocked(request, principal);
                ExecRaw("COMMIT;");
            }
            catch
            {
                ExecRaw("ROLLBACK;");
                throw;
            }
        }
        finally
        {
            _writeGate.Release();
        }
        return result;
    }

    private QueueCancellationResult CancelQueuedWorkLocked(QueueCancelRequest request, AuditCaller principal)
    {
        var repositoryKey = Sextant.Core.RemoteUrlIdentity.Normalize(request.Repository);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        var cancelled = new List<string>();
        var skipped = new List<QueueCancelSkip>();
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var intents = new BranchIntentStore(_conn);
        var jobs = new SnapshotJobStore(_conn);
        var refreshes = new PendingRefreshStore(_conn);

        bool MatchesRepositoryUrl(string url) =>
            string.Equals(Sextant.Core.RemoteUrlIdentity.Normalize(url), repositoryKey, StringComparison.Ordinal);

        foreach (var intent in intents.ListUnsettled().Where(i =>
                     MatchesRepositoryUrl(GetRepositoryUrl(i.RepositoryId)) &&
                     (string.IsNullOrWhiteSpace(request.Branch) ||
                      string.Equals(i.Branch, request.Branch, StringComparison.Ordinal)) &&
                     (string.IsNullOrWhiteSpace(request.AdmissionId) ||
                      string.Equals(i.AdmissionId, request.AdmissionId, StringComparison.Ordinal)) &&
                     (!request.JobId.HasValue || (i.QueuedEnsureId is long seq &&
                      jobs.GetJobByIdentity(ReadQueuedIdentityHash(seq) ?? "")?.Id == request.JobId))))
        {
            if (intent.Kind is "ensure" or "refresh")
            {
                if (intent.QueuedEnsureId is not null)
                    DeleteQueuedEnsureRow(intent.QueuedEnsureId.Value);
                if (intent.AdmissionId is not null)
                    refreshes.DeleteUnclaimed(intent.AdmissionId);
                if (intents.Settle(intent.Id, "cancelled", now))
                {
                    counts["ensure"] = counts.GetValueOrDefault("ensure") + 1;
                    cancelled.Add($"intent:{intent.Id}");
                }
            }
            else
            {
                if (intents.Settle(intent.Id, "cancelled", now))
                {
                    counts["retire"] = counts.GetValueOrDefault("retire") + 1;
                    cancelled.Add($"intent:{intent.Id}");
                }
            }
        }

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT seq, identity_hash, request_json, admitted_at FROM queued_ensures ORDER BY seq;";
            var rows = new List<(long Seq, string Hash, EnsureSnapshotRequest Request)>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    EnsureSnapshotRequest? requestRow = null;
                    try { requestRow = JsonSerializer.Deserialize<EnsureSnapshotRequest>(reader.GetString(2), ServiceJson.Options); }
                    catch (JsonException) { }
                    if (requestRow is not null)
                        rows.Add((reader.GetInt64(0), reader.GetString(1), requestRow));
                }
            }
            foreach (var row in rows)
            {
                var matchesRepo = MatchesRepositoryUrl(row.Request.RepositoryRemoteUrl);
                var matchesBranch = string.IsNullOrWhiteSpace(request.Branch)
                    || string.Equals(row.Request.BranchName ?? "main", request.Branch, StringComparison.Ordinal);
                var intent = intents.GetByQueuedEnsureId(row.Seq);
                var matchesAdmission = string.IsNullOrWhiteSpace(request.AdmissionId)
                    || string.Equals(intent?.AdmissionId, request.AdmissionId, StringComparison.Ordinal);
                var job = jobs.GetJobByIdentity(row.Hash);
                var matchesJob = !request.JobId.HasValue || job?.Id == request.JobId;
                if (!matchesRepo || !matchesBranch || !matchesAdmission || !matchesJob)
                    continue;

                DeleteQueuedEnsureRow(row.Seq);
                if (intent is not null)
                    intents.Settle(intent.Id, "cancelled", now);
                if (intent?.AdmissionId is not null)
                    refreshes.DeleteUnclaimed(intent.AdmissionId);
                if (job is not null && job.Status == SnapshotJobStatus.Queued)
                    jobs.SettleQueued(job.Id, SnapshotJobStatus.Cancelled, "cancelled by queue control");
                counts["ensure"] = counts.GetValueOrDefault("ensure") + 1;
                cancelled.Add($"ensure:{row.Seq}");
            }
        }

        foreach (var job in ListUnfinishedSnapshotJobs(_conn))
        {
            if (!MatchesRepositoryUrl(job.RepositoryUrl))
                continue;
            if (!string.IsNullOrWhiteSpace(request.Branch)
                && !string.Equals(job.BranchName ?? "main", request.Branch, StringComparison.Ordinal))
                continue;
            if (request.JobId.HasValue && job.Id != request.JobId)
                continue;
            if (!string.IsNullOrWhiteSpace(request.AdmissionId))
                continue;

            if (job.Status == SnapshotJobStatus.Running)
            {
                if (!request.IncludeRunning)
                {
                    skipped.Add(new QueueCancelSkip { Id = $"job:{job.Id}", Kind = "job", Reason = "running" });
                    continue;
                }
                var waiterCount = 1;
                lock (_inFlightLock)
                {
                    waiterCount = _pendingEnsures.GetValueOrDefault(job.IdentityHash);
                    if (waiterCount <= 1 && _inFlight.TryGetValue(job.IdentityHash, out var production))
                        production.Cancellation.Cancel();
                }
                if (waiterCount > 1)
                {
                    skipped.Add(new QueueCancelSkip { Id = $"job:{job.Id}", Kind = "job", Reason = "shared_identity_waiters" });
                    continue;
                }
                jobs.MarkResult(job.Id, SnapshotJobStatus.Cancelled, null, "cancelled by queue control");
                counts["job"] = counts.GetValueOrDefault("job") + 1;
                cancelled.Add($"job:{job.Id}");
            }
            else
            {
                if (jobs.SettleQueued(job.Id, SnapshotJobStatus.Cancelled, "cancelled by queue control"))
                {
                    counts["job"] = counts.GetValueOrDefault("job") + 1;
                    cancelled.Add($"job:{job.Id}");
                }
            }
        }

        new AuditLogStore(_conn).Append(
            AuditAction.Cancel,
            AuditOutcome.Complete,
            actor: principal.Actor,
            repositoryScope: request.Repository,
            detail: principal.Detail($"ensure={counts.GetValueOrDefault("ensure")};refresh={counts.GetValueOrDefault("refresh")};retire={counts.GetValueOrDefault("retire")};job={counts.GetValueOrDefault("job")}"));

        SchedulePendingRefreshes();
        return new QueueCancellationResult
        {
            Counts = counts,
            CancelledIds = cancelled,
            Skipped = skipped
        };
    }

    private void DeleteQueuedEnsureRow(long seq)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "DELETE FROM queued_ensures WHERE seq = @seq;";
        cmd.Parameters.AddWithValue("@seq", seq);
        cmd.ExecuteNonQuery();
    }

    private string? ReadQueuedIdentityHash(long seq)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT identity_hash FROM queued_ensures WHERE seq = @seq;";
        cmd.Parameters.AddWithValue("@seq", seq);
        return cmd.ExecuteScalar() as string;
    }

    private string GetRepositoryUrl(long repositoryId)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT remote_url FROM repositories WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", repositoryId);
        return cmd.ExecuteScalar() as string ?? "";
    }

    private CancellationWork CancelBranchWorkLocked(
        string repository, string branch, string outcome, long? beforeIntentId = null, long? beforeAdmittedAt = null)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        var cancelled = new List<string>();
        var repositoryKey = Sextant.Core.RemoteUrlIdentity.Normalize(repository);
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var intents = new BranchIntentStore(_conn);
        var refreshes = new PendingRefreshStore(_conn);
        var jobs = new SnapshotJobStore(_conn);

        foreach (var intent in intents.ListUnsettled())
        {
            if (beforeIntentId is long boundary && intent.Id > boundary)
                continue;
            if (!string.Equals(GetRepositoryUrl(intent.RepositoryId), repository, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(Sextant.Core.RemoteUrlIdentity.Normalize(GetRepositoryUrl(intent.RepositoryId)), repositoryKey, StringComparison.Ordinal))
                continue;
            if (!string.Equals(intent.Branch, branch, StringComparison.Ordinal))
                continue;
            if (intent.Kind is "ensure" or "refresh")
            {
                if (intent.QueuedEnsureId is long seq)
                    DeleteQueuedEnsureRow(seq);
                if (intent.AdmissionId is not null)
                    refreshes.DeleteUnclaimed(intent.AdmissionId);
                if (intents.Settle(intent.Id, outcome, now))
                {
                    counts["ensure"] = counts.GetValueOrDefault("ensure") + 1;
                    cancelled.Add($"intent:{intent.Id}");
                }
            }
        }

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT seq, identity_hash, request_json, admitted_at FROM queued_ensures;";
            var rows = new List<(long Seq, string Hash, EnsureSnapshotRequest Request, long AdmittedAt)>();
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                {
                    try
                    {
                        var rowRequest = JsonSerializer.Deserialize<EnsureSnapshotRequest>(reader.GetString(2), ServiceJson.Options);
                        if (rowRequest is not null)
                            rows.Add((reader.GetInt64(0), reader.GetString(1), rowRequest, reader.GetInt64(3)));
                    }
                    catch (JsonException) { }
                }
            foreach (var row in rows)
            {
                if (beforeAdmittedAt is long admittedBoundary && row.AdmittedAt > admittedBoundary)
                    continue;
                if (!string.Equals(Sextant.Core.RemoteUrlIdentity.Normalize(row.Request.RepositoryRemoteUrl), repositoryKey, StringComparison.Ordinal)
                    || !string.Equals(row.Request.BranchName ?? "main", branch, StringComparison.Ordinal))
                    continue;
                DeleteQueuedEnsureRow(row.Seq);
                var intent = intents.GetByQueuedEnsureId(row.Seq);
                if (intent is not null)
                    intents.Settle(intent.Id, outcome, now);
                var job = jobs.GetJobByIdentity(row.Hash);
                if (job is not null && job.Status == SnapshotJobStatus.Queued)
                {
                    jobs.SettleQueued(job.Id, SnapshotJobStatus.Cancelled, "cancelled by branch retirement");
                    counts["job"] = counts.GetValueOrDefault("job") + 1;
                    cancelled.Add($"job:{job.Id}");
                }
                counts["ensure"] = counts.GetValueOrDefault("ensure") + 1;
                cancelled.Add($"ensure:{row.Seq}");
            }
        }

        foreach (var job in ListUnfinishedSnapshotJobs(_conn).Where(j =>
                     j.Status == SnapshotJobStatus.Queued &&
                     string.Equals(Sextant.Core.RemoteUrlIdentity.Normalize(j.RepositoryUrl), repositoryKey, StringComparison.Ordinal) &&
                     string.Equals(j.BranchName ?? "main", branch, StringComparison.Ordinal) &&
                     (!beforeAdmittedAt.HasValue || j.CreatedAt <= beforeAdmittedAt.Value)))
        {
            if (jobs.SettleQueued(job.Id, SnapshotJobStatus.Cancelled, "cancelled by branch retirement"))
            {
                counts["job"] = counts.GetValueOrDefault("job") + 1;
                cancelled.Add($"job:{job.Id}");
            }
        }

        new AuditLogStore(_conn).Append(
            AuditAction.Cancel,
            AuditOutcome.Complete,
            detail: $"retired_branch;ensure={counts.GetValueOrDefault("ensure")};refresh={counts.GetValueOrDefault("refresh")};job={counts.GetValueOrDefault("job")}",
            repositoryScope: repository);
        SchedulePendingRefreshes();
        return new CancellationWork(counts, cancelled);
    }

    private sealed record CancellationWork(IReadOnlyDictionary<string, long> Counts, IReadOnlyList<string> CancelledIds);
}

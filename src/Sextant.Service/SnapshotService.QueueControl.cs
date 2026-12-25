using System.Text.Json;
using Microsoft.Data.Sqlite;
using Sextant.Core;
using Sextant.Store;

namespace Sextant.Service;

public sealed partial class SnapshotService
{
    private sealed record QueueCancelFilter(
        string Repository,
        string? Branch,
        string? AdmissionId,
        long? JobId,
        long? BeforeIntentId,
        long? BeforeAdmittedAt,
        string Outcome,
        bool IncludeRunning);

    private static string? CatalogDefaultBranch(SqliteConnection conn, string repositoryUrl)
    {
        var snapshots = new SnapshotStore(conn);
        return snapshots.GetRepositoryId(repositoryUrl) is long repositoryId &&
            snapshots.GetDefaultBranchId(repositoryId) is long branchId
                ? snapshots.GetBranchById(branchId)?.Name : null;
    }

    public QueueListResult ListQueue(string? repository, string? branch, int offset = 0, int limit = 100)
    {
        offset = Math.Max(0, offset);
        limit = Math.Clamp(limit, 1, 1000);
        var repositoryFilter = string.IsNullOrWhiteSpace(repository)
            ? null
            : RemoteUrlIdentity.Normalize(repository);
        var entries = new List<QueueListEntry>();
        var queuedHashes = new HashSet<string>(StringComparer.Ordinal);

        ReadCatalog(conn =>
        {
            var repos = new Dictionary<long, string>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT id, remote_url FROM repositories;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    repos[reader.GetInt64(0)] = reader.GetString(1);
            }

            foreach (var intent in new BranchIntentStore(conn).ListUnsettled())
            {
                if (!repos.TryGetValue(intent.RepositoryId, out var url))
                    continue;
                var repo = RemoteUrlIdentity.Normalize(url);
                if (repositoryFilter is not null && !string.Equals(repo, repositoryFilter, StringComparison.Ordinal))
                    continue;
                if (!string.IsNullOrWhiteSpace(branch) && !string.Equals(intent.Branch, branch, StringComparison.Ordinal))
                    continue;

                string? commit = null;
                string? branchUpdate = null;
                EnsureSnapshotRequest? request = null;
                if (intent.PayloadJson is not null)
                {
                    try
                    {
                        request = JsonSerializer.Deserialize<EnsureSnapshotRequest>(intent.PayloadJson, ServiceJson.Options);
                        commit = request?.CommitSha;
                        branchUpdate = request?.BranchUpdate;
                    }
                    catch (JsonException) { }
                }

                long? jobId = null;
                var state = intent.State;
                if (intent.QueuedEnsureId is long seq)
                {
                    var queued = ReadQueuedRow(conn, seq);
                    if (queued is not null)
                    {
                        var queuedRow = queued.Value;
                        queuedHashes.Add(queuedRow.IdentityHash);
                        var job = new SnapshotJobStore(conn).GetJobByIdentity(queuedRow.IdentityHash);
                        jobId = job?.Id ?? _jobIds.Find(queuedRow.IdentityHash)?.Id;
                        if (job?.Status == SnapshotJobStatus.Running && job.BranchName == intent.Branch)
                            state = SnapshotJobStatus.Running;
                    }
                }

                entries.Add(new QueueListEntry
                {
                    Repository = repo,
                    Branch = intent.Branch,
                    Kind = intent.Kind,
                    Commit = commit,
                    AdmissionId = intent.AdmissionId,
                    JobId = jobId,
                    State = state,
                    AdmittedAt = intent.AdmittedAt,
                    BranchUpdate = intent.Kind is "ensure" or "refresh" ? branchUpdate ?? BranchUpdateMode.Advance : null,
                    Lane = intent.Kind is "ensure" or "refresh"
                        ? (intent.Kind == "refresh" ? "refresh"
                            : request?.SuppressesBranchUpdate == true ? "normal"
                            : IsDefaultBranchWork(request ?? new EnsureSnapshotRequest
                            {
                                RepositoryRemoteUrl = url,
                                CommitSha = commit ?? "",
                                BranchName = intent.Branch
                            }) ? "expedited" : "normal")
                        : null,
                    Attempts = intent.Attempts,
                    LastError = intent.LastError,
                    NextAttemptAt = intent.State == "pending" ? intent.NextAttemptAt : null
                });
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT seq, identity_hash, request_json, admitted_at FROM queued_ensures ORDER BY seq;";
                using var reader = cmd.ExecuteReader();
                var rows = new List<(long Seq, string Hash, EnsureSnapshotRequest Request, long AdmittedAt)>();
                while (reader.Read())
                {
                    try
                    {
                        var request = JsonSerializer.Deserialize<EnsureSnapshotRequest>(reader.GetString(2), ServiceJson.Options);
                        if (request is not null)
                            rows.Add((reader.GetInt64(0), reader.GetString(1), request, reader.GetInt64(3)));
                    }
                    catch (JsonException) { }
                }

                foreach (var row in rows)
                {
                    var repo = RemoteUrlIdentity.Normalize(row.Request.RepositoryRemoteUrl);
                    if (repositoryFilter is not null && !string.Equals(repo, repositoryFilter, StringComparison.Ordinal))
                        continue;
                    var branchName = row.Request.BranchName ?? CatalogDefaultBranch(conn, row.Request.RepositoryRemoteUrl);
                    if (!string.IsNullOrWhiteSpace(branch) &&
                        !string.Equals(branchName, branch, StringComparison.Ordinal))
                        continue;

                    var intent = new BranchIntentStore(conn).GetByQueuedEnsureId(row.Seq);
                    if (intent is not null)
                        continue;
                    var job = new SnapshotJobStore(conn).GetJobByIdentity(row.Hash);
                    var jobId = job?.Id ?? _jobIds.Find(row.Hash)?.Id;
                    queuedHashes.Add(row.Hash);
                    entries.Add(new QueueListEntry
                    {
                        Repository = repo,
                        Branch = branchName,
                        Kind = "ensure",
                        Commit = row.Request.CommitSha,
                        AdmissionId = null,
                        JobId = jobId,
                        State = job?.Status == SnapshotJobStatus.Running ? SnapshotJobStatus.Running : "queued",
                        AdmittedAt = row.AdmittedAt,
                        BranchUpdate = row.Request.BranchUpdate ?? BranchUpdateMode.Advance,
                        Lane = row.Request.SuppressesBranchUpdate ? "normal"
                            : (IsDefaultBranchWork(row.Request) ? "expedited" : "normal"),
                        Attempts = 0,
                        LastError = null
                    });
                }
            }

            foreach (var job in ListUnfinishedSnapshotJobs(conn))
            {
                if (queuedHashes.Contains(job.IdentityHash))
                    continue;
                var repo = RemoteUrlIdentity.Normalize(job.RepositoryUrl);
                if (repositoryFilter is not null && !string.Equals(repo, repositoryFilter, StringComparison.Ordinal))
                    continue;
                var branchName = job.BranchName ?? CatalogDefaultBranch(conn, job.RepositoryUrl);
                if (!string.IsNullOrWhiteSpace(branch) &&
                    !string.Equals(branchName, branch, StringComparison.Ordinal))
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
                    Lane = branchName is not null
                        ? (new SnapshotStore(conn).GetRepositoryId(job.RepositoryUrl) is long repositoryId
                            && new SnapshotStore(conn).GetBranch(repositoryId, branchName)?.IsDefault == true
                                ? "expedited" : "normal")
                        : null,
                    Attempts = job.Attempts,
                    LastError = job.LastError
                });
            }
            return true;
        });

        entries = entries
            .DistinctBy(e => $"{e.Repository}\0{e.Branch}\0{e.AdmissionId}\0{e.JobId}\0{e.Kind}")
            .OrderBy(e => e.AdmittedAt).ThenBy(e => e.JobId ?? 0).ToList();
        var total = entries.Count;
        var paged = entries.Skip(offset).Take(limit).ToList();
        return new QueueListResult
        {
            Entries = paged,
            Summary = new QueueSummary
            {
                ByRepository = paged.GroupBy(e => e.Repository, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => (long)g.Count(), StringComparer.Ordinal),
                ByKind = paged.GroupBy(e => e.Kind, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => (long)g.Count(), StringComparer.Ordinal)
            },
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

    public Task<QueueCancellationResult> CancelQueuedWorkAsync(
        QueueCancelRequest request, AuditCaller principal = default, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrEmpty(request.Repository);

        return WaitForCallerAsync(CancelAsync(), cancellationToken);

        async Task<QueueCancellationResult> CancelAsync()
        {
            var filter = new QueueCancelFilter(
                request.Repository, request.Branch, request.AdmissionId, request.JobId,
                null, null, "cancelled", request.IncludeRunning);
            var result = await RunGrantWriteAsync(
                conn => CancelWorkLocked(conn, filter, principal), CancellationToken.None).ConfigureAwait(false);

            lock (_inFlightLock)
            {
                foreach (var (hash, production) in result.Running)
                    if (_inFlight.TryGetValue(hash, out var current) && ReferenceEquals(current, production))
                        production.Cancellation.Cancel();
            }
            WakeCancelledQueueWork();
            return new QueueCancellationResult
            {
                Counts = result.Counts,
                CancelledIds = result.CancelledIds,
                Skipped = result.Skipped
            };
        }
    }

    private void WakeCancelledQueueWork()
    {
        lock (_inFlightLock)
        {
            foreach (var wakeup in _branchIntentWakeups.Values)
                wakeup.TrySetResult();
            _branchIntentWakeups.Clear();
            foreach (var wakeup in _refreshRetryWakeups.Values)
                wakeup.TrySetResult();
        }
        SchedulePendingRefreshes();
    }

    private CancellationWork CancelWorkLocked(
        SqliteConnection conn, QueueCancelFilter filter, AuditCaller principal)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        var cancelled = new List<string>();
        var skipped = new List<QueueCancelSkip>();
        var running = new List<(string Hash, InFlightProduction Production)>();
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var repositoryKey = RemoteUrlIdentity.Normalize(filter.Repository);
        var intents = new BranchIntentStore(conn);
        var jobs = new SnapshotJobStore(conn);
        var refreshes = new PendingRefreshStore(conn);
        var defaultBranch = CatalogDefaultBranch(conn, filter.Repository);

        string? RepositoryUrl(long repositoryId)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT remote_url FROM repositories WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", repositoryId);
            return cmd.ExecuteScalar() as string;
        }

        var matchingHashes = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT seq, identity_hash, request_json, admitted_at FROM queued_ensures;";
            var rows = new List<(long Seq, string Hash, EnsureSnapshotRequest Request, long AdmittedAt)>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                try
                {
                    var request = JsonSerializer.Deserialize<EnsureSnapshotRequest>(reader.GetString(2), ServiceJson.Options);
                    if (request is not null)
                        rows.Add((reader.GetInt64(0), reader.GetString(1), request, reader.GetInt64(3)));
                }
                catch (JsonException) { }
            }

            foreach (var row in rows)
            {
                var intent = intents.GetByQueuedEnsureId(row.Seq);
                var repoMatches = string.Equals(
                    RemoteUrlIdentity.Normalize(row.Request.RepositoryRemoteUrl),
                    repositoryKey, StringComparison.Ordinal);
                var branchMatches = string.IsNullOrWhiteSpace(filter.Branch)
                    || string.Equals(row.Request.BranchName ?? defaultBranch, filter.Branch, StringComparison.Ordinal);
                var admissionMatches = string.IsNullOrWhiteSpace(filter.AdmissionId)
                    || string.Equals(intent?.AdmissionId, filter.AdmissionId, StringComparison.Ordinal);
                var reserved = filter.JobId.HasValue ? _jobIds.Find(filter.JobId.Value) : null;
                var jobMatches = !filter.JobId.HasValue
                    || jobs.GetJobByIdentity(row.Hash)?.Id == filter.JobId
                    || string.Equals(reserved?.IdentityHash, row.Hash, StringComparison.Ordinal);
                var admittedMatches = !filter.BeforeAdmittedAt.HasValue || row.AdmittedAt <= filter.BeforeAdmittedAt;
                var intentMatches = intent is null
                    || !filter.BeforeIntentId.HasValue
                    || intent.Id < filter.BeforeIntentId;
                if (!repoMatches || !branchMatches || !admissionMatches || !jobMatches ||
                    !admittedMatches || !intentMatches)
                    continue;

                matchingHashes.Add(row.Hash);
                lock (_inFlightLock)
                {
                    if (_inFlight.TryGetValue(row.Hash, out var active) && active.QueuedSequence == row.Seq &&
                        jobs.GetJob(active.JobId)?.Status == SnapshotJobStatus.Running)
                        continue;
                }
                using var delete = conn.CreateCommand();
                delete.CommandText = "DELETE FROM queued_ensures WHERE seq = @seq;";
                delete.Parameters.AddWithValue("@seq", row.Seq);
                delete.ExecuteNonQuery();
                if (intent is not null)
                    intents.Settle(intent.Id, filter.Outcome, now);
                if (intent?.FollowingRefreshId is long followingId &&
                    intents.Get(followingId)?.AdmissionId is { } followingAdmission &&
                    refreshes.DeleteUnclaimed(followingAdmission) &&
                    intents.Settle(followingId, filter.Outcome, now))
                {
                    counts["refresh"] = counts.GetValueOrDefault("refresh") + 1;
                    cancelled.Add($"intent:{followingId}");
                }
                var job = jobs.GetJobByIdentity(row.Hash);
                if (HasQueuedIdentity(conn, row.Hash))
                {
                    skipped.Add(new QueueCancelSkip
                    {
                        Id = job is null ? $"ensure:{row.Seq}" : $"job:{job.Id}",
                        Kind = job is null ? "ensure" : "job",
                        Reason = "shared_identity_waiters"
                    });
                }
                else
                {
                    if (job is null && _jobIds.Find(row.Hash) is { } reservation)
                        job = jobs.EnsureJob(row.Hash, reservation.RepositoryUrl, reservation.CommitSha,
                            reservation.BranchName, reservation.Id).job;
                    if (job is { Status: SnapshotJobStatus.Queued } &&
                        jobs.SettleQueued(job.Id, SnapshotJobStatus.Cancelled, "cancelled by queue control"))
                    {
                        counts["job"] = counts.GetValueOrDefault("job") + 1;
                        cancelled.Add($"job:{job.Id}");
                    }
                }
                counts["ensure"] = counts.GetValueOrDefault("ensure") + 1;
                cancelled.Add($"ensure:{row.Seq}");
            }
        }

        foreach (var intent in intents.ListUnsettled())
        {
            if (filter.JobId.HasValue ||
                (filter.BeforeIntentId.HasValue && intent.Kind is not ("ensure" or "refresh")))
                continue;
            if (filter.BeforeIntentId.HasValue && intent.Id >= filter.BeforeIntentId.Value)
                continue;
            if (filter.BeforeAdmittedAt.HasValue && intent.AdmittedAt > filter.BeforeAdmittedAt.Value)
                continue;
            if (!string.Equals(
                    RemoteUrlIdentity.Normalize(RepositoryUrl(intent.RepositoryId) ?? ""),
                    repositoryKey, StringComparison.Ordinal))
                continue;
            if (!string.IsNullOrWhiteSpace(filter.Branch) &&
                !string.Equals(intent.Branch, filter.Branch, StringComparison.Ordinal))
                continue;
            if (!string.IsNullOrWhiteSpace(filter.AdmissionId) &&
                !string.Equals(intent.AdmissionId, filter.AdmissionId, StringComparison.Ordinal))
                continue;

            if (intent.QueuedEnsureId is long seq && ReadQueuedRow(conn, seq) is not null)
                continue;

            if (intent.Kind == "refresh" && intent.ClaimedByTurn is { } turn && IsLiveIntentTurn(turn))
                continue;

            if (intents.Settle(intent.Id, filter.Outcome, now))
            {
                if (intent.Kind == "refresh")
                    counts["refresh"] = counts.GetValueOrDefault("refresh") + 1;
                else if (intent.Kind is "retire" or "delete")
                    counts["retire"] = counts.GetValueOrDefault("retire") + 1;
                else
                    counts["ensure"] = counts.GetValueOrDefault("ensure") + 1;
                cancelled.Add($"intent:{intent.Id}");
            }
            if (intent.AdmissionId is not null)
                refreshes.DeleteUnclaimed(intent.AdmissionId);
        }

        foreach (var job in ListUnfinishedSnapshotJobs(conn))
        {
            if (!string.Equals(RemoteUrlIdentity.Normalize(job.RepositoryUrl), repositoryKey, StringComparison.Ordinal))
                continue;
            if (!string.IsNullOrWhiteSpace(filter.Branch) &&
                !string.Equals(job.BranchName ?? defaultBranch, filter.Branch, StringComparison.Ordinal))
                continue;
            if (filter.JobId.HasValue && job.Id != filter.JobId.Value)
                continue;
            if (!string.IsNullOrWhiteSpace(filter.AdmissionId)
                && !matchingHashes.Contains(job.IdentityHash))
                continue;
            var matchesAdmittedFilter = filter.BeforeAdmittedAt.HasValue
                ? job.CreatedAt <= filter.BeforeAdmittedAt.Value
                : true;
            if (!matchesAdmittedFilter)
                continue;

            var waiterCount = 1;
            lock (_inFlightLock) waiterCount = _pendingEnsures.GetValueOrDefault(job.IdentityHash);

            if (job.Status == SnapshotJobStatus.Running)
            {
                if (!filter.IncludeRunning)
                {
                    skipped.Add(new QueueCancelSkip { Id = $"job:{job.Id}", Kind = "job", Reason = "running" });
                    continue;
                }
                if (waiterCount > 1)
                {
                    skipped.Add(new QueueCancelSkip
                    {
                        Id = $"job:{job.Id}",
                        Kind = "job",
                        Reason = "shared_identity_waiters"
                    });
                    continue;
                }
                lock (_inFlightLock)
                {
                    if (_inFlight.TryGetValue(job.IdentityHash, out var production))
                        running.Add((job.IdentityHash, production));
                    else
                        continue;
                }
                counts["job"] = counts.GetValueOrDefault("job") + 1;
                cancelled.Add($"job:{job.Id}");
            }
            else
            {
                var hasQueuedWaiters = HasQueuedIdentity(conn, job.IdentityHash);
                if (!hasQueuedWaiters &&
                    jobs.SettleQueued(job.Id, SnapshotJobStatus.Cancelled, "cancelled by queue control"))
                {
                    counts["job"] = counts.GetValueOrDefault("job") + 1;
                    cancelled.Add($"job:{job.Id}");
                }
                else if (hasQueuedWaiters)
                {
                    skipped.Add(new QueueCancelSkip
                    {
                        Id = $"job:{job.Id}",
                        Kind = "job",
                        Reason = "shared_identity_waiters"
                    });
                }
            }
        }

        new AuditLogStore(conn).Append(
            AuditAction.Cancel,
            AuditOutcome.Complete,
            actor: principal.Actor,
            repositoryScope: repositoryKey,
            detail: principal.Detail(
                $"{(filter.BeforeIntentId.HasValue ? "retired_branch;" : "")}" +
                $"ensure={counts.GetValueOrDefault("ensure")};" +
                $"refresh={counts.GetValueOrDefault("refresh")};" +
                $"retire={counts.GetValueOrDefault("retire")};" +
                $"job={counts.GetValueOrDefault("job")}"));
        if (defaultBranch is not null && (filter.Branch is null || filter.Branch == defaultBranch) && cancelled.Count > 0)
            Log($"Warning: queue cancellation includes default branch {repositoryKey}/{defaultBranch}.");
        return new CancellationWork(counts, cancelled, skipped, running);
    }

    private sealed record CancellationWork(
        IReadOnlyDictionary<string, long> Counts,
        IReadOnlyList<string> CancelledIds,
        IReadOnlyList<QueueCancelSkip> Skipped,
        IReadOnlyList<(string Hash, InFlightProduction Production)> Running);

    private bool QueuedEnsureWasCancelled(long seq, BranchIntent? intent)
    {
        if (ReadCatalog(conn => ReadQueuedRow(conn, seq)) is null)
            return true;
        if (intent is { State: "settled", Outcome: "cancelled" or "superseded_by_retire" })
            return true;
        return ReadCatalog(conn =>
        {
            var current = new BranchIntentStore(conn).GetByQueuedEnsureId(seq);
            return current is { State: "settled", Outcome: "cancelled" or "superseded_by_retire" };
        });
    }

    private EnsureSnapshotResult CancelledQueuedEnsureResult(string hash, BranchIntent? intent) => new()
    {
        JobId = ReadCatalog(conn => new SnapshotJobStore(conn).GetJobByIdentity(hash)?.Id),
        IdentityHash = hash,
        Status = SnapshotJobStatus.Cancelled,
        AdmissionId = intent?.AdmissionId,
        Attached = false
    };

    private static bool HasQueuedIdentity(SqliteConnection conn, string hash)
    {
        using var command = conn.CreateCommand();
        command.CommandText = "SELECT 1 FROM queued_ensures WHERE identity_hash = @hash LIMIT 1;";
        command.Parameters.AddWithValue("@hash", hash);
        return command.ExecuteScalar() is not null;
    }
}

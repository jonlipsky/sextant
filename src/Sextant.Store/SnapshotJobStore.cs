using Microsoft.Data.Sqlite;
using Sextant.Core;

namespace Sextant.Store;

/// <summary>The lifecycle states of a durable ensure-snapshot job (migration 016 <c>snapshot_jobs.status</c>).</summary>
public static class SnapshotJobStatus
{
    /// <summary>
    /// Admitted by this service run and awaiting its in-process turn (issue #327). A row left queued by an earlier run
    /// is settled at startup (<see cref="Coalesced"/> or <see cref="Cancelled"/>), so a queued row always has a live turn.
    /// </summary>
    public const string Queued = "queued";

    /// <summary>A worker (identified by <c>owner_token</c>) is producing the snapshot.</summary>
    public const string Running = "running";

    /// <summary>Every requested project indexed and the snapshot published.</summary>
    public const string Complete = "complete";

    /// <summary>Published, but some projects were skipped/degraded (see diagnostics).</summary>
    public const string Partial = "partial";

    /// <summary>The run failed before publication (see diagnostics / <c>last_error</c>).</summary>
    public const string Failed = "failed";

    /// <summary>The request targets something this build of Sextant cannot index (capability gate).</summary>
    public const string Unsupported = "unsupported";

    /// <summary>
    /// Cancelled, or settled at startup because its service run ended before its turn (issue #327). Terminal, but never a
    /// result worth reusing: a later ensure of the same identity produces it.
    /// </summary>
    public const string Cancelled = "cancelled";

    /// <summary>
    /// Skipped while still queued, because a newer commit of the same branch was admitted behind it (issue #273): the
    /// newer job produces the branch's snapshot instead. Settled, but NOT terminal: a later ensure of the same identity
    /// produces it.
    /// </summary>
    public const string Coalesced = "coalesced";

    /// <summary>A job in a terminal state is never re-run for the same identity.</summary>
    public static bool IsTerminal(string status) =>
        status is Complete or Partial or Failed or Unsupported or Cancelled;

    /// <summary>
    /// A job whose ensure has finished: terminal, or <see cref="Coalesced"/>. A settled job is requeued before it is
    /// produced again (a terminal one only when its result is no longer usable).
    /// </summary>
    public static bool IsSettled(string status) => IsTerminal(status) || status == Coalesced;
}

/// <summary>Severity of a per-project job diagnostic (acceptance criterion 5).</summary>
public static class JobDiagnosticSeverity
{
    public const string Info = "info";
    public const string Warning = "warning";
    public const string Error = "error";
}

/// <summary>One durable ensure-snapshot job row.</summary>
public sealed record SnapshotJobRow
{
    public required long Id { get; init; }
    public required string IdentityHash { get; init; }
    public required string RepositoryUrl { get; init; }
    public required string CommitSha { get; init; }
    public string? BranchName { get; init; }
    public required string Status { get; init; }
    public long? SnapshotId { get; init; }
    public string? OwnerToken { get; init; }
    public int Attempts { get; init; }
    public long CreatedAt { get; init; }
    public long UpdatedAt { get; init; }
    public long? StartedAt { get; init; }
    public long? CompletedAt { get; init; }
    public string? LastError { get; init; }
    public string? ReplacedByAdmissionId { get; init; }
}

/// <summary>One structured, per-project diagnostic attached to a job.</summary>
public sealed record SnapshotJobDiagnostic
{
    public required long JobId { get; init; }
    public string? ProjectCanonicalId { get; init; }
    public string? ProjectPath { get; init; }
    public required string Severity { get; init; }
    public string? Code { get; init; }
    public required string Message { get; init; }
    public long CreatedAt { get; init; }
}

/// <summary>
/// The durable ensure-snapshot job ledger (migration 016), owned by the standalone index service. A job
/// is keyed by the SAME Phase-9 <c>identity_hash</c> that keys immutable snapshots, so a repeated ensure
/// request for one snapshot attaches to the ONE existing job/result instead of forking a second run
/// (acceptance criterion 1). Structured per-project diagnostics explain a partial/failed/unsupported
/// outcome (criterion 5). On restart the service reconciles jobs a dead worker left <c>running</c>
/// (criterion 2). It is a thin SQL store over the catalog tables (same shape as <see cref="SnapshotStore"/>)
/// and enrols in the caller's ambient write transaction — the service, not this store, owns the writer
/// lease and transaction boundaries.
/// </summary>
public sealed class SnapshotJobStore(SqliteConnection connection)
{
    /// <summary>
    /// Idempotently attaches to (or creates) the job for <paramref name="identityHash"/>. A repeated call
    /// with the same identity returns the SAME job row (criterion 1) without disturbing its status or
    /// resetting an in-flight/terminal run — only <c>updated_at</c> is bumped so "last requested" is
    /// observable. Returns the current row and whether it already existed. A new row takes
    /// <paramref name="id"/> when one is given (the service hands out a job id before the row can be written,
    /// issue #158); otherwise SQLite assigns the next rowid.
    /// </summary>
    public (SnapshotJobRow job, bool existed) EnsureJob(
        string identityHash, string repositoryUrl, string commitSha, string? branchName, long? id = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long existingId;
        using (var probe = connection.CreateCommand())
        {
            probe.CommandText = "SELECT id FROM snapshot_jobs WHERE identity_hash = @h;";
            probe.Parameters.AddWithValue("@h", identityHash);
            var found = probe.ExecuteScalar();
            existingId = found is null or DBNull ? 0 : Convert.ToInt64(found);
        }

        if (existingId != 0)
        {
            using var touch = connection.CreateCommand();
            touch.CommandText = "UPDATE snapshot_jobs SET updated_at = @now WHERE id = @id;";
            touch.Parameters.AddWithValue("@now", now);
            touch.Parameters.AddWithValue("@id", existingId);
            touch.ExecuteNonQuery();
            return (GetJob(existingId)!, true);
        }

        using var insert = connection.CreateCommand();
        insert.CommandText = """
            INSERT INTO snapshot_jobs
                (id, identity_hash, repository_url, commit_sha, branch_name, status, attempts, created_at, updated_at)
            VALUES (@id, @h, @repo, @commit, @branch, @status, 0, @now, @now)
            RETURNING id;
            """;
        insert.Parameters.AddWithValue("@id", (object?)id ?? DBNull.Value);
        insert.Parameters.AddWithValue("@h", identityHash);
        insert.Parameters.AddWithValue("@repo", repositoryUrl);
        insert.Parameters.AddWithValue("@commit", commitSha);
        insert.Parameters.AddWithValue("@branch", (object?)branchName ?? DBNull.Value);
        insert.Parameters.AddWithValue("@status", SnapshotJobStatus.Queued);
        insert.Parameters.AddWithValue("@now", now);
        var newId = Convert.ToInt64(insert.ExecuteScalar()!);
        return (GetJob(newId)!, false);
    }

    /// <summary>The highest job id in the ledger, or 0 when it is empty.</summary>
    public long MaxJobId()
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(id), 0) FROM snapshot_jobs;";
        return Convert.ToInt64(cmd.ExecuteScalar()!);
    }

    public SnapshotJobRow? GetJob(long id)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = SelectJob + " WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadJob(reader) : null;
    }

    public SnapshotJobRow? GetJobByIdentity(string identityHash)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = SelectJob + " WHERE identity_hash = @h;";
        cmd.Parameters.AddWithValue("@h", identityHash);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadJob(reader) : null;
    }

    public IReadOnlyList<string> RepositorySpellings(string repositoryKey, string commitSha)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT repository_url FROM snapshot_jobs
            WHERE commit_sha = @commit
            ORDER BY repository_url;
            """;
        cmd.Parameters.AddWithValue("@commit", commitSha);
        using var reader = cmd.ExecuteReader();
        var result = new List<string>();
        while (reader.Read())
        {
            var url = reader.GetString(0);
            if (RemoteUrlIdentity.Normalize(url) == repositoryKey)
                result.Add(url);
        }
        return result;
    }

    /// <summary>
    /// Transitions a queued job to <c>running</c> under <paramref name="ownerToken"/> (the writer-lease
    /// token), stamping <c>started_at</c> and incrementing <c>attempts</c>. Guarded on the job not already
    /// being terminal; returns false if it lost the race or is already done. <paramref name="startedAt"/> is the
    /// caller's clock, which the minimum index interval (issue #489) later compares it with.
    /// </summary>
    public bool MarkRunning(long jobId, string ownerToken, long? queuedEnsureSequence = null, long? startedAt = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE snapshot_jobs
               SET status = @running, owner_token = @owner, started_at = @started, updated_at = @now,
                   attempts = attempts + 1
             WHERE id = @id AND status IN (@queued, @running)
               AND (@seq IS NULL OR EXISTS (SELECT 1 FROM queued_ensures WHERE seq = @seq));
            """;
        cmd.Parameters.AddWithValue("@seq", (object?)queuedEnsureSequence ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@running", SnapshotJobStatus.Running);
        cmd.Parameters.AddWithValue("@queued", SnapshotJobStatus.Queued);
        cmd.Parameters.AddWithValue("@owner", ownerToken);
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@started", startedAt ?? now);
        cmd.Parameters.AddWithValue("@id", jobId);
        return cmd.ExecuteNonQuery() == 1;
    }

    /// <summary>
    /// When the branch's most recent production that published a snapshot started (issue #489), or null. Failed and
    /// cancelled productions are left out, and a job that attached to a published snapshot never started. The repository
    /// is matched on <see cref="RemoteUrlIdentity.Normalize"/>, so any spelling of its URL counts.
    /// </summary>
    public long? LastPublishedProductionStart(string repositoryUrl, string branch)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT repository_url, MAX(started_at) FROM snapshot_jobs
            WHERE COALESCE(branch_name, 'main') = @branch AND status IN (@complete, @partial) AND started_at IS NOT NULL
            GROUP BY repository_url;
            """;
        cmd.Parameters.AddWithValue("@branch", branch);
        cmd.Parameters.AddWithValue("@complete", SnapshotJobStatus.Complete);
        cmd.Parameters.AddWithValue("@partial", SnapshotJobStatus.Partial);
        var key = RemoteUrlIdentity.Normalize(repositoryUrl);
        long? latest = null;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            if (RemoteUrlIdentity.Normalize(reader.GetString(0)) == key)
                latest = Math.Max(latest ?? long.MinValue, reader.GetInt64(1));
        return latest;
    }

    /// <summary>
    /// Records a terminal result for a job: its final status (<c>complete</c>/<c>partial</c>/<c>failed</c>/
    /// <c>unsupported</c>/<c>cancelled</c>), the published snapshot id (when any), a <c>completed_at</c>
    /// stamp, and an optional last-error string. Clears <c>owner_token</c> so it is no longer owned.
    /// </summary>
    public void MarkResult(long jobId, string status, long? snapshotId, string? lastError = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE snapshot_jobs
               SET status = @status, snapshot_id = @snap, owner_token = NULL,
                   completed_at = @now, updated_at = @now, last_error = @err
             WHERE id = @id;
            """;
        cmd.Parameters.AddWithValue("@status", status);
        cmd.Parameters.AddWithValue("@snap", (object?)snapshotId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@err", (object?)lastError ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", jobId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Settles a newly queued job that was coalesced before its writer turn.</summary>
    public bool MarkCoalesced(long jobId, string replacedByAdmissionId)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE snapshot_jobs
               SET status = @status, snapshot_id = NULL, owner_token = NULL, completed_at = @now,
                   updated_at = @now, last_error = @reason, replaced_by_admission_id = @replacement
             WHERE id = @id AND status = @queued;
            """;
        cmd.Parameters.AddWithValue("@status", SnapshotJobStatus.Coalesced);
        cmd.Parameters.AddWithValue("@queued", SnapshotJobStatus.Queued);
        cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("@reason", $"coalesced by admission {replacedByAdmissionId}");
        cmd.Parameters.AddWithValue("@replacement", replacedByAdmissionId);
        cmd.Parameters.AddWithValue("@id", jobId);
        return cmd.ExecuteNonQuery() == 1;
    }

    /// <summary>
    /// Resets a job to <c>queued</c> so a subsequent ensure re-attempts it, clearing the stale
    /// snapshot pointer / owner / error / timing. Used when a previously TERMINAL result is no longer
    /// usable — a <c>complete</c>/<c>partial</c> job whose published snapshot was reclaimed by retention
    /// (its <c>snapshot_id</c> NULLed via <c>ON DELETE SET NULL</c>), or a run cancelled mid-flight — so
    /// the service regenerates it instead of reporting a phantom-complete (or a permanent failure) forever.
    /// </summary>
    public void Requeue(long jobId)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE snapshot_jobs
               SET status = @queued, snapshot_id = NULL, owner_token = NULL, last_error = NULL,
                   started_at = NULL, completed_at = NULL, updated_at = @now
             WHERE id = @id;
            """;
        cmd.Parameters.AddWithValue("@queued", SnapshotJobStatus.Queued);
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@id", jobId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Reconciles jobs left <c>running</c> by a worker that is no longer alive (criterion 2). On service
    /// restart the new writer holds a fresh lease token, so every <c>running</c> job whose
    /// <c>owner_token</c> is not <paramref name="liveOwnerToken"/> is reset to <c>queued</c> (owner
    /// cleared) to be re-attempted. Pass null to reconcile ALL running jobs (nothing is live yet).
    /// Returns the number of jobs reconciled.
    /// </summary>
    public int ReconcileOrphanedJobs(string? liveOwnerToken)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = liveOwnerToken is null
            ? """
              UPDATE snapshot_jobs SET status = @queued, owner_token = NULL, updated_at = @now
               WHERE status = @running;
              """
            : """
              UPDATE snapshot_jobs SET status = @queued, owner_token = NULL, updated_at = @now
               WHERE status = @running AND (owner_token IS NULL OR owner_token <> @owner);
              """;
        cmd.Parameters.AddWithValue("@queued", SnapshotJobStatus.Queued);
        cmd.Parameters.AddWithValue("@running", SnapshotJobStatus.Running);
        cmd.Parameters.AddWithValue("@now", now);
        if (liveOwnerToken is not null)
            cmd.Parameters.AddWithValue("@owner", liveOwnerToken);
        return cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Every <c>queued</c> job row with whether a newer job of the same repository and branch already ran (issue #327).
    /// Called at startup, when no job has a live turn, so each row returned is orphaned. The repository is matched on
    /// <see cref="RemoteUrlIdentity.Normalize"/>, so a spelling of its URL never hides a successor. "Ran" means a
    /// <c>complete</c>/<c>partial</c>/<c>failed</c>/<c>unsupported</c> job created after the queued one.
    /// </summary>
    public IReadOnlyList<(long JobId, bool Superseded)> FindQueuedJobs()
    {
        var newestRan = new Dictionary<(string, string), (long CreatedAt, long Id)>();
        using (var ran = connection.CreateCommand())
        {
            ran.CommandText = """
                SELECT repository_url, branch_name, created_at, id FROM snapshot_jobs
                WHERE branch_name IS NOT NULL AND status IN (@complete, @partial, @failed, @unsupported);
                """;
            ran.Parameters.AddWithValue("@complete", SnapshotJobStatus.Complete);
            ran.Parameters.AddWithValue("@partial", SnapshotJobStatus.Partial);
            ran.Parameters.AddWithValue("@failed", SnapshotJobStatus.Failed);
            ran.Parameters.AddWithValue("@unsupported", SnapshotJobStatus.Unsupported);
            using var reader = ran.ExecuteReader();
            while (reader.Read())
            {
                var key = (RemoteUrlIdentity.Normalize(reader.GetString(0)), reader.GetString(1));
                var value = (reader.GetInt64(2), reader.GetInt64(3));
                if (!newestRan.TryGetValue(key, out var current) || value.CompareTo(current) > 0)
                    newestRan[key] = value;
            }
        }

        var result = new List<(long, bool)>();
        using var queued = connection.CreateCommand();
        queued.CommandText = """
            SELECT id, repository_url, branch_name, created_at FROM snapshot_jobs
            WHERE status = @queued ORDER BY id;
            """;
        queued.Parameters.AddWithValue("@queued", SnapshotJobStatus.Queued);
        using var rows = queued.ExecuteReader();
        while (rows.Read())
        {
            var superseded = !rows.IsDBNull(2)
                && newestRan.TryGetValue((RemoteUrlIdentity.Normalize(rows.GetString(1)), rows.GetString(2)), out var newest)
                && (newest.CreatedAt, newest.Id).CompareTo((rows.GetInt64(3), rows.GetInt64(0))) > 0;
            result.Add((rows.GetInt64(0), superseded));
        }
        return result;
    }

    /// <summary>
    /// The <c>last_error</c> prefix of every row <see cref="SettleQueued"/> settles. The job metrics exclude such rows
    /// (they were never produced, so they are not outcomes); a requeue clears <c>last_error</c> and a result overwrites
    /// it, so a re-produced row stops matching.
    /// </summary>
    public const string StartupSettledReasonPrefix = "not produced:";

    /// <summary>
    /// The <c>last_error</c> prefix of an <c>unsupported</c> job whose checkout was provisioned but holds no solution
    /// (.sln/.slnx) file (issue #353). Grant listings read it to tell that cause from every other unsupported one.
    /// </summary>
    public const string NoSupportedCodePrefix = "no_supported_code: ";

    /// <summary>
    /// Like <see cref="NoSupportedCodePrefix"/>, for a request whose branch was the repository's default branch.
    /// Neither prefix starts with the other (<c>_</c> versus <c>:</c> after <c>no_supported_code</c>).
    /// </summary>
    public const string NoSupportedCodeDefaultBranchPrefix = "no_supported_code_default: ";

    /// <summary>
    /// The repository URLs (as the jobs recorded them) with an <c>unsupported</c> job for exactly this commit that ended
    /// for no supported code (issue #355): that head was evaluated and holds nothing to index.
    /// </summary>
    public IReadOnlyList<string> RepositoriesWithNoSupportedCodeAt(string commitSha)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT repository_url FROM snapshot_jobs
            WHERE commit_sha = @commit AND status = @unsupported
              AND (substr(last_error, 1, @len1) = @prefix1 OR substr(last_error, 1, @len2) = @prefix2);
            """;
        cmd.Parameters.AddWithValue("@commit", commitSha);
        cmd.Parameters.AddWithValue("@unsupported", SnapshotJobStatus.Unsupported);
        cmd.Parameters.AddWithValue("@len1", NoSupportedCodePrefix.Length);
        cmd.Parameters.AddWithValue("@prefix1", NoSupportedCodePrefix);
        cmd.Parameters.AddWithValue("@len2", NoSupportedCodeDefaultBranchPrefix.Length);
        cmd.Parameters.AddWithValue("@prefix2", NoSupportedCodeDefaultBranchPrefix);
        var urls = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            urls.Add(reader.GetString(0));
        return urls;
    }

    /// <summary>SQL predicate (on <c>snapshot_jobs</c>) true for a row that was NOT settled at startup.</summary>
    public const string NotStartupSettledSql =
        "(last_error IS NULL OR substr(last_error, 1, 13) <> 'not produced:')";

    /// <summary>
    /// Settles a still-<c>queued</c> job to <paramref name="status"/> (issue #327) with <paramref name="reason"/> as its
    /// <c>last_error</c>; a row that is no longer queued is left alone. Returns whether it settled.
    /// </summary>
    public bool SettleQueued(long jobId, string status, string reason)
    {
        // No timestamp is touched: settling is bookkeeping, not activity or an outcome. completed_at stays NULL and
        // updated_at/started_at keep their values, so repository activity (reclaim) and the rolling job metrics are
        // unchanged; the reason's StartupSettledReasonPrefix identifies the row for the all-time metrics.
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE snapshot_jobs
               SET status = @status, snapshot_id = NULL, owner_token = NULL, last_error = @err
             WHERE id = @id AND status = @queued;
            """;
        cmd.Parameters.AddWithValue("@status", status);
        cmd.Parameters.AddWithValue("@err", reason);
        cmd.Parameters.AddWithValue("@id", jobId);
        cmd.Parameters.AddWithValue("@queued", SnapshotJobStatus.Queued);
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// Reconciles jobs a previous worker left in a PHANTOM terminal state (Phase 17 criterion 3): a job
    /// recorded <c>complete</c>/<c>partial</c> whose <c>snapshot_id</c> is now NULL (the published snapshot
    /// was reclaimed by retention via <c>ON DELETE SET NULL</c>, or a crash recorded the terminal status
    /// before the publish transaction committed and the pending snapshot was later abandoned) is reset to
    /// <c>queued</c> so a later ensure regenerates it, instead of reporting a phantom-complete forever. A
    /// terminal job that still points at a live snapshot is untouched (its usability is verified at
    /// ensure time). Returns the number of jobs reconciled.
    /// </summary>
    public int ReconcilePhantomTerminalJobs()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            UPDATE snapshot_jobs
               SET status = @queued, owner_token = NULL, last_error = NULL,
                   started_at = NULL, completed_at = NULL, updated_at = @now
             WHERE status IN (@complete, @partial) AND snapshot_id IS NULL;
            """;
        cmd.Parameters.AddWithValue("@queued", SnapshotJobStatus.Queued);
        cmd.Parameters.AddWithValue("@complete", SnapshotJobStatus.Complete);
        cmd.Parameters.AddWithValue("@partial", SnapshotJobStatus.Partial);
        cmd.Parameters.AddWithValue("@now", now);
        return cmd.ExecuteNonQuery();
    }

    /// <summary>Clears any prior diagnostics for a job, then records the supplied set (idempotent per attempt).</summary>
    public void ReplaceDiagnostics(long jobId, IEnumerable<SnapshotJobDiagnostic> diagnostics)
    {
        using (var del = connection.CreateCommand())
        {
            del.CommandText = "DELETE FROM snapshot_job_diagnostics WHERE job_id = @id;";
            del.Parameters.AddWithValue("@id", jobId);
            del.ExecuteNonQuery();
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var d in diagnostics)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO snapshot_job_diagnostics
                    (job_id, project_canonical_id, project_path, severity, code, message, created_at)
                VALUES (@job, @canon, @path, @sev, @code, @msg, @now);
                """;
            cmd.Parameters.AddWithValue("@job", jobId);
            cmd.Parameters.AddWithValue("@canon", (object?)d.ProjectCanonicalId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@path", (object?)d.ProjectPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@sev", d.Severity);
            cmd.Parameters.AddWithValue("@code", (object?)d.Code ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@msg", d.Message);
            cmd.Parameters.AddWithValue("@now", now);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Records a job's phase timings (issue #267) as an opaque JSON document, replacing any earlier attempt's.
    /// Job telemetry only (<c>snapshot_job_timings</c>, an identity-neutral table).
    /// </summary>
    public void ReplaceTimings(long jobId, string timingsJson)
    {
        ArgumentException.ThrowIfNullOrEmpty(timingsJson);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            INSERT INTO snapshot_job_timings (job_id, recorded_at, timings_json)
            VALUES (@job, @now, @json)
            ON CONFLICT(job_id) DO UPDATE SET recorded_at = excluded.recorded_at, timings_json = excluded.timings_json;
            """;
        cmd.Parameters.AddWithValue("@job", jobId);
        cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        cmd.Parameters.AddWithValue("@json", timingsJson);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// How long an unconsumed branch-advance handover (issue #273) is kept: a successor retried later than this no longer
    /// resolves it. A handover is otherwise consumed when its branch's head next moves (<see cref="SnapshotStore"/>).
    /// </summary>
    public static readonly TimeSpan HandoverRetention = TimeSpan.FromDays(30);

    /// <summary>
    /// Records that the ensure of <paramref name="coalescedCommit"/> on <paramref name="branchName"/> was coalesced (issue
    /// #273): it never moves the branch head, so an ensure expecting it as the head must expect
    /// <paramref name="expectedHeadCommit"/> instead, until the branch head next moves. Only the ensure of
    /// <paramref name="successorCommit"/>, which superseded it, resolves it. <paramref name="repositoryKey"/> is the
    /// normalized repository URL. Replaces an earlier record for the same commit, and drops records older than
    /// <see cref="HandoverRetention"/>.
    /// </summary>
    public void RecordHandover(
        string repositoryKey, string branchName, string coalescedCommit, string expectedHeadCommit, string successorCommit)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            DELETE FROM branch_advance_handovers WHERE recorded_at < @cutoff;
            INSERT INTO branch_advance_handovers
                (repository_key, branch_name, coalesced_commit, expected_head_commit, successor_commit, recorded_at)
            VALUES (@repo, @branch, @commit, @expected, @successor, @now)
            ON CONFLICT(repository_key, branch_name, coalesced_commit) DO UPDATE SET
                expected_head_commit = excluded.expected_head_commit,
                successor_commit = excluded.successor_commit,
                recorded_at = excluded.recorded_at;
            """;
        cmd.Parameters.AddWithValue("@cutoff", now - (long)HandoverRetention.TotalMilliseconds);
        cmd.Parameters.AddWithValue("@repo", repositoryKey);
        cmd.Parameters.AddWithValue("@branch", branchName);
        cmd.Parameters.AddWithValue("@commit", coalescedCommit.ToLowerInvariant());
        cmd.Parameters.AddWithValue("@expected", expectedHeadCommit);
        cmd.Parameters.AddWithValue("@successor", successorCommit.ToLowerInvariant());
        cmd.Parameters.AddWithValue("@now", now);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// The head commit the ensure of <paramref name="successorCommit"/>, expecting <paramref name="commit"/> on the branch,
    /// must expect instead, because <paramref name="commit"/>'s ensure was coalesced there in its favour and the head has
    /// not moved since (issue #273); null otherwise.
    /// </summary>
    public string? GetHandover(string repositoryKey, string branchName, string commit, string successorCommit)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT expected_head_commit FROM branch_advance_handovers
            WHERE repository_key = @repo AND branch_name = @branch AND coalesced_commit = @commit
              AND successor_commit = @successor;
            """;
        cmd.Parameters.AddWithValue("@successor", successorCommit.ToLowerInvariant());
        cmd.Parameters.AddWithValue("@repo", repositoryKey);
        cmd.Parameters.AddWithValue("@branch", branchName);
        cmd.Parameters.AddWithValue("@commit", commit.ToLowerInvariant());
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>
    /// True when a job for the branch (any status) was created, updated or completed at or after <paramref name="sinceUnixMs"/>
    /// (issue #338: an ensure of the branch that ran after the upstream listing that called it deleted). Read-only;
    /// repository URLs are compared with <see cref="RemoteUrlIdentity"/>.
    /// </summary>
    public bool HasBranchActivitySince(string repositoryKey, string branch, long sinceUnixMs)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT repository_url FROM snapshot_jobs
            WHERE branch_name = @branch
              AND (created_at >= @since OR updated_at >= @since OR COALESCE(completed_at, 0) >= @since);
            """;
        cmd.Parameters.AddWithValue("@branch", branch);
        cmd.Parameters.AddWithValue("@since", sinceUnixMs);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            if (string.Equals(RemoteUrlIdentity.Normalize(reader.GetString(0)), repositoryKey, StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>
    /// The branches with work still pending against them (issue #299), as (normalized repository URL, branch name): a
    /// queued or running job that names the branch. The idle-branch rule never retires one of them. A branch-advance
    /// handover (issue #273) is pending work only while its successor's job is queued or running, and that job names the
    /// branch, so it is already covered here: a handover row alone, left by a head that never moved, is not (issue #401).
    /// Read-only; repository URLs are normalized with <see cref="RemoteUrlIdentity"/>.
    /// Set <paramref name="includeQueued"/> false for healing: queued work must not indefinitely block pointer repair.
    /// </summary>
    public HashSet<(string RepositoryKey, string Branch)> BranchesWithPendingWork(bool includeQueued = true)
    {
        var result = new HashSet<(string, string)>();
        using (var jobs = connection.CreateCommand())
        {
            jobs.CommandText = """
                SELECT repository_url, branch_name FROM snapshot_jobs
                WHERE branch_name IS NOT NULL AND (status = @running OR (@include_queued = 1 AND status = @queued));
                """;
            jobs.Parameters.AddWithValue("@queued", SnapshotJobStatus.Queued);
            jobs.Parameters.AddWithValue("@running", SnapshotJobStatus.Running);
            jobs.Parameters.AddWithValue("@include_queued", includeQueued ? 1 : 0);
            using var reader = jobs.ExecuteReader();
            while (reader.Read())
                result.Add((RemoteUrlIdentity.Normalize(reader.GetString(0)), reader.GetString(1)));
        }
        return result;
    }

    /// <summary>
    /// The newest job <c>created_at</c> (any status) per (normalized repository URL, branch) for jobs that name a branch:
    /// the branch's last push activity, which a stuck pointer's <c>updated_at</c> does not show. One read-only query;
    /// job rows may spell the URL differently, so the key is <see cref="RemoteUrlIdentity.Normalize"/>d here.
    /// </summary>
    public Dictionary<(string RepositoryKey, string Branch), long> LatestJobCreatedAtByBranch()
    {
        var result = new Dictionary<(string, string), long>();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT repository_url, branch_name, MAX(created_at) FROM snapshot_jobs
            WHERE branch_name IS NOT NULL
            GROUP BY repository_url, branch_name;
            """;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var key = (RemoteUrlIdentity.Normalize(reader.GetString(0)), reader.GetString(1));
            var createdAt = reader.GetInt64(2);
            if (!result.TryGetValue(key, out var existing) || createdAt > existing)
                result[key] = createdAt;
        }
        return result;
    }

    /// <summary>
    /// Deletes the branch-advance handovers (issue #273) whose branch has no pointer row, except those of a branch in
    /// <paramref name="protectedBranches"/> (normalized repository URL, branch name; one with work pending or admitted:
    /// a successor retried for a branch not created yet still resolves its handover). Issue #401. Returns how many rows
    /// went. Runs on the caller's connection and transaction; a catalog below migration 029 has none.
    /// </summary>
    public int PruneOrphanHandovers(IReadOnlySet<(string RepositoryKey, string Branch)> protectedBranches) =>
        DeleteOrphanHandovers(protectedBranches, delete: true);

    /// <summary>The number of rows <see cref="PruneOrphanHandovers"/> would delete. Read-only.</summary>
    public int CountOrphanHandovers(IReadOnlySet<(string RepositoryKey, string Branch)> protectedBranches) =>
        DeleteOrphanHandovers(protectedBranches, delete: false);

    private int DeleteOrphanHandovers(IReadOnlySet<(string RepositoryKey, string Branch)> protectedBranches, bool delete)
    {
        using (var probe = connection.CreateCommand())
        {
            probe.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'branch_advance_handovers');";
            if (probe.ExecuteScalar() is not long exists || exists == 0)
                return 0;
        }
        var live = new HashSet<(string, string)>();
        using (var branches = connection.CreateCommand())
        {
            branches.CommandText = "SELECT r.remote_url, b.name FROM branches b JOIN repositories r ON r.id = b.repository_id;";
            using var reader = branches.ExecuteReader();
            while (reader.Read())
                live.Add((RemoteUrlIdentity.Normalize(reader.GetString(0)), reader.GetString(1)));
        }
        var orphans = new List<(string Repository, string Branch)>();
        using (var handovers = connection.CreateCommand())
        {
            handovers.CommandText = "SELECT DISTINCT repository_key, branch_name FROM branch_advance_handovers;";
            using var reader = handovers.ExecuteReader();
            while (reader.Read())
            {
                var key = (reader.GetString(0), reader.GetString(1));
                if (!live.Contains(key) && !protectedBranches.Contains(key))
                    orphans.Add(key);
            }
        }
        var count = 0;
        foreach (var (repository, branch) in orphans)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = delete
                ? "DELETE FROM branch_advance_handovers WHERE repository_key = @repo AND branch_name = @branch;"
                : "SELECT COUNT(*) FROM branch_advance_handovers WHERE repository_key = @repo AND branch_name = @branch;";
            cmd.Parameters.AddWithValue("@repo", repository);
            cmd.Parameters.AddWithValue("@branch", branch);
            count += delete ? cmd.ExecuteNonQuery() : (int)(long)cmd.ExecuteScalar()!;
        }
        return count;
    }

    /// <summary>A job's recorded timings JSON (issue #267), or null when none was recorded.</summary>
    public string? GetTimings(long jobId)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT timings_json FROM snapshot_job_timings WHERE job_id = @id;";
        cmd.Parameters.AddWithValue("@id", jobId);
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>The timings JSON of the most recently recorded jobs (issue #267), newest first, at most <paramref name="limit"/>.</summary>
    public IReadOnlyList<string> RecentTimings(int limit)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT timings_json FROM snapshot_job_timings
            ORDER BY recorded_at DESC, job_id DESC
            LIMIT @limit;
            """;
        cmd.Parameters.AddWithValue("@limit", Math.Max(0, limit));
        var rows = new List<string>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            rows.Add(reader.GetString(0));
        return rows;
    }

    /// <summary>
    /// The timings of the most recently recorded completed (<c>complete</c> or <c>partial</c>) jobs of a repository (issue
    /// #288), newest first, at most <paramref name="limit"/>: (branch name, timings JSON). The repository is matched on
    /// <see cref="RemoteUrlIdentity.Normalize"/>, so a spelling of its URL never hides its history. A job that is still
    /// queued or running, or that failed, is never returned. Read-only.
    /// </summary>
    public IReadOnlyList<(string? BranchName, string TimingsJson)> RecentCompletedTimingsOfRepository(
        string repositoryUrl, int limit)
    {
        var key = RemoteUrlIdentity.Normalize(repositoryUrl);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT j.repository_url, j.branch_name, t.timings_json
            FROM snapshot_job_timings t
            JOIN snapshot_jobs j ON j.id = t.job_id
            WHERE j.status IN (@complete, @partial)
            ORDER BY t.recorded_at DESC, t.job_id DESC;
            """;
        cmd.Parameters.AddWithValue("@complete", SnapshotJobStatus.Complete);
        cmd.Parameters.AddWithValue("@partial", SnapshotJobStatus.Partial);
        var rows = new List<(string?, string)>();
        using var reader = cmd.ExecuteReader();
        // Bounded scan: a repository with no recent history costs at most this many rows.
        for (var scanned = 0; rows.Count < limit && scanned < 2000 && reader.Read(); scanned++)
        {
            if (RemoteUrlIdentity.Normalize(reader.GetString(0)) == key)
                rows.Add((reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2)));
        }
        return rows;
    }

    public IReadOnlyList<SnapshotJobDiagnostic> GetDiagnostics(long jobId)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT job_id, project_canonical_id, project_path, severity, code, message, created_at
            FROM snapshot_job_diagnostics
            WHERE job_id = @id
            ORDER BY id;
            """;
        cmd.Parameters.AddWithValue("@id", jobId);
        var rows = new List<SnapshotJobDiagnostic>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            rows.Add(new SnapshotJobDiagnostic
            {
                JobId = reader.GetInt64(0),
                ProjectCanonicalId = reader.IsDBNull(1) ? null : reader.GetString(1),
                ProjectPath = reader.IsDBNull(2) ? null : reader.GetString(2),
                Severity = reader.GetString(3),
                Code = reader.IsDBNull(4) ? null : reader.GetString(4),
                Message = reader.GetString(5),
                CreatedAt = reader.GetInt64(6)
            });
        return rows;
    }

    private const string SelectJob = """
        SELECT id, identity_hash, repository_url, commit_sha, branch_name, status, snapshot_id,
               owner_token, attempts, created_at, updated_at, started_at, completed_at, last_error,
               replaced_by_admission_id
        FROM snapshot_jobs
        """;

    private static SnapshotJobRow ReadJob(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        IdentityHash = reader.GetString(1),
        RepositoryUrl = reader.GetString(2),
        CommitSha = reader.GetString(3),
        BranchName = reader.IsDBNull(4) ? null : reader.GetString(4),
        Status = reader.GetString(5),
        SnapshotId = reader.IsDBNull(6) ? null : reader.GetInt64(6),
        OwnerToken = reader.IsDBNull(7) ? null : reader.GetString(7),
        Attempts = reader.GetInt32(8),
        CreatedAt = reader.GetInt64(9),
        UpdatedAt = reader.GetInt64(10),
        StartedAt = reader.IsDBNull(11) ? null : reader.GetInt64(11),
        CompletedAt = reader.IsDBNull(12) ? null : reader.GetInt64(12),
        LastError = reader.IsDBNull(13) ? null : reader.GetString(13),
        ReplacedByAdmissionId = reader.IsDBNull(14) ? null : reader.GetString(14)
    };
}

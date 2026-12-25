using Microsoft.Data.Sqlite;
using Sextant.Service.Grants;
using Sextant.Store;

namespace Sextant.Service;

// Issue #489: an optional per-repository minimum time between two production starts of one branch. The check runs on the
// writer turn, just before a production would start, so an attach is never held back. What waits is always the newest
// refresh at the branch tail: it indexes the head GitHub reports when it runs, so the wait ends at the newest head
// (rules 1 and 2), and the requests in front of it are settled `coalesced` with its admission id (rule 4). The due time
// is the refresh's durable next_attempt_at, with last_error `index_interval`, so the existing wakes and restart replay
// apply. Every admission that replaces a waiting refresh inherits its due time, so pushes never postpone it.
public sealed partial class SnapshotService
{
    private sealed record IndexIntervalDeferral(string AdmissionId, long DueAt, IReadOnlyList<BranchIntent> Replaced);

    // At most half the queued-request maximum age, so waiting can never make a request expire.
    private long? IndexIntervalMilliseconds(string repositoryUrl)
    {
        if (_options.RepositoryIndexIntervals.Count == 0
            || !_options.RepositoryIndexIntervals.TryGetValue(RepositoryGrantKey.Of(repositoryUrl), out var interval)
            || interval <= TimeSpan.Zero)
            return null;
        return (long)Math.Min(interval.TotalMilliseconds, _options.QueuedEnsureMaxAge.TotalMilliseconds / 2);
    }

    /// <summary>
    /// Holds back the production <paramref name="current"/> (the branch head, on its writer turn) is about to start, when
    /// the branch's last published production started less than the interval ago. Null when it may start now.
    /// <paramref name="claimTurn"/> is the claim a refresh holds; it is returned in the same transaction.
    /// </summary>
    private IndexIntervalDeferral? TryDeferForIndexInterval(
        BranchIntent current, string repositoryUrl, string hash, string? claimTurn)
    {
        if (IndexIntervalMilliseconds(repositoryUrl) is not long interval
            || !CanReplaceIntent(current) || !StartsFreshProduction(hash))
            return null;

        var deferral = GrantWrite<IndexIntervalDeferral?>(conn =>
        {
            var intents = new BranchIntentStore(conn);
            var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
            var later = intents.ListUnsettledAfter(current.RepositoryId, current.Branch, current.Id);
            // A retirement, deletion or pinned request behind this one may not be held up, and may not overtake it
            // (rule 3), so nothing in front of it waits. A retrying ensure keeps its own schedule.
            if (!later.All(intent => BranchIntentStore.IsReplaceable(intent, CanReplaceIntent))
                || (current.Kind == "ensure" && !BranchIntentStore.IsReplaceable(current, CanReplaceIntent)))
                return null;
            var target = later.Count > 0 ? later[^1] : current;
            if (target is not { Kind: "refresh", AdmissionId: { } targetAdmission })
                return null;
            if (!HasPublishedSnapshot(conn, current.RepositoryId, current.Branch)
                || new SnapshotJobStore(conn).LastPublishedProductionStart(repositoryUrl, current.Branch) is not long started)
                return null;

            // The first due time stands, even when a pinned production ran during the wait: work that waited it out (itself,
            // or through the work it replaced) runs now. A due time that a production has since followed is used up. A
            // claimed refresh keeps the due time it was claimed with.
            started = Math.Min(started, now);
            var due = started + interval;
            foreach (var waiting in later.Append(current with { State = "pending" }))
                if (waiting.IsIntervalDeferred && waiting.NextAttemptAt > started)
                    due = Math.Min(due, waiting.NextAttemptAt.Value);
            if (due <= now)
                return null;

            // A claimed refresh is returned first, so only pending, unclaimed work is ever replaced (rule 2).
            if (current.Kind == "refresh")
                DeferRefresh(conn, current, claimTurn, due);
            IReadOnlyList<BranchIntent> replaced = [];
            if (target.Id != current.Id)
            {
                replaced = intents.CoalesceTailBefore(
                    current.RepositoryId, current.Branch, target.Id, targetAdmission, now, CanReplaceIntent);
                if (replaced.All(intent => intent.Id != current.Id))
                    throw new InvalidOperationException($"Branch intent {current.Id} could not be replaced by {target.Id}.");
                SettleCoalescedIntents(conn, replaced, targetAdmission);
                DeferRefresh(conn, target, null, due);
            }
            return new IndexIntervalDeferral(targetAdmission, due, replaced);
        }, synchronizeQueuedMetrics: true);

        if (deferral is null)
            return null;
        Log($"branch_index_deferred admission_id={deferral.AdmissionId} due_at={deferral.DueAt} " +
            $"reason={BranchIntentStore.IndexIntervalReason} coalesced={deferral.Replaced.Count}");
        AfterIntentsCoalesced(deferral.Replaced);
        WakeBranchIntent(current.RepositoryId, current.Branch);
        ScheduleIntentRetryAt(deferral.DueAt);
        SchedulePendingRefreshes();
        ProgressForTesting?.Invoke();
        return deferral;
    }

    private void DeferRefresh(SqliteConnection conn, BranchIntent refresh, string? claimTurn, long due)
    {
        if (!new BranchIntentStore(conn).DeferForIndexInterval(refresh.Id, claimTurn, due)
            || !new PendingRefreshStore(conn).DeferForIndexInterval(refresh.AdmissionId!, _refreshTurnId, due))
            throw new InvalidOperationException($"Refresh intent {refresh.Id} could not be deferred.");
    }

    // False when the identity attaches or is re-selected without a worker run, and for the retry of an identity whose last
    // production failed, was cancelled or was requeued: that one keeps the ordinary backoff (rule 7).
    private bool StartsFreshProduction(string hash)
    {
        var jobs = new SnapshotJobStore(_conn);
        var snapshots = new SnapshotStore(_conn);
        if (jobs.GetJobByIdentity(hash) is { } job
            && (job.Status is SnapshotJobStatus.Failed or SnapshotJobStatus.Cancelled or SnapshotJobStatus.Unsupported
                || (job.Attempts > 0 && job.Status is SnapshotJobStatus.Queued or SnapshotJobStatus.Running)
                || (job.Status is SnapshotJobStatus.Complete or SnapshotJobStatus.Partial
                    && TerminalResultUsable(job, hash, snapshots, jobs))))
            return false;
        return snapshots.GetByIdentityHash(hash) is not { } published
            || (published.Status != SnapshotStatus.Complete && !snapshots.IsReselectable(published.Id));
    }

    private static bool HasPublishedSnapshot(SqliteConnection conn, long repositoryId, string branch)
    {
        var snapshots = new SnapshotStore(conn);
        return snapshots.GetBranch(repositoryId, branch)?.SnapshotId is long id
            && snapshots.GetById(id) is { Status: SnapshotStatus.Complete, PublishedAt: not null };
    }

    // The refresh that now stands at the tail inherits the earliest due time of the waiting work it replaces.
    private void CarryIndexInterval(SqliteConnection conn, IReadOnlyList<BranchIntent> replaced, long? refreshId)
    {
        var due = replaced
            .Where(intent => intent.NextAttemptAt is not null && intent.LastError == BranchIntentStore.IndexIntervalReason)
            .Min(intent => intent.NextAttemptAt);
        if (due is long inherited && refreshId is long id
            && new BranchIntentStore(conn).Get(id) is { State: "pending", Kind: "refresh" } refresh)
            DeferRefresh(conn, refresh, null, inherited);
    }

    // Makes the branch's waiting work due now. The caller schedules it after the commit.
    private void EndIndexInterval(SqliteConnection conn, long repositoryId, string branch, long now)
    {
        foreach (var waiting in new BranchIntentStore(conn).ListUnsettledAfter(repositoryId, branch, 0))
            if (waiting.IsIntervalDeferred && waiting.NextAttemptAt > now)
                DeferRefresh(conn, waiting, null, now);
    }

    // Startup: due times survive the restart, except that a removed or shortened setting takes effect at once.
    private int ApplyIndexIntervalSettings(SqliteConnection conn)
    {
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var changed = 0;
        foreach (var waiting in new BranchIntentStore(conn).ListUnsettled().Where(intent => intent.IsIntervalDeferred))
        {
            var url = new SnapshotStore(conn).GetRepositoryRemoteUrl(waiting.RepositoryId);
            var latest = now + (url is null ? 0 : IndexIntervalMilliseconds(url) ?? 0);
            if (waiting.NextAttemptAt <= latest)
                continue;
            DeferRefresh(conn, waiting, null, latest);
            changed++;
        }
        return changed;
    }

    // After the commit that replaced them: counts each, and wakes a replaced refresh's sleeping turn so its caller learns it.
    private void AfterIntentsCoalesced(IReadOnlyList<BranchIntent> replaced)
    {
        foreach (var intent in replaced)
        {
            _metrics.RecordBranchIntentCoalesced(intent.Kind);
            if (intent is not { Kind: "refresh", AdmissionId: { } admissionId })
                continue;
            lock (_inFlightLock)
                if (_refreshRetryWakeups.TryGetValue(admissionId, out var wakeup))
                    wakeup.TrySetResult();
        }
    }
}

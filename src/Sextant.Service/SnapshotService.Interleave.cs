using System.Diagnostics;
using Sextant.Store;

namespace Sextant.Service;

public sealed partial class SnapshotService
{
    // The scheduled pass lends its mutable plan only while waiting for the gate or between
    // passes. Cancellation of a waiter must also wait for an in-flight borrower to finish.
    private readonly object _planLock = new();
    private RetentionPlan? _readyPlan;

    private void OfferPlan(RetentionPlan? plan)
    {
        if (plan is not { RemainingSnapshots: > 0 }) return;
        lock (_planLock) _readyPlan = plan;
    }

    private RetentionPlan? TakePlan()
    {
        lock (_planLock)
        {
            var plan = _readyPlan;
            _readyPlan = null;
            return plan;
        }
    }

    private void InterleaveRetention(Task turn)
    {
        var policy = _options.Maintenance;
        if (!policy.ScheduledRetention || policy.RetentionInterleaveSeconds <= 0 || _lifetime.IsCancellationRequested) return;
        lock (_planLock)
        {
            if (_readyPlan is not { RemainingSnapshots: > 0 } plan) return;
            using var owner = EnterWriterTurn(turn);
            var limit = TimeSpan.FromSeconds(Math.Min(policy.RetentionInterleaveSeconds, MaintenancePolicy.MaxRetentionBurstSeconds));
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            deadline.CancelAfter(limit);
            var watch = Stopwatch.StartNew();
            var total = new RetentionReport { DryRun = false };
            var reason = "complete";
            try
            {
                EnsureLeaseHeld();
                var store = new RetentionService(_conn, _options.Retention) { WriteLockTracker = _writeLocks };
                plan.ResumeSweep();
                var tail = false;
                var tailEnd = TimeSpan.Zero;
                while (plan.RemainingSnapshots > 0)
                {
                    var left = limit - watch.Elapsed;
                    if (left <= TimeSpan.Zero) { reason = "deadline"; break; }
                    var batch = store.ExecuteBatch(plan, deadline.Token,
                        left < RetentionService.BatchTimeLimit ? left : RetentionService.BatchTimeLimit,
                        () =>
                        {
                            EnsureLeaseHeld();
                            if (store.ProjectOrSnapshotDeletedInBatch)
                                new AuditLogStore(_conn).Append(AuditAction.Retention, AuditOutcome.Complete,
                                    actor: "retention_interleave", detail: "execute_batch");
                        }, left, limit, enforceUnitStart: !SliceFitsAnotherChunk(left, total), tailOnly: tail);
                    total = RetentionService.Combine(total, batch);
                    if (total.Batches == 1 && batch.StopReason == null)
                    {
                        SweepBacklogTexts(store, deadline.Token, limit, ref total);
                        tailEnd = watch.Elapsed + limit / 10;
                        tail = plan.HasEarlyTail;
                    }
                    else tail = tail && plan.HasEarlyTail && watch.Elapsed < tailEnd;
                    foreach (var id in batch.OversizedSnapshotIds)
                        _oversizedToday[id] = _timeProvider.GetUtcNow().UtcDateTime.Date;
                    if (batch.StopReason is { } stop) { reason = stop; break; }
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { reason = "deadline"; }
            catch (Exception ex)
            {
                // Maintenance failure must not turn a published production into a failed request.
                reason = ex.GetType().Name;
                _readyPlan = null;
            }
            finally
            {
                if (plan.FileSweepCompleted) NoteScheduledSweepDone(files: true, texts: false);
                Log($"retention_interleave elapsed_ms={watch.ElapsedMilliseconds} batches={total.Batches} " +
                    $"snapshots_deleted={total.SnapshotsDeleted} projects_deleted={total.SnapshotProjectVersionsDeleted} " +
                    $"chunk_rows={total.ProjectChunkRowsDeleted} runs_deleted={total.Deleted.Count} api_deleted={total.ApiSnapshotsDeleted} " +
                    $"files_deleted={total.FileVersionsDeleted} texts_deleted={total.SourceTextsDeleted ?? 0} " +
                    $"stop={reason} left={plan.DescribeLeft()}");
            }
        }
    }

    /// <summary>
    /// Whether a slice still starts a deletion. A unit is one bounded chunk of rows (issue #252), so what must fit is
    /// twice the longest batch this slice has seen, not the 60 s hard cap of a unit: reserving that cap ended every
    /// 120 s slice at half its time (issue #485). A chunk cut by the slice's deadline rolls back alone.
    /// </summary>
    internal static bool SliceFitsAnotherChunk(TimeSpan left, RetentionReport soFar) =>
        soFar.SnapshotProjectVersionsDeleted + soFar.ProjectChunkRowsDeleted == 0
        || left >= TimeSpan.FromMilliseconds(Math.Max(
            RetentionService.BatchTimeLimit.TotalMilliseconds, 2 * soFar.MaxBatchWriterHoldMs));

    /// <summary>Test seam: the source-text share of a slice that still has a snapshot backlog.</summary>
    internal TimeSpan? BacklogTextShare { get; set; }

    internal void SweepBacklogTexts(RetentionService store, CancellationToken token, TimeSpan limit, ref RetentionReport report)
    {
        lock (_sweepDayGate)
            if (_sweepDayTextsDone || _sweepDayTextKeysOverShare) return;
        var share = BacklogTextShare ?? TimeSpan.FromTicks(Math.Min(limit.Ticks / 12, TimeSpan.FromSeconds(10).Ticks));
        var sweep = store.SweepSourceTexts(SourceTexts, token, share, share, _scheduledTextCursor);
        if (sweep.SourceTextCycleCompleted) NoteScheduledSweepDone(files: false, texts: true);
        // Do not keep retrying lookup preparation if it outlasts the share.
        if (sweep.StopReason == RetentionService.KeysBudgetStopReason)
            lock (_sweepDayGate) _sweepDayTextKeysOverShare = true;
        report = report with { EligibleTextsObserved = sweep.EligibleTextsObserved, SourceTextsDeleted = sweep.SourceTextsDeleted,
            SourceTextSweepAdvanced = sweep.SourceTextSweepAdvanced,
            SourceTextCycleCompleted = sweep.SourceTextCycleCompleted };
    }
}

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
                var tail = plan.HasEarlyTail;
                SweepBacklogTexts(store, deadline.Token, limit, ref total);
                var tailEnd = watch.Elapsed + limit / 10;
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
                        }, left, limit, enforceUnitStart: total.SnapshotProjectVersionsDeleted > 0, tailOnly: tail);
                    tail = tail && plan.HasEarlyTail && watch.Elapsed < tailEnd;
                    total = RetentionService.Combine(total, batch);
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

    private void SweepBacklogTexts(RetentionService store, CancellationToken token, TimeSpan limit, ref RetentionReport report)
    {
        lock (_sweepDayGate)
            if (_sweepDayTextsDone) return;
        var share = TimeSpan.FromTicks(Math.Min(limit.Ticks / 12, TimeSpan.FromSeconds(10).Ticks));
        var sweep = store.SweepSourceTexts(SourceTexts, token, share, share, _scheduledTextCursor);
        if (sweep.SourceTextCycleCompleted) NoteScheduledSweepDone(files: false, texts: true);
        report = report with { SourceTextsDeleted = sweep.SourceTextsDeleted, SourceTextSweepAdvanced = sweep.SourceTextSweepAdvanced,
            SourceTextCycleCompleted = sweep.SourceTextCycleCompleted };
    }
}

namespace Sextant.Service.Observability;

/// <summary>Thresholds the <see cref="AlertEvaluator"/> compares a <see cref="MetricsSnapshot"/> against.</summary>
public sealed record AlertThresholds
{
    /// <summary>Queue delay p95 (ms) above which a warning/critical queue-backup alert fires.</summary>
    public double QueueDelayP95WarnMs { get; init; } = 60_000;
    public double QueueDelayP95CritMs { get; init; } = 300_000;

    /// <summary>Terminal-job success rate below which a warning/critical low-success alert fires.</summary>
    public double SuccessRateWarn { get; init; } = 0.90;
    public double SuccessRateCrit { get; init; } = 0.50;

    /// <summary>Terminal-job completeness rate below which a warning/critical low-completeness alert fires.</summary>
    public double CompletenessRateWarn { get; init; } = 0.90;
    public double CompletenessRateCrit { get; init; } = 0.50;

    /// <summary>Queued-job depth (with no worker capacity) above which a worker-exhaustion alert fires.</summary>
    public long WorkerExhaustionQueueWarn { get; init; } = 1;

    /// <summary>Total storage (bytes) above which a warning/critical storage-pressure alert fires. 0 disables.</summary>
    public long StorageWarnBytes { get; init; } = 0;
    public long StorageCritBytes { get; init; } = 0;

    /// <summary>The minimum number of complete, partial or failed jobs before success/completeness-rate alerts are meaningful.</summary>
    public long SuccessRateMinSamples { get; init; } = 5;

    public static readonly AlertThresholds Default = new();
}

/// <summary>
/// Evaluates operational alerts over a <see cref="MetricsSnapshot"/> (criterion 5: alerts). Pure and
/// deterministic — no I/O — so the same snapshot always yields the same alerts, which is what the pilot
/// gate and the tests rely on. Fires on queue backup, low success/completeness, worker exhaustion, and
/// (when configured) storage pressure. Rate alerts require enough terminal samples; an empty list alone
/// does not prove completeness.
/// </summary>
public static class AlertEvaluator
{
    public static IReadOnlyList<Alert> Evaluate(MetricsSnapshot snapshot, AlertThresholds? thresholds = null)
    {
        var t = thresholds ?? AlertThresholds.Default;
        var alerts = new List<Alert>();

        if (snapshot.Storage.DataVolumeFreeRatio is double free && free < 0.15)
            alerts.Add(new Alert
            {
                Id = "data_volume_low",
                Level = free < 0.08 ? AlertLevel.Critical : AlertLevel.Warning,
                Message = $"Catalog volume has {free:P1} available."
            });

        // Queue backup: work is waiting far too long before a worker picks it up.
        var queueP95 = snapshot.QueueDelay.P95Ms;
        if (snapshot.QueueDelay.Count > 0)
        {
            if (queueP95 >= t.QueueDelayP95CritMs)
                alerts.Add(new Alert
                {
                    Id = "queue_delay_high",
                    Level = AlertLevel.Critical,
                    Message = $"Queue delay p95 {queueP95:F0}ms exceeds critical threshold {t.QueueDelayP95CritMs:F0}ms."
                });
            else if (queueP95 >= t.QueueDelayP95WarnMs)
                alerts.Add(new Alert
                {
                    Id = "queue_delay_high",
                    Level = AlertLevel.Warning,
                    Message = $"Queue delay p95 {queueP95:F0}ms exceeds warning threshold {t.QueueDelayP95WarnMs:F0}ms."
                });
        }

        // Low success: evaluated over the 24 h rolling window so it clears once an incident is fixed.
        // Partial snapshots still count as successfully published.
        var recentJobs = snapshot.RecentJobs;
        if (recentJobs.RateSampleCount >= Math.Max(1, t.SuccessRateMinSamples))
        {
            var success = recentJobs.SuccessRate!.Value;
            var window = $"across {recentJobs.RateSampleCount} jobs completed from " +
                         $"{recentJobs.WindowStartUnixMs} to {recentJobs.WindowEndUnixMs} Unix ms.";
            if (success < t.SuccessRateCrit)
                alerts.Add(new Alert
                {
                    Id = "low_success_rate",
                    Level = AlertLevel.Critical,
                    Message = $"Recent job success rate {success:P0} is below critical threshold " +
                              $"{t.SuccessRateCrit:P0} {window}"
                });
            else if (success < t.SuccessRateWarn)
                alerts.Add(new Alert
                {
                    Id = "low_success_rate",
                    Level = AlertLevel.Warning,
                    Message = $"Recent job success rate {success:P0} is below warning threshold " +
                              $"{t.SuccessRateWarn:P0} {window}"
                });
        }

        if (recentJobs.RateSampleCount >= Math.Max(1, t.SuccessRateMinSamples))
        {
            var completeness = recentJobs.CompletenessRate!.Value;
            if (completeness < t.CompletenessRateCrit)
                alerts.Add(new Alert
                {
                    Id = "low_completeness_rate",
                    Level = AlertLevel.Critical,
                    Message = $"Recent job completeness rate {completeness:P0} is below critical threshold " +
                              $"{t.CompletenessRateCrit:P0} across {recentJobs.RateSampleCount} jobs " +
                              $"completed from {recentJobs.WindowStartUnixMs} to {recentJobs.WindowEndUnixMs} Unix ms. " +
                              "Inspect coverage.reasons and the solutions config."
                });
            else if (completeness < t.CompletenessRateWarn)
                alerts.Add(new Alert
                {
                    Id = "low_completeness_rate",
                    Level = AlertLevel.Warning,
                    Message = $"Recent job completeness rate {completeness:P0} is below warning threshold " +
                              $"{t.CompletenessRateWarn:P0} across {recentJobs.RateSampleCount} jobs " +
                              $"completed from {recentJobs.WindowStartUnixMs} to {recentJobs.WindowEndUnixMs} Unix ms. " +
                              "Inspect coverage.reasons and the solutions config."
                });
        }

        // Worker exhaustion: jobs are queued but this node has no worker capacity to run them.
        if (!snapshot.WorkerCapacity.HasCapacity &&
            snapshot.WorkerCapacity.Queued >= t.WorkerExhaustionQueueWarn)
        {
            alerts.Add(new Alert
            {
                Id = "worker_exhaustion",
                Level = AlertLevel.Critical,
                Message = $"{snapshot.WorkerCapacity.Queued} job(s) queued but this node has no worker capacity."
            });
        }

        // Storage pressure (only when a budget is configured and every volume size has been measured).
        var total = snapshot.Storage.TotalBytes;
        var measured = snapshot.Storage.VolumesMeasured;
        if (measured && t.StorageCritBytes > 0 && total >= t.StorageCritBytes)
            alerts.Add(new Alert
            {
                Id = "storage_pressure",
                Level = AlertLevel.Critical,
                Message = $"Storage {total} bytes exceeds critical threshold {t.StorageCritBytes} bytes."
            });
        else if (measured && t.StorageWarnBytes > 0 && total >= t.StorageWarnBytes)
            alerts.Add(new Alert
            {
                Id = "storage_pressure",
                Level = AlertLevel.Warning,
                Message = $"Storage {total} bytes exceeds warning threshold {t.StorageWarnBytes} bytes."
            });

        return alerts;
    }
}

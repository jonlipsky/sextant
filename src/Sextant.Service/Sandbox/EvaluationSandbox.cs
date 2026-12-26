using System.Diagnostics;

namespace Sextant.Service.Sandbox;

/// <summary>
/// Runs untrusted repository evaluation under enforced resource + secret isolation (Phase 17, acceptance
/// criterion 2). Every service worker evaluation of an untrusted checkout — private or public — goes through
/// here. It enforces:
/// <list type="bullet">
///   <item>a wall-clock TIME budget (linked cancellation — a cooperative evaluation is aborted on breach);</item>
///   <item>a MEMORY ceiling (a watchdog samples the process working set; at the ceiling it first gives back memory
///   nobody uses, and cancels only an evaluation that still does not fit, issue #492);</item>
///   <item>SECRET isolation + FILESYSTEM redirection + OFFLINE toolchain via <see cref="SandboxedEnvironmentScope"/>;</item>
///   <item>FAIL-CLOSED filesystem confinement: the per-job scratch MUST be under the scratch root, and a persistent
///   package folder MUST be one repository's folder under the package cache root, else it refuses to run.</item>
/// </list>
/// Enforcement boundary — read this before hosting untrusted code. This sandbox is DEFENSE IN DEPTH, NOT a
/// hard security boundary. The untrusted work (MSBuild evaluation: imported targets, SDK resolvers, inline
/// <c>UsingTask</c>/<c>Exec</c> tasks) runs IN-PROCESS, so a hostile project CAN still: read/write arbitrary
/// filesystem paths the worker user can reach, spawn child processes, open network sockets, and ignore the
/// cooperative cancellation (a tight native loop never observes the token). The memory ceiling is a
/// watchdog-driven cooperative abort, not an OS hard cap; the offline posture is best-effort environment,
/// not a kernel network block. What it DOES buy: a bounded time/memory budget that stops a runaway or
/// merely-greedy evaluation, secret scrubbing so credentials are not in the evaluation's environment, and
/// fail-closed scratch confinement so a published snapshot can never be corrupted by evaluation.
/// <para>
/// Therefore: DO NOT host untrusted third-party repositories in multi-tenant production on this in-process
/// tier. It is adequate for local/single-node use and for explicitly-onboarded, trusted PILOT repositories.
/// True OS-hard isolation (job object / cgroup + rlimits + network namespace / sandbox-exec, over an
/// out-of-process evaluator) is tracked as issue #76 and is a documented precondition for untrusted
/// multi-tenant production (wired into the security runbook + pilot exit criteria). When the sandbox itself
/// cannot honor its confinement invariant (scratch not under the scratch root) it FAILS CLOSED — it refuses
/// to evaluate rather than silently running unconfined.
/// </para>
/// </summary>
public sealed class EvaluationSandbox(SandboxPolicy policy, ServicePaths paths, Action<string>? log = null) : IEvaluationSandbox
{
    /// <summary>
    /// What a reclaim must leave free below the memory budget for the evaluation to go on, as a fraction of the
    /// budget. Without it an evaluation whose live memory sits just under the budget would be paused by a reclaim
    /// at nearly every sample.
    /// </summary>
    internal const double ReclaimHeadroom = 0.1;

    public SandboxPolicy Policy => policy;

    /// <summary>The process working set the watchdog compares with the budget; replaced by tests.</summary>
    internal Func<long> WorkingSet { get; set; } = CurrentWorkingSet;

    /// <summary>Gives unused memory back before the watchdog decides to abort; replaced by tests.</summary>
    internal Func<JobMemoryReclaimer.Result> Reclaim { get; set; } = JobMemoryReclaimer.Reclaim;

    public TimeSpan? TimeBudget => policy.Enabled && policy.TimeBudget > TimeSpan.Zero ? policy.TimeBudget : null;

    public string? BudgetPolicyToken => EvaluationBudgetPolicy.Token(policy);

    public async Task<T> RunAsync<T>(
        string checkoutDir, string scratchDir, string? packagesDir, Func<CancellationToken, Task<T>> evaluate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(evaluate);

        if (!policy.Enabled)
            return await evaluate(cancellationToken).ConfigureAwait(false);

        // FAIL-CLOSED filesystem confinement: untrusted evaluation may only WRITE into per-job scratch, which
        // is separate from and unreachable by the persistent volumes (a published snapshot can never be
        // corrupted by evaluation). If scratch is not genuinely under the scratch root we refuse to run.
        if (string.IsNullOrEmpty(scratchDir) || !paths.IsScratch(scratchDir))
            throw new SandboxViolationException(
                $"refusing to evaluate: sandbox scratch '{scratchDir}' is not under the service scratch root.");

        // The one persistent location evaluation may write (issue #272): ONE repository's package folder on the
        // cache volume, never another volume or the package root itself.
        if (packagesDir is not null && !paths.IsPackageCacheDirectory(packagesDir))
            throw new SandboxViolationException(
                $"refusing to evaluate: package folder '{packagesDir}' is not a repository folder under the package cache root.");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (policy.TimeBudget > TimeSpan.Zero)
            linked.CancelAfter(policy.TimeBudget);

        var breach = SandboxBreach.None;
        using var watchdog = StartMemoryWatchdog(linked, () => breach = SandboxBreach.Memory);
        using var environment = new SandboxedEnvironmentScope(policy, scratchDir, packagesDir);

        try
        {
            return await evaluate(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The sandbox — not the caller — cancelled: a budget was exceeded. Distinguish memory (watchdog
            // tripped) from time (deadline elapsed) for the diagnostic; either way the job fails and never
            // publishes. The policy token lets the service retry it once the policy changes (issue #245).
            var kind = breach == SandboxBreach.Memory ? "memory" : "time";
            log?.Invoke($"sandbox aborted untrusted evaluation of '{checkoutDir}': {kind} budget exceeded.");
            throw new SandboxLimitExceededException(
                $"untrusted repository evaluation exceeded its {kind} budget and was aborted.")
            {
                Kind = kind,
                PolicyToken = EvaluationBudgetPolicy.Token(policy),
            };
        }
    }

    private IDisposable StartMemoryWatchdog(CancellationTokenSource linked, Action onBreach)
    {
        if (policy.MemoryBudgetBytes <= 0)
            return NoopDisposable.Instance;

        var interval = policy.SampleInterval > TimeSpan.Zero ? policy.SampleInterval : TimeSpan.FromSeconds(2);
        var sampling = 0;
        var timer = new Timer(_ =>
        {
            // A reclaim outlasts the sample interval; the samples that come due meanwhile must not start another.
            if (Interlocked.Exchange(ref sampling, 1) != 0)
                return;
            try
            {
                if (!linked.IsCancellationRequested && !FitsMemoryBudget())
                {
                    onBreach();
                    linked.Cancel();
                }
            }
            catch
            {
                // Sampling failure must not crash the watchdog thread; the time budget still bounds the run.
            }
            finally
            {
                Volatile.Write(ref sampling, 0);
            }
        }, null, interval, interval);
        return timer;
    }

    /// <summary>
    /// Whether the evaluation may go on (issue #492). The working set also counts memory nobody uses: garbage the
    /// runtime has not collected (it sizes its heap from the container's limit, not from this budget) and pages the
    /// native allocator keeps after a free. So a working set at the budget is reclaimed and measured again, and only
    /// what is left decides. The reclaim pauses the process for a few seconds, which costs far less than the job.
    /// </summary>
    private bool FitsMemoryBudget()
    {
        var budget = policy.MemoryBudgetBytes;
        var before = WorkingSet();
        if (before < budget)
            return true;

        var reclaimed = Reclaim();
        var after = WorkingSet();
        var fits = after < budget * (1 - ReclaimHeadroom);
        log?.Invoke(
            $"sandbox memory budget of {Mib(budget)} MiB reached: reclaimed in {reclaimed.Elapsed.TotalMilliseconds:F0} ms " +
            $"(working set {Mib(before)} -> {Mib(after)} MiB, managed heap {Mib(reclaimed.HeapAfter)} MiB; " +
            $"{reclaimed.PhaseSummary}); {(fits ? "the evaluation continues" : "too little was freed, aborting")}.");
        return fits;
    }

    private static long Mib(long bytes) => bytes >> 20;

    private static long CurrentWorkingSet()
    {
        using var process = Process.GetCurrentProcess();
        return process.WorkingSet64;
    }

    private enum SandboxBreach { None, Memory }

    private sealed class NoopDisposable : IDisposable
    {
        public static NoopDisposable Instance { get; } = new();
        public void Dispose() { }
    }
}

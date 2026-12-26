using Sextant.Core;
using Sextant.Core.Platform;
using Sextant.Indexer;
using Sextant.Service;
using Sextant.Service.Sandbox;
using Sextant.Store;

namespace Sextant.Service.Tests;

/// <summary>
/// Phase 17 / criterion 2 — enforced resource + secret isolation for untrusted repository evaluation. These
/// are hermetic: they drive <see cref="EvaluationSandbox"/> with a trivial evaluate delegate (no real
/// MSBuild), assert budgets abort the evaluation, secrets are scrubbed and restored, toolchain scratch is
/// redirected into the per-job scratch, scratch outside the scratch root is refused fail-closed, and — via a
/// spy sandbox — that <see cref="LocalIndexerSnapshotWorker"/> routes its untrusted region THROUGH the
/// sandbox.
/// </summary>
[TestClass]
public class EvaluationSandboxTests
{
    private string _dataRoot = string.Empty;
    private ServicePaths _paths = null!;
    private string _scratch = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), $"sextant_sbx_{Guid.NewGuid():N}");
        _paths = new ServicePaths(ServiceVolumes.Rooted(_dataRoot));
        _scratch = _paths.AllocateScratch("job");
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { if (Directory.Exists(_dataRoot)) Directory.Delete(_dataRoot, recursive: true); } catch { }
    }

    [TestMethod]
    public async Task Disabled_RunsEvaluateDirectly_WithNoEnvironmentMutation()
    {
        Environment.SetEnvironmentVariable("SEXTANT_TEST_SECRET_TOKEN", "shhh");
        try
        {
            var sandbox = new EvaluationSandbox(SandboxPolicy.Disabled, _paths);
            string? seen = "unset";
            var result = await sandbox.RunAsync(_dataRoot, _scratch, null, _ =>
            {
                seen = Environment.GetEnvironmentVariable("SEXTANT_TEST_SECRET_TOKEN");
                return Task.FromResult(42);
            }, CancellationToken.None);

            Assert.AreEqual(42, result);
            Assert.AreEqual("shhh", seen, "a disabled sandbox must not scrub secrets (byte-identical passthrough).");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SEXTANT_TEST_SECRET_TOKEN", null);
        }
    }

    [TestMethod]
    public async Task Enforced_ScrubsSecrets_ForTheEvaluation_AndRestoresAfter()
    {
        Environment.SetEnvironmentVariable("SEXTANT_TEST_SECRET_TOKEN", "shhh");
        try
        {
            var sandbox = new EvaluationSandbox(SandboxPolicy.Enforced with { TimeBudget = TimeSpan.Zero }, _paths);
            string? insideSecret = "unset";
            await sandbox.RunAsync(_dataRoot, _scratch, null, _ =>
            {
                insideSecret = Environment.GetEnvironmentVariable("SEXTANT_TEST_SECRET_TOKEN");
                return Task.FromResult(0);
            }, CancellationToken.None);

            Assert.IsNull(insideSecret, "a secret-named variable must be scrubbed inside the sandbox.");
            Assert.AreEqual("shhh", Environment.GetEnvironmentVariable("SEXTANT_TEST_SECRET_TOKEN"),
                "the secret must be restored after the sandbox scope disposes.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SEXTANT_TEST_SECRET_TOKEN", null);
        }
    }

    [TestMethod]
    public async Task Enforced_RedirectsToolchainScratch_IntoPerJobScratch()
    {
        var sandbox = new EvaluationSandbox(SandboxPolicy.Enforced with { TimeBudget = TimeSpan.Zero }, _paths);
        string? temp = null, nuget = null;
        await sandbox.RunAsync(_dataRoot, _scratch, null, _ =>
        {
            temp = Environment.GetEnvironmentVariable("TEMP");
            nuget = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            return Task.FromResult(0);
        }, CancellationToken.None);

        Assert.IsNotNull(temp);
        Assert.IsNotNull(nuget);
        Assert.IsTrue(_paths.IsScratch(temp!), "TEMP must be redirected under the scratch root.");
        Assert.IsTrue(_paths.IsScratch(nuget!), "NUGET_PACKAGES must be redirected under the scratch root.");
    }

    [TestMethod]
    public async Task Enforced_PointsNuGetPackagesAtTheRepositoryFolder_AndRestoresAfter()
    {
        // Issue #272: a repository's persistent package folder replaces the cold one in scratch for its evaluation.
        var packages = new Sextant.Service.Restore.PackageCache(_paths, 1024 * 1024)
            .Acquire("https://github.com/acme/widgets")!;
        var before = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        var sandbox = new EvaluationSandbox(SandboxPolicy.Enforced with { TimeBudget = TimeSpan.Zero }, _paths);
        string? nuget = null;
        await sandbox.RunAsync(_dataRoot, _scratch, packages, _ =>
        {
            nuget = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            return Task.FromResult(0);
        }, CancellationToken.None);

        Assert.AreEqual(packages, nuget);
        Assert.AreEqual(before, Environment.GetEnvironmentVariable("NUGET_PACKAGES"), "restored after the scope");
    }

    [TestMethod]
    public async Task Enforced_PackageFolderOutsideTheCacheRoot_IsRefusedFailClosed()
    {
        var sandbox = new EvaluationSandbox(SandboxPolicy.Enforced with { TimeBudget = TimeSpan.Zero }, _paths);
        string[] refused =
        [
            _paths.ArtifactRoot,                                  // a persistent volume holding published data
            _paths.PackageCacheRoot,                              // the root itself (every repository's folders)
            Path.Combine(_paths.PackageCacheRoot, "a", "b"),      // nested below a repository folder
            Path.Combine(_paths.PackageCacheRoot, ".evicting-x"), // a folder being evicted
            Path.Combine(_paths.PackageCacheRoot, "..", "git-objects"),
        ];
        foreach (var dir in refused)
        {
            var invoked = false;
            await Assert.ThrowsExactlyAsync<SandboxViolationException>(async () =>
                await sandbox.RunAsync(_dataRoot, _scratch, dir, _ => { invoked = true; return Task.FromResult(0); },
                    CancellationToken.None), dir);
            Assert.IsFalse(invoked, $"evaluation must not run with NUGET_PACKAGES at '{dir}'");
        }
    }

    [TestMethod]
    public async Task Enforced_TimeBudgetExceeded_AbortsWithLimitException()
    {
        var policy = SandboxPolicy.Enforced with
        {
            TimeBudget = TimeSpan.FromMilliseconds(50),
            MemoryBudgetBytes = 0 // isolate the time budget
        };
        var sandbox = new EvaluationSandbox(policy, _paths);

        await Assert.ThrowsExactlyAsync<SandboxLimitExceededException>(async () =>
            await sandbox.RunAsync(_dataRoot, _scratch, null,
                async token => { await Task.Delay(TimeSpan.FromSeconds(30), token); return 0; },
                CancellationToken.None));
    }

    [TestMethod]
    public async Task Enforced_MemoryBudgetExceeded_AbortsWithLimitException()
    {
        // A 1-byte ceiling is exceeded by the test host's working set on the first sample, so the watchdog
        // trips deterministically and cancels the (otherwise long) evaluation.
        var policy = SandboxPolicy.Enforced with
        {
            TimeBudget = TimeSpan.FromMinutes(5),
            MemoryBudgetBytes = 1,
            SampleInterval = TimeSpan.FromMilliseconds(10)
        };
        var sandbox = new EvaluationSandbox(policy, _paths);

        var ex = await Assert.ThrowsExactlyAsync<SandboxLimitExceededException>(async () =>
            await sandbox.RunAsync(_dataRoot, _scratch, null,
                async token => { await Task.Delay(TimeSpan.FromSeconds(30), token); return 0; },
                CancellationToken.None));
        StringAssert.Contains(ex.Message, "memory");
    }

    [TestMethod]
    public async Task MemoryBudgetReached_ByUnusedMemory_ReclaimsAndTheEvaluationFinishes()
    {
        long workingSet = 1000L << 20;
        var reclaims = 0;
        var reclaimed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var log = new List<string>();
        var sandbox = MemorySandbox(1000L << 20, log);
        sandbox.WorkingSet = () => Volatile.Read(ref workingSet);
        sandbox.Reclaim = () =>
        {
            Interlocked.Increment(ref reclaims);
            Volatile.Write(ref workingSet, 400L << 20);
            reclaimed.TrySetResult();
            return new JobMemoryReclaimer.Result(1000L << 20, 400L << 20, 300L << 20, TimeSpan.FromSeconds(1));
        };

        var result = await sandbox.RunAsync(_dataRoot, _scratch, null,
            async token =>
            {
                await reclaimed.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
                await Task.Delay(200, token); // further samples, now under the budget
                return 42;
            },
            CancellationToken.None);

        Assert.AreEqual(42, result);
        Assert.AreEqual(1, reclaims);
        lock (log)
            Assert.IsTrue(log.Any(l => l.Contains("working set 1000 -> 400 MiB, managed heap 300 MiB")
                && l.Contains("the evaluation continues")), string.Join("\n", log));
    }

    [TestMethod]
    [DataRow(1000, DisplayName = "nothing freed")]
    [DataRow(950, DisplayName = "freed too little to leave headroom")]
    public async Task MemoryBudgetReached_ByMemoryInUse_StillAborts(int leftMib)
    {
        long workingSet = 1000L << 20;
        var log = new List<string>();
        var sandbox = MemorySandbox(1000L << 20, log);
        sandbox.WorkingSet = () => Volatile.Read(ref workingSet);
        sandbox.Reclaim = () =>
        {
            Volatile.Write(ref workingSet, (long)leftMib << 20);
            return new JobMemoryReclaimer.Result(1000L << 20, (long)leftMib << 20, 900L << 20, TimeSpan.FromSeconds(1));
        };

        var ex = await Assert.ThrowsExactlyAsync<SandboxLimitExceededException>(async () =>
            await sandbox.RunAsync(_dataRoot, _scratch, null,
                async token => { await Task.Delay(TimeSpan.FromSeconds(30), token); return 0; },
                CancellationToken.None));

        Assert.AreEqual("memory", ex.Kind);
        lock (log)
            Assert.IsTrue(log.Any(l => l.Contains($"working set 1000 -> {leftMib} MiB, managed heap 900 MiB")
                && l.Contains("aborting")), string.Join("\n", log));
    }

    [TestMethod]
    public async Task ASlowReclaim_IsNotStartedAgainByTheNextSample()
    {
        long workingSet = 1000L << 20;
        var reclaims = 0;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sandbox = MemorySandbox(1000L << 20, []);
        sandbox.WorkingSet = () => Volatile.Read(ref workingSet);
        sandbox.Reclaim = () =>
        {
            Interlocked.Increment(ref reclaims);
            Thread.Sleep(200); // many sample intervals
            Volatile.Write(ref workingSet, 400L << 20);
            done.TrySetResult();
            return default;
        };

        await sandbox.RunAsync(_dataRoot, _scratch, null,
            async token => { await done.Task.WaitAsync(TimeSpan.FromSeconds(30), token); return 0; },
            CancellationToken.None);

        Assert.AreEqual(1, reclaims);
    }

    private EvaluationSandbox MemorySandbox(long budget, List<string> log) => new(
        SandboxPolicy.Enforced with
        {
            TimeBudget = TimeSpan.FromMinutes(5),
            MemoryBudgetBytes = budget,
            SampleInterval = TimeSpan.FromMilliseconds(10)
        },
        _paths, line => { lock (log) log.Add(line); });

    [TestMethod]
    public async Task Enforced_ScratchOutsideScratchRoot_FailsClosed()
    {
        var sandbox = new EvaluationSandbox(SandboxPolicy.Enforced, _paths);
        var outside = Path.Combine(_paths.CheckoutRoot, "not-scratch"); // a persistent volume, not scratch

        await Assert.ThrowsExactlyAsync<SandboxViolationException>(async () =>
            await sandbox.RunAsync(_dataRoot, outside, null, _ => Task.FromResult(0), CancellationToken.None));
    }

    [TestMethod]
    public async Task CallerCancellation_PropagatesAsOperationCanceled_NotLimitException()
    {
        var sandbox = new EvaluationSandbox(SandboxPolicy.Enforced with { MemoryBudgetBytes = 0 }, _paths);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(async () =>
            await sandbox.RunAsync(_dataRoot, _scratch, null,
                async token => { await Task.Delay(TimeSpan.FromSeconds(30), token); return 0; },
                cts.Token));
    }

    [TestMethod]
    public async Task Worker_RoutesUntrustedEvaluation_ThroughTheSandbox()
    {
        // A spy sandbox proves the worker's untrusted region is wrapped: it returns a sentinel WITHOUT
        // invoking evaluate, so a real MSBuild load never happens, and the worker surfaces the sentinel.
        var spy = new SpySandbox();
        var config = new SextantConfiguration();
        using var db = new IndexDatabase(Path.Combine(_dataRoot, "catalog.db"), IndexWriteOptions.Default);
        db.RunMigrations();

        var worker = new LocalIndexerSnapshotWorker(
            db, config, new StubCheckoutProvider(_scratch), capability: null, sandbox: spy);

        var request = new EnsureSnapshotRequest
        {
            RepositoryRemoteUrl = "https://example/repo",
            CommitSha = new string('a', 40),
            TreeSha = new string('b', 40)
        };
        var result = await worker.ProduceAsync(request, "identity-hash", _scratch, CancellationToken.None);

        Assert.IsTrue(spy.WasInvoked, "the worker must route its untrusted evaluation through the sandbox.");
        Assert.AreEqual(SnapshotJobStatus.Failed, result.Status);
        StringAssert.Contains(result.Error ?? string.Empty, "sandbox-intercepted");
    }

    [TestMethod]
    public async Task Worker_HandsTheSandboxTheRepositorysPackageFolder_AndRecordsItsUse()
    {
        // Issue #272: the worker restores into the requesting repository's persistent folder, not job scratch.
        var spy = new SpySandbox();
        using var db = new IndexDatabase(Path.Combine(_dataRoot, "catalog.db"), IndexWriteOptions.Default);
        db.RunMigrations();
        var cache = new Sextant.Service.Restore.PackageCache(_paths, Sextant.Service.Restore.PackageCache.DefaultMaxBytes);
        var worker = new LocalIndexerSnapshotWorker(
            db, new SextantConfiguration(), new StubCheckoutProvider(_scratch), capability: null, sandbox: spy,
            packageCache: cache);
        var request = new EnsureSnapshotRequest
        {
            RepositoryRemoteUrl = "https://example/repo",
            CommitSha = new string('a', 40),
            TreeSha = new string('b', 40)
        };

        await worker.ProduceAsync(request, "identity-hash", _scratch, CancellationToken.None);

        Assert.AreEqual(
            Path.Combine(_paths.PackageCacheRoot, ServicePaths.RepoDirectoryName("https://example/repo")), spy.PackagesDir);
        Assert.IsTrue(File.Exists(spy.PackagesDir + ".usage"), "the job's use is recorded for eviction");
    }

    private sealed class SpySandbox : IEvaluationSandbox
    {
        public bool WasInvoked { get; private set; }

        public string? PackagesDir { get; private set; }

        public TimeSpan? TimeBudget => null;

        public string? BudgetPolicyToken => null;

        public Task<T> RunAsync<T>(
            string checkoutDir, string scratchDir, string? packagesDir, Func<CancellationToken, Task<T>> evaluate, CancellationToken cancellationToken)
        {
            WasInvoked = true;
            PackagesDir = packagesDir;
            // Do NOT invoke evaluate — proving the untrusted work is inside the sandbox boundary.
            object result = SnapshotWorkResult.Failed("sandbox-intercepted");
            return Task.FromResult((T)result);
        }
    }

    private sealed class StubCheckoutProvider(string checkoutDir) : ICheckoutProvider
    {
        public bool TryResolve(EnsureSnapshotRequest request, out CheckoutResolution resolution)
        {
            resolution = new CheckoutResolution
            {
                CheckoutDir = checkoutDir,
                SelectedSolutions = [Path.Combine(checkoutDir, "Solution.slnx")],
                Source = SolutionSelectionSource.DefaultUnion // renamed from the retired DefaultRoot (#124)
            };
            return true;
        }
    }

    [TestMethod]
    public async Task Worker_TransientProvisioningFailure_PropagatesInsteadOfBecomingTerminalFailed()
    {
        // A checkout provider that throws a TRANSIENT provisioning failure must NOT be swallowed into a
        // terminal Failed by the worker's catch-all: the service depends on the exception propagating so it
        // can requeue the identity for a bounded retry (the idempotency-poisoning fix).
        var config = new SextantConfiguration();
        using var db = new IndexDatabase(Path.Combine(_dataRoot, "catalog.db"), IndexWriteOptions.Default);
        db.RunMigrations();

        var worker = new LocalIndexerSnapshotWorker(db, config, new ThrowingCheckoutProvider());
        var request = new EnsureSnapshotRequest
        {
            RepositoryRemoteUrl = "https://example/repo",
            CommitSha = new string('a', 40)
        };

        await Assert.ThrowsExactlyAsync<TransientProvisioningException>(
            () => worker.ProduceAsync(request, "identity-hash", _scratch, CancellationToken.None));
    }

    private sealed class ThrowingCheckoutProvider : ICheckoutProvider
    {
        public bool TryResolve(EnsureSnapshotRequest request, out CheckoutResolution resolution) =>
            throw new TransientProvisioningException("git fetch failed transiently: timed out");
    }
}

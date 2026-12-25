using Sextant.Service.Grants;
using Sextant.Store;

namespace Sextant.Service.Tests;

// Issue #489: the optional minimum time between two production starts of one branch.
public sealed partial class DefaultBranchRefreshTests
{
    private static readonly TimeSpan IndexInterval = TimeSpan.FromMinutes(90);

    // Restarts the service with the interval on and builds main at A. Returns when the branch may be indexed again.
    private async Task<long> SeedMainWithInterval(TimeSpan? maxAge = null)
    {
        RestartWithInterval(IndexInterval, maxAge);
        await SeedMainAt("A");
        _remote.AllAncestors = true;
        return NowMs() + (long)IndexInterval.TotalMilliseconds;
    }

    private void RestartWithInterval(TimeSpan? interval, TimeSpan? maxAge = null)
    {
        _service.Dispose();
        _service = StartService(queuedEnsureMaxAge: maxAge, indexInterval: interval);
    }

    private long NowMs() => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    private string[] Built => _built.ToArray();

    // The branch's only unsettled request is one refresh held back until `due`, and the writer is free.
    private Task WaitForDeferral(long due, string branch = "main") => WaitUntil(() =>
        MaxIntentId() > 0 && IntentsAfter(0, branch).Where(i => i.State != "settled").ToList() is [{ Kind: "refresh" } only]
        && only.IsIntervalDeferred && only.NextAttemptAt == due && _service.WriteGateForTesting.CurrentCount == 1,
        QueueDiagnostics);

    private BranchIntent Waiting(string branch = "main") => IntentsAfter(0, branch).Single(i => i.State != "settled");

    private Task WaitForSettled(string branch = "main") => WaitUntil(
        () => IntentsAfter(0, branch).All(i => i.State == "settled") && _service.WriteGateForTesting.CurrentCount == 1,
        QueueDiagnostics);

    [TestMethod]
    public async Task IndexInterval_Refresh_WaitsReportsItsDueTimeThenIndexesTheNewestHead()
    {
        var due = await SeedMainWithInterval();
        _clock.Advance(TimeSpan.FromMinutes(10));
        _remote.Head = "B";

        var push = await AdmitPush("B", "A");
        await WaitForDeferral(due);

        var status = _service.GetRefreshAdmissionStatus(push.AdmissionId!)!;
        Assert.AreEqual("queued", status.Status);
        Assert.AreEqual(due, status.NextAttemptAt);
        Assert.AreEqual("index_interval", status.LastError);
        Assert.AreEqual(0, status.Attempts);
        var entry = _service.ListQueue(Repo, "main").Entries.Single();
        Assert.AreEqual(due, entry.NextAttemptAt);
        Assert.AreEqual("index_interval", entry.LastError);

        // The head moves again without another admission; the build that follows indexes it.
        _remote.Head = "C";
        _clock.Advance(TimeSpan.FromMinutes(80) - TimeSpan.FromMilliseconds(1));
        CollectionAssert.AreEqual(new[] { "A" }, Built);
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await WaitForSettled();
        CollectionAssert.AreEqual(new[] { "A", "C" }, Built);
        Assert.AreEqual("C", HeadCommit("main"));
        Assert.AreEqual("completed", _service.GetRefreshAdmissionStatus(push.AdmissionId!)!.Status);
    }

    [TestMethod]
    public async Task IndexInterval_Ensure_IsHandedToItsRefreshWithoutHangingItsCaller()
    {
        var due = await SeedMainWithInterval();
        _remote.Head = "B";

        var result = await _service.EnsureSnapshotAsync(Request("B", "main") with { ExpectedHeadCommit = "A" })
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.AreEqual(SnapshotJobStatus.Coalesced, result.Status);
        StringAssert.StartsWith(result.Reason, "index_interval");
        await WaitForDeferral(due);
        Assert.AreEqual(Waiting().AdmissionId, result.ReplacedByAdmissionId);
        Assert.AreEqual(0, QueuedEnsureCount());
        var job = _service.GetStatus(result.JobId!.Value)!.Job;
        Assert.AreEqual(SnapshotJobStatus.Coalesced, job.Status);
        Assert.AreEqual(result.ReplacedByAdmissionId, job.ReplacedByAdmissionId);

        _clock.Advance(IndexInterval);
        await WaitForSettled();
        CollectionAssert.AreEqual(new[] { "A", "B" }, Built);
        Assert.AreEqual("B", HeadCommit("main"));
        Assert.AreEqual(SnapshotJobStatus.Complete, _service.GetStatus(result.JobId!.Value)!.Job.Status,
            "the ensure's own job completes when its commit is still the head");
    }

    [TestMethod]
    public async Task IndexInterval_SteadyPushes_CoalesceAndNeverPostponeTheDueTime()
    {
        var due = await SeedMainWithInterval();
        var waiting = new List<string>();
        for (var i = 1; i <= 8; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(10));
            _remote.Head = $"P{i}";
            if (i % 2 == 0)
                await AdmitPush($"P{i}", "A");
            else
                await _service.EnsureSnapshotAsync(Request($"P{i}", "main")).WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForDeferral(due);
            waiting.Add(Waiting().AdmissionId!);
        }
        Assert.AreEqual(8, waiting.Distinct().Count());
        Assert.IsTrue(waiting.SkipLast(1).All(id => _service.GetRefreshAdmissionStatus(id)!.Status == "coalesced"));
        await WaitUntil(() => _service.RefreshTurnCountForTesting == 1);
        CollectionAssert.AreEqual(new[] { "A" }, Built);

        _clock.Advance(TimeSpan.FromMinutes(10));
        await WaitForSettled();
        CollectionAssert.AreEqual(new[] { "A", "P8" }, Built);

        // The used-up due time is not inherited: the next push waits a whole interval from the second start.
        var next = NowMs() + (long)IndexInterval.TotalMilliseconds;
        _remote.Head = "Q";
        await AdmitPush("Q", "P8");
        await WaitForDeferral(next);
    }

    [TestMethod]
    public async Task IndexInterval_PushesWhileTheDueBuildRuns_WaitFromThatBuild()
    {
        var due = await SeedMainWithInterval();
        _remote.Head = "B";
        await AdmitPush("B", "A");
        await WaitForDeferral(due);
        BlockCommit("B");
        _clock.Advance(IndexInterval);
        await _blockedStarted!.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var next = NowMs() + (long)IndexInterval.TotalMilliseconds;

        _clock.Advance(TimeSpan.FromMinutes(30));
        _remote.Head = "C";
        var ensure = _service.EnsureSnapshotAsync(Request("C", "main"));
        await WaitUntil(() => IsEnsureQueued("C"));
        _releaseBlocked!.TrySetResult();

        // The running refresh publishes B, sees C and retries after its base delay; it then joins the later work.
        await WaitUntil(() => IntentsAfter(0, "main").Any(i => i.LastError == "remote_head_changed"), QueueDiagnostics);
        Assert.AreEqual("B", HeadCommit("main"));
        await WaitUntil(() => _service.WriteGateForTesting.CurrentCount == 1);
        _clock.Advance(TimeSpan.FromSeconds(30));
        await WaitForDeferral(next);
        Assert.AreEqual(SnapshotJobStatus.Coalesced, (await ensure.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        CollectionAssert.AreEqual(new[] { "A", "B" }, Built);

        _clock.Advance(TimeSpan.FromMinutes(60));
        await WaitForSettled();
        CollectionAssert.AreEqual(new[] { "A", "B", "C" }, Built);
        Assert.AreEqual("C", HeadCommit("main"));
    }

    [TestMethod]
    public async Task IndexInterval_WorkReplacedAfterItsDueTimePassed_RunsOnceThenWaitsAgain()
    {
        var due = await SeedMainWithInterval();
        _remote.Head = "B";
        await AdmitPush("B", "A");
        await WaitForDeferral(due);
        var hold = HoldWriter();
        await _holdStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _clock.Advance(IndexInterval + TimeSpan.FromMinutes(5));
        var next = NowMs() + (long)IndexInterval.TotalMilliseconds;

        _remote.Head = "D"; // the ensure is already behind the remote head
        var ensure = _service.EnsureSnapshotAsync(Request("C", "main"));
        await WaitUntil(() => IsEnsureQueued("C"));
        _releaseHold.TrySetResult();
        await hold.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.AreEqual(SnapshotJobStatus.Complete, (await ensure.WaitAsync(TimeSpan.FromSeconds(10))).Status);
        await WaitForDeferral(next);
        CollectionAssert.AreEqual(new[] { "A", "hold", "C" }, Built);
    }

    [TestMethod]
    public async Task IndexInterval_DueTimeSurvivesARestart()
    {
        var due = await SeedMainWithInterval();
        _remote.Head = "B";
        var push = await AdmitPush("B", "A");
        await WaitForDeferral(due);

        _clock.Advance(TimeSpan.FromMinutes(30));
        RestartWithInterval(IndexInterval);
        Assert.AreEqual(due, _service.ArmedIntentWakeForTesting);
        await WaitForDeferral(due);
        _clock.Advance(TimeSpan.FromMinutes(59));
        CollectionAssert.AreEqual(new[] { "A" }, Built);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await WaitForSettled();
        CollectionAssert.AreEqual(new[] { "A", "B" }, Built);
        Assert.AreEqual("completed", _service.GetRefreshAdmissionStatus(push.AdmissionId!)!.Status);
    }

    [TestMethod]
    public async Task IndexInterval_RestartWithTheSettingRemoved_EndsTheWait()
    {
        var due = await SeedMainWithInterval();
        _remote.Head = "B";
        await AdmitPush("B", "A");
        await WaitForDeferral(due);

        RestartWithInterval(null);
        await WaitForSettled();
        Assert.AreEqual("B", HeadCommit("main"));
    }

    [TestMethod]
    public async Task IndexInterval_RetireBehindADeferredHead_CancelsItAndAppliesNow()
    {
        await SeedMainWithInterval();
        await CreateFeatureAt("X");
        var due = NowMs() + (long)IndexInterval.TotalMilliseconds;
        _remote.BranchHeads["feature"] = "Y";
        var push = await _service.BeginEnsureSnapshotAsync(Request("Y", "feature") with { Refresh = true });
        await WaitForDeferral(due, "feature");

        var retired = await _service.RetireBranchAsync(new RetireBranchRequest { Repository = Repo, Branch = "feature" })
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.IsTrue(retired.Retired);
        Assert.AreEqual(SnapshotJobStatus.Cancelled, _service.GetRefreshAdmissionStatus(push.AdmissionId!)!.Status);
        CollectionAssert.DoesNotContain(Built, "Y");

        // The recreated branch has no published snapshot, so it is indexed at once.
        await _service.BeginEnsureSnapshotAsync(Request("Y", "feature") with { Refresh = true });
        await WaitForSettled("feature");
        Assert.AreEqual("Y", HeadCommit("feature"));
    }

    // Rule 3: a retirement that cancels nothing (its CAS names the head still waiting to be indexed) may not overtake that
    // work, so the work stops waiting: it is indexed now, and the retirement then applies.
    [TestMethod]
    public async Task IndexInterval_RetireThatCannotCancelADeferredHead_EndsItsWait()
    {
        await SeedMainWithInterval();
        await CreateFeatureAt("X");
        var due = NowMs() + (long)IndexInterval.TotalMilliseconds;
        _remote.BranchHeads["feature"] = "Y";
        await _service.BeginEnsureSnapshotAsync(Request("Y", "feature") with { Refresh = true });
        await WaitForDeferral(due, "feature");

        var retired = await _service.RetireBranchAsync(new RetireBranchRequest
        {
            Repository = Repo, Branch = "feature", ExpectedHeadCommit = "Y"
        }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.IsTrue(retired.Retired);
        CollectionAssert.Contains(Built, "Y");
    }

    // The same, when the retirement is already queued as the production in front of it would start.
    [TestMethod]
    public async Task IndexInterval_WorkInFrontOfAQueuedRetirement_IsNotDeferred()
    {
        await SeedMainWithInterval();
        await CreateFeatureAt("X");
        var hold = HoldWriter();
        await _holdStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _remote.BranchHeads["feature"] = "Y";
        await _service.BeginEnsureSnapshotAsync(Request("Y", "feature") with { Refresh = true });
        var retire = _service.RetireBranchAsync(new RetireBranchRequest
        {
            Repository = Repo, Branch = "feature", ExpectedHeadCommit = "Y"
        });
        await WaitUntil(() => HasRetireIntent("feature"));
        _releaseHold.TrySetResult();
        await hold.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.IsTrue((await retire.WaitAsync(TimeSpan.FromSeconds(10))).Retired);
        CollectionAssert.Contains(Built, "Y");
    }

    [TestMethod]
    public async Task IndexInterval_UpstreamDeletionOfADeferredBranch_IsNotDelayed()
    {
        await SeedMainWithInterval();
        await CreateFeatureAt("X");
        _clock.Advance(TimeSpan.FromSeconds(1));
        var due = NowMs() - 1000 + (long)IndexInterval.TotalMilliseconds;
        _remote.BranchHeads["feature"] = "Y";
        await _service.BeginEnsureSnapshotAsync(Request("Y", "feature") with { Refresh = true });
        await WaitForDeferral(due, "feature");
        _clock.Advance(TimeSpan.FromSeconds(1));
        _remote.MissingBranches.Add("feature");

        await _service.ReconcileUpstreamBranchesAsync(_clock.GetUtcNow());
        _clock.Advance(TimeSpan.FromMinutes(61));
        await _service.ReconcileUpstreamBranchesAsync(_clock.GetUtcNow());

        await WaitUntil(() => DeleteIntent("feature") is { State: "settled" }, QueueDiagnostics);
        Assert.IsNull(HeadCommit("feature"));
        CollectionAssert.DoesNotContain(Built, "Y");
    }

    [TestMethod]
    public async Task IndexInterval_FirstIndexAndOtherBranchesAndRepositories_AreNotDeferred()
    {
        await SeedMainWithInterval();
        await CreateFeatureAt("X");
        Assert.AreEqual("X", HeadCommit("feature"));

        const string other = "https://github.com/acme/unlisted";
        foreach (var commit in new[] { "U1", "U2" })
        {
            _remote.Head = commit;
            var result = await _service.EnsureSnapshotAsync(Request(commit, "main") with { RepositoryRemoteUrl = other });
            Assert.AreEqual(SnapshotJobStatus.Complete, result.Status);
        }
    }

    [TestMethod]
    public async Task IndexInterval_PinnedEnsuresAndRebuilds_RunNow_AndDoNotPostponeTheDueTime()
    {
        var due = await SeedMainWithInterval();
        _clock.Advance(TimeSpan.FromMinutes(10));
        _remote.Head = "B";
        await AdmitPush("B", "A");
        await WaitForDeferral(due);

        var suppressed = await _service.EnsureSnapshotAsync(
            Request("N", "main") with { BranchUpdate = BranchUpdateMode.None }).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(SnapshotJobStatus.Complete, suppressed.Status);
        await WaitForDeferral(due);

        var rebuild = await _service.EnsureSnapshotAsync(
            Request("A", "main") with { RebuildGeneration = "g1", ExpectedHeadCommit = "A" }).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(SnapshotJobStatus.Complete, rebuild.Status);
        var sequenced = await _service.EnsureSnapshotAsync(
            Request("S", "main") with { BranchHeadSequence = 5 }).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(SnapshotJobStatus.Complete, sequenced.Status);
        await WaitForDeferral(due);
        CollectionAssert.AreEqual(new[] { "A", "N", "A", "S" }, Built);

        _clock.Advance(TimeSpan.FromMinutes(80));
        await WaitForSettled();
        Assert.AreEqual("B", HeadCommit("main"));
    }

    [TestMethod]
    public async Task IndexInterval_AlreadyBuiltHead_IsAttachedNow()
    {
        await SeedMainWithInterval();
        await _service.EnsureSnapshotAsync(Request("B", "main") with { BranchUpdate = BranchUpdateMode.None });
        _remote.Head = "B";

        await AdmitPush("B", "A");
        await WaitForSettled();

        Assert.AreEqual("B", HeadCommit("main"));
        CollectionAssert.AreEqual(new[] { "A", "B" }, Built);
    }

    [TestMethod]
    public async Task IndexInterval_FailedProduction_RetriesOnItsBackoffAndOnlyASuccessStartsANewInterval()
    {
        var due = await SeedMainWithInterval();
        _remote.Head = "B";
        await AdmitPush("B", "A");
        await WaitForDeferral(due);
        _terminalFailOnce["B"] = 1;
        _clock.Advance(IndexInterval);
        await WaitUntil(() => PendingRefreshAttempts() == 1 && _service.WriteGateForTesting.CurrentCount == 1, QueueDiagnostics);
        CollectionAssert.AreEqual(new[] { "A", "B" }, Built);
        Assert.AreEqual(NowMs() + 30_000, PendingRefreshNextAttemptAt(), "a failure waits its ordinary backoff: no loop, no interval");

        _clock.Advance(TimeSpan.FromSeconds(30));
        await WaitForSettled();
        CollectionAssert.AreEqual(new[] { "A", "B", "B" }, Built);
        var next = NowMs() + (long)IndexInterval.TotalMilliseconds;

        _remote.Head = "C";
        await AdmitPush("C", "B");
        await WaitForDeferral(next);
    }

    // The wait is capped at half the queued-request maximum age, so it can never make a request expire.
    [TestMethod]
    public async Task IndexInterval_IsCappedByTheQueuedRequestMaximumAge()
    {
        await SeedMainWithInterval(TimeSpan.FromHours(1));
        _remote.Head = "B";
        var push = await AdmitPush("B", "A");
        await WaitForDeferral(NowMs() + (long)TimeSpan.FromMinutes(30).TotalMilliseconds);

        _clock.Advance(TimeSpan.FromMinutes(30));
        await WaitForSettled();
        Assert.AreEqual("completed", _service.GetRefreshAdmissionStatus(push.AdmissionId!)!.Status);
    }

    [TestMethod]
    public async Task IndexInterval_IsOffByDefault()
    {
        Assert.AreEqual(0, ServiceTestFixtures.NewOptions(_dbPath).RepositoryIndexIntervals.Count);
        await SeedMainAt("A");
        foreach (var commit in new[] { "B", "C" })
        {
            _remote.Head = commit;
            await Push(commit, "A").WaitAsync(TimeSpan.FromSeconds(10));
            await WaitForSettled();
        }
        CollectionAssert.AreEqual(new[] { "A", "B", "C" }, Built);
    }

    [TestMethod]
    public void IndexInterval_SettingParsesLikeThePrioritiesAndNeverThrows()
    {
        var warnings = new List<string>();
        var parsed = ServiceOptions.ParseRepositoryIndexIntervals(
            """
            {"https://github.com/Elevenworks/TextEditor.git":90, "https://github.com/acme/off":0, "https://github.com/acme/long":99999,
             "https://user:hunter2@github.com/acme/bad":"90", "https://github.com/acme/negative":-1, "https://github.com/acme/part":1.5,
             "https://github.com/elevenworks/texteditor":5}
            """, warnings.Add);

        Assert.AreEqual(2, parsed.Count);
        Assert.AreEqual(IndexInterval, parsed[RepositoryGrantKey.Of("https://github.com/elevenworks/TextEditor")]);
        Assert.AreEqual(TimeSpan.FromDays(1), parsed[RepositoryGrantKey.Of("https://github.com/acme/long")]);
        Assert.AreEqual(5, warnings.Count);
        Assert.IsFalse(warnings.Any(warning => warning.Contains("hunter2")), "a warning never echoes the value");

        foreach (var invalid in new[] { "nonsense", "[]", "90", "{" })
        {
            warnings.Clear();
            Assert.AreEqual(0, ServiceOptions.ParseRepositoryIndexIntervals(invalid, warnings.Add).Count);
            Assert.AreEqual(1, warnings.Count, invalid);
        }
        foreach (var unset in new[] { null, "", " ", "{}" })
            Assert.AreEqual(0, ServiceOptions.ParseRepositoryIndexIntervals(unset, _ => Assert.Fail()).Count);
    }
}

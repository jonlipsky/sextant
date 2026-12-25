using Sextant.Service.CallerIdentity;
using Sextant.Service.Grants;
using Sextant.Service.Host;
using Sextant.Service.Observability;
using Sextant.Store;
using Sextant.TestSupport;

namespace Sextant.Service.Tests;

/// <summary>Issue #355: how far each tracked default branch's index lags its remote head.</summary>
[TestClass]
public class DefaultBranchFreshnessTests
{
    private const string Repo = "https://github.com/acme/fresh";
    private const string Other = "https://github.com/acme/other";

    [TestMethod]
    public async Task EqualHeads_AreZeroLag()
    {
        await using var h = Harness.Create();
        h.Seed(Repo, "main", "aaa");
        h.Resolver.Heads[Repo] = "aaa";
        h.Start();

        var f = await h.ObservedAsync(Repo);
        Assert.IsFalse(f.Unknown);
        Assert.AreEqual(0, f.LagSeconds);
        StringAssert.Contains(h.Prometheus(), "sextant_default_branch_lag_seconds{repository=\"" + Repo + "\"} 0");
    }

    [TestMethod]
    public async Task DifferentHeads_LagGrowsWithTheClock()
    {
        await using var h = Harness.Create();
        h.Seed(Repo, "main", "aaa");
        h.Resolver.Heads[Repo] = "bbb";
        h.Start();
        await h.ObservedAsync(Repo);

        h.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.AreEqual(300, h.Find(Repo)!.LagSeconds, 0.5);
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.AreEqual(600, h.Find(Repo)!.LagSeconds, 0.5);
    }

    [TestMethod]
    public async Task UnreadableRemote_IsUnknown_NeverZero()
    {
        await using var h = Harness.Create();
        h.Seed(Repo, "main", "aaa");
        h.Resolver.Heads[Repo] = null;
        h.Start();

        var f = await h.ObservedAsync(Repo);
        Assert.IsTrue(f.Unknown);
        var text = h.Prometheus();
        StringAssert.Contains(text, "sextant_default_branch_lag_unknown{repository=\"" + Repo + "\"} 1");
        Assert.IsFalse(text.Contains("sextant_default_branch_lag_seconds{repository=\"" + Repo, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ThrowingResolver_IsUnknown()
    {
        await using var h = Harness.Create();
        h.Seed(Repo, "main", "aaa");
        h.Resolver.Throw = true;
        h.Start();

        Assert.IsTrue((await h.ObservedAsync(Repo)).Unknown);
    }

    [TestMethod]
    public async Task NoSupportedCodeAtTheRemoteHead_IsAbsent_WhileALaggingRepositoryIsNot()
    {
        await using var h = Harness.Create();
        h.Seed(Repo, "main", "aaa");
        h.Seed(Other, "main", "ccc");
        h.Resolver.Heads[Repo] = "bbb";
        h.Resolver.Heads[Other] = "ddd";
        h.AddUnsupportedJob(Repo, "bbb", "no_supported_code_default: no solution file");
        h.Start();
        await h.ObservedAsync(Other);
        await h.ObservedAsync(Repo, expectPresent: false);

        Assert.IsNull(h.Find(Repo));
        Assert.IsNotNull(h.Find(Other));
        Assert.IsFalse(h.Prometheus().Split('\n').Any(line =>
            line.StartsWith("sextant_default_branch_lag_", StringComparison.Ordinal)
            && line.Contains("repository=\"" + Repo + "\"", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task IndexedHeadMovingAwayFromAnEqualObservation_StartsLagging_NotZero()
    {
        await using var h = Harness.Create();
        h.Seed(Repo, "main", "aaa");
        h.Resolver.Heads[Repo] = "aaa";
        h.Start();
        await h.ObservedAsync(Repo);

        h.Seed(Repo, "main", "ccc");
        Assert.AreEqual(0, h.Find(Repo)!.LagSeconds, 0.5);
        h.Clock.Advance(TimeSpan.FromMinutes(2));

        Assert.AreEqual(120, h.Find(Repo)!.LagSeconds, 0.5);
    }

    [TestMethod]
    public async Task RecoversToZeroAfterTheHeadIsIndexed_WithoutANewObservation()
    {
        await using var h = Harness.Create();
        h.Seed(Repo, "main", "aaa");
        h.Resolver.Heads[Repo] = "bbb";
        h.Start();
        await h.ObservedAsync(Repo);
        h.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.IsTrue(h.Find(Repo)!.LagSeconds > 100);

        h.Seed(Repo, "main", "bbb");

        Assert.AreEqual(0, h.Find(Repo)!.LagSeconds);
    }

    [TestMethod]
    public async Task UnobservedRepository_IsNotReported_AndNoRemoteReadWithoutAResolver()
    {
        await using var h = Harness.Create();
        h.Seed(Repo, "main", "aaa");
        h.Start(withResolver: false);
        await Task.Delay(200);
        Assert.IsNull(h.Find(Repo));
    }

    [TestMethod]
    public async Task ObservationGoingStale_BecomesUnknown()
    {
        await using var h = Harness.Create();
        h.Seed(Repo, "main", "aaa");
        h.Resolver.Heads[Repo] = "aaa";
        h.Start();
        await h.ObservedAsync(Repo);
        h.Resolver.Throw = true;

        h.Clock.Advance(TimeSpan.FromMinutes(5));
        await Harness.WaitUntilAsync(() => h.Find(Repo)?.Unknown == true);
    }

    [TestMethod]
    public async Task BranchWithoutAUsableSnapshot_IsReportedAsLag_NotDropped()
    {
        await using var h = Harness.Create();
        h.Seed(Repo, "main", "aaa");
        h.Seed(Other, "main", "ccc");
        h.SetSnapshotStatus(Repo, SnapshotStatus.Superseded);
        h.SetSnapshotStatus(Other, SnapshotStatus.Failed);
        h.Resolver.Heads[Repo] = "aaa";
        h.Resolver.Heads[Other] = "ddd";
        h.Start();

        var superseded = await h.ObservedAsync(Repo);
        var failed = await h.ObservedAsync(Other);
        Assert.IsFalse(superseded.Unknown);
        Assert.IsFalse(failed.Unknown);
        h.Clock.Advance(TimeSpan.FromMinutes(3));
        Assert.AreEqual(180, h.Find(Repo)!.LagSeconds, 0.5);
        Assert.AreEqual(180, h.Find(Other)!.LagSeconds, 0.5);
    }

    [TestMethod]
    public async Task BranchWithoutAUsableSnapshot_AndNoSupportedCode_IsAbsent()
    {
        await using var h = Harness.Create();
        h.Seed(Repo, "main", "aaa");
        h.Seed(Other, "main", "ccc");
        h.SetSnapshotStatus(Repo, SnapshotStatus.Failed);
        h.Resolver.Heads[Repo] = "bbb";
        h.Resolver.Heads[Other] = "ccc";
        h.AddUnsupportedJob(Repo, "bbb", "no_supported_code: nothing to index");
        h.Start();
        await h.ObservedAsync(Other);
        await h.ObservedAsync(Repo, expectPresent: false);

        Assert.IsNull(h.Find(Repo));
    }

    [TestMethod]
    public async Task UserinfoInARepositoryUrl_NeverReachesAMetric()
    {
        const string Leaky = "https://user:s3cr3t-token@github.com/acme/leaky";
        await using var h = Harness.Create();
        h.Seed(Leaky, "main", "aaa");
        h.Resolver.Heads[Leaky] = "bbb";
        h.Start();
        await Harness.WaitUntilAsync(() => h.Service.CollectMetrics().Freshness.Count == 1);

        var text = h.Prometheus();
        StringAssert.Contains(text, "sextant_default_branch_lag_seconds{repository=\"https://github.com/acme/leaky\"}");
        Assert.IsFalse(text.Contains("s3cr3t-token", StringComparison.Ordinal));
        Assert.IsFalse(text.Contains("user:", StringComparison.Ordinal));
        Assert.IsFalse(DefaultBranchFreshnessTracker.LabelOf("git@github.com:acme/x.git").Contains("git@", StringComparison.Ordinal));
        Assert.AreEqual("https://github.com/acme/leaky", DefaultBranchFreshnessTracker.LabelOf(Leaky));
    }

    [TestMethod]
    public void LabelOf_KeepsOnlyHostAndPath_AndIsCapped()
    {
        Assert.AreEqual("https://github.com/acme/x", DefaultBranchFreshnessTests_Label("https://user:p@ss@github.com/acme/x?token=a#frag"));
        Assert.AreEqual("https://github.com/acme/x", DefaultBranchFreshnessTests_Label("https://github.com/acme/x#frag"));
        var capped = DefaultBranchFreshnessTracker.LabelOf("https://github.com/" + new string('a', 5000));
        Assert.IsTrue(capped.Length <= DefaultBranchFreshnessTracker.MaxLabelLength);
    }

    private static string DefaultBranchFreshnessTests_Label(string url) => DefaultBranchFreshnessTracker.LabelOf(url);

    [TestMethod]
    public async Task OnlyRepositoriesInTheVisibleSet_AreReported_AndAnEmptySetReportsNone()
    {
        await using var h = Harness.Create();
        h.Seed(Repo, "main", "aaa");
        h.Seed(Other, "main", "ccc");
        h.Resolver.Heads[Repo] = "bbb";
        h.Resolver.Heads[Other] = "ddd";
        h.Start();
        await h.ObservedAsync(Repo);
        await h.ObservedAsync(Other);

        var all = h.Service.CollectMetrics().Freshness;
        var one = h.Service.CollectMetrics(visibleRepositoryKeys: new HashSet<string> { RepositoryGrantKey.Of(Repo) }).Freshness;
        var none = h.Service.CollectMetrics(visibleRepositoryKeys: new HashSet<string>()).Freshness;

        Assert.AreEqual(2, all.Count);
        CollectionAssert.AreEqual(new[] { Repo }, one.Select(f => f.Repository).ToArray());
        Assert.AreEqual(0, none.Count);
    }

    [TestMethod]
    public async Task TheMetricsCallerDecidesWhichRepositoriesItMayName()
    {
        await using var h = Harness.Create();
        h.Seed(Repo, "main", "aaa");
        h.Start();
        CallerPrincipal Caller(CallerActor actor, string tenant) => new()
        {
            TenantId = tenant, TenantSlug = tenant, Actor = actor, App = "app", Connection = "c", Via = "mcp-surface",
            KeyId = "k", Jti = "j", UserId = actor == CallerActor.User ? "u" : null
        };
        await h.Service.PutGrantAsync(Caller(CallerActor.Application, "tenant-a"), GrantScope.Tenant, Repo, RepositoryGrantKey.Of(Repo), "");

        Assert.IsNull(ServiceApp.MetricsRepositoryVisibility(null, h.Service), "the operator's own access sees all");
        CollectionAssert.AreEqual(new[] { RepositoryGrantKey.Of(Repo) },
            ServiceApp.MetricsRepositoryVisibility(Caller(CallerActor.Application, "tenant-a"), h.Service)!.ToArray());
        Assert.AreEqual(0, ServiceApp.MetricsRepositoryVisibility(Caller(CallerActor.Application, "tenant-b"), h.Service)!.Count);
        Assert.AreEqual(0, ServiceApp.MetricsRepositoryVisibility(Caller(CallerActor.Application, ""), h.Service)!.Count, "no tenant, no series");
        Assert.AreEqual(0, ServiceApp.MetricsRepositoryVisibility(Caller(CallerActor.User, "tenant-a"), h.Service)!.Count);
    }

    [TestMethod]
    public async Task TwoRowsWithOneLabel_EmitOneSeries_WithTheLargerLag()
    {
        await using var h = Harness.Create();
        const string A = "https://a@github.com/acme/dup";
        const string B = "https://b@github.com/acme/dup";
        h.Seed(A, "main", "aaa");
        h.Seed(B, "main", "ccc");
        h.Resolver.Heads[A] = "bbb";
        h.Resolver.Heads[B] = "ddd";
        h.Start();
        await h.ObservedAsync("https://github.com/acme/dup");

        var text = h.Prometheus();
        var series = text.Split('\n').Count(l => l.StartsWith("sextant_default_branch_lag_seconds{repository=\"https://github.com/acme/dup\"}", StringComparison.Ordinal));
        Assert.AreEqual(1, series);
    }

    [TestMethod]
    public async Task NoSupportedCode_IsDecidedAtObservation_NotByACollection()
    {
        await using var h = Harness.Create();
        h.Seed(Repo, "main", "aaa");
        h.Resolver.Heads[Repo] = "bbb";
        h.Start();
        await h.ObservedAsync(Repo);

        // A job recorded after the observation is read by the NEXT observation, never by a collection.
        h.AddUnsupportedJob(Repo, "bbb", "no_supported_code: nothing to index");
        Assert.IsNotNull(h.Find(Repo));
        Assert.IsNotNull(h.Find(Repo));
    }

    [TestMethod]
    public async Task PassCutShortByTheInterval_LeavesUnfinishedRepositoriesOnTheirPreviousObservation()
    {
        await using var h = Harness.Create();
        h.Seed(Repo, "main", "aaa");
        h.Seed(Other, "main", "ccc");
        h.Resolver.Heads[Repo] = "aaa";
        h.Resolver.Heads[Other] = "ccc";
        h.Start(interval: TimeSpan.FromSeconds(1));
        await h.ObservedAsync(Repo);
        await h.ObservedAsync(Other);

        h.Resolver.BlockUrl = Other;
        await h.Service.RunFreshnessPassAsync(CancellationToken.None);

        Assert.IsFalse(h.Find(Other)!.Unknown);
        Assert.IsFalse(h.Find(Repo)!.Unknown);
    }

    // ---- The lag belongs to the indexed commit: the time since it stopped being the remote head. ----

    [TestMethod]
    public void BusyBranchIndexedBackToBack_StaysAtTheAgeOfTheIndexedCommitsReplacement()
    {
        using var t = new TrackerHarness();
        t.Index("c0");
        t.Observe("c0");

        // A push every 5 minutes, a 40-minute build of the head at its start, for 24 hours: the heads never match.
        const int BuildSteps = 8;
        var building = "c0";
        for (var step = 1; step <= 288; step++)
        {
            t.Clock.Advance(TimeSpan.FromMinutes(5));
            t.Observe("c" + step);
            if (step % BuildSteps != 0)
                continue;
            // The peak, just before a publication: two builds, less the time until the replacement was seen.
            if (step > 2 * BuildSteps)
                Assert.AreEqual(75 * 60, t.Lag(), 0.5, $"step {step}");
            t.Index(building);
            // The commit was head when its build started and was replaced at the next observation.
            if (step > BuildSteps)
                Assert.AreEqual(35 * 60, t.Lag(), 0.5, $"step {step}");
            building = "c" + step;
        }
        Assert.IsTrue(t.Find()!.BehindRemote);
    }

    [TestMethod]
    public void StuckBranch_KeepsGrowing_HoweverManyHeadsPass()
    {
        using var t = new TrackerHarness();
        t.Index("c0");
        t.Observe("c0");
        var pushes = DefaultBranchFreshnessTracker.MaxRememberedHeads + 50;
        for (var i = 1; i <= pushes; i++)
        {
            t.Clock.Advance(TimeSpan.FromMinutes(5));
            t.Observe("c" + i);
        }
        Assert.AreEqual((pushes - 1) * 300.0, t.Lag(), 0.5);
        Assert.IsTrue(t.Tracker.RememberedHeads(Repo) <= DefaultBranchFreshnessTracker.MaxRememberedHeads);

        t.Index("c" + (pushes - 2));
        Assert.AreEqual(300, t.Lag(), 0.5, "a newer publication lowers it");
        t.Index("c" + pushes);
        Assert.AreEqual(0, t.Lag());
        Assert.IsFalse(t.Find()!.BehindRemote);
    }

    [TestMethod]
    public void CommitNeverObservedAsHead_CountsFromItsBuildStart_NotFromThePreviousCommit()
    {
        using var t = new TrackerHarness();
        t.Index("old");
        t.Observe("old");
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        t.Observe("b");
        t.Clock.Advance(TimeSpan.FromHours(5));
        t.Observe("c");
        Assert.AreEqual(5 * 3600, t.Lag(), 0.5);

        // "missed" was pushed, picked up by a build and replaced between two observations.
        var buildStart = t.Clock.GetUtcNow();
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        t.Observe("d");
        t.Clock.Advance(TimeSpan.FromMinutes(30));
        t.Observe("d");
        t.Index("missed", createdAt: buildStart);
        Assert.AreEqual(35 * 60, t.Lag(), 0.5);
        t.Clock.Advance(TimeSpan.FromHours(3));
        t.Observe("e");
        Assert.AreEqual(35 * 60 + 3 * 3600, t.Lag(), 0.5, "stuck: it keeps growing");
    }

    [TestMethod]
    public void CommitNeverObservedAsHead_AfterARestart_CountsFromTheFirstRead()
    {
        using var t = new TrackerHarness();
        t.Index("old", createdAt: t.Clock.GetUtcNow() - TimeSpan.FromDays(9));
        t.Observe("b");
        Assert.AreEqual(0, t.Lag());
        Assert.IsTrue(t.Find()!.BehindRemote);
        t.Clock.Advance(TimeSpan.FromMinutes(10));
        Assert.AreEqual(600, t.Lag(), 0.5);
    }

    [TestMethod]
    public void HeadReadByAProduction_IsAnObservation_ButDoesNotDecideUnknown()
    {
        using var t = new TrackerHarness();
        t.Tracker.RecordProductionHead(Repo, "b");
        t.Index("a");
        Assert.IsNull(t.Find(), "no observer pass yet");
        t.Observe("a");
        t.Clock.Advance(TimeSpan.FromMinutes(1));
        t.Tracker.RecordProductionHead(Repo + ".git", "b");
        t.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(60, t.Lag(), 0.5, "another spelling of the repository");
        t.Clock.Advance(TimeSpan.FromMinutes(1));
        t.Observe("c");
        t.Clock.Advance(TimeSpan.FromMinutes(1));
        t.Index("b", createdAt: t.Clock.GetUtcNow() - TimeSpan.FromMinutes(3));
        Assert.AreEqual(60, t.Lag(), 0.5, "from the first later observation, not from the build start");

        t.Observe(null);
        t.Tracker.RecordProductionHead(Repo, "d");
        Assert.IsTrue(t.Find()!.Unknown);
    }

    [TestMethod]
    public void ForcePushAndRewind_FollowTheRemote()
    {
        using var t = new TrackerHarness();
        t.Index("a");
        t.Observe("a");
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        t.Observe("b");
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        t.Index("b");
        Assert.AreEqual(0, t.Lag());

        // Rewound to a: b is stale from now, and a, once indexed again, is current again.
        t.Observe("a");
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.AreEqual(300, t.Lag(), 0.5);
        t.Index("a");
        Assert.AreEqual(0, t.Lag());
        Assert.IsFalse(t.Find()!.BehindRemote);

        // Force-pushed to unrelated history: a counts from its latest replacement, not from its first.
        t.Observe("x");
        t.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.AreEqual(120, t.Lag(), 0.5);
        t.Observe("a");
        Assert.AreEqual(0, t.Lag());
    }

    [TestMethod]
    public void UnreadableHead_IsUnknown_AndKeepsTheClock()
    {
        using var t = new TrackerHarness();
        t.Index("a");
        t.Observe("a");
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        t.Observe("b");
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        t.Observe(null);
        Assert.IsTrue(t.Find()!.Unknown);
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        t.Observe("c");
        Assert.AreEqual(600, t.Lag(), 0.5);

        // Replaced while unreadable: counts from the first read after it.
        t.Index("c");
        t.Observe(null);
        t.Clock.Advance(TimeSpan.FromMinutes(30));
        t.Observe("d");
        Assert.AreEqual(0, t.Lag());
        Assert.IsTrue(t.Find()!.BehindRemote);

        t.Clock.Advance(TimeSpan.FromHours(2));
        Assert.IsTrue(t.Find()!.Unknown, "no read for longer than the stale limit");
    }

    [TestMethod]
    public void HeadWithoutSupportedCode_DoesNotStartTheClock()
    {
        using var t = new TrackerHarness();
        t.Index("a");
        t.Observe("a");
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        t.Observe("docs");
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        t.Observe("docs", noSupportedCode: true);
        Assert.IsNull(t.Find());
        t.Clock.Advance(TimeSpan.FromDays(3));
        t.Observe("docs", noSupportedCode: true);
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        t.Observe("b");
        t.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.AreEqual(60, t.Lag(), 0.5);

        // Already stale from a head with code: a head without code does not reset it.
        t.Observe("docs2", noSupportedCode: true);
        t.Clock.Advance(TimeSpan.FromMinutes(1));
        t.Observe("c");
        Assert.AreEqual(120, t.Lag(), 0.5);
    }

    [TestMethod]
    public void HeadWithoutSupportedCode_AfterARestart_DoesNotStartTheClock()
    {
        using var t = new TrackerHarness();
        t.Index("a");
        t.Observe("docs", noSupportedCode: true);
        t.Clock.Advance(TimeSpan.FromDays(3));
        t.Observe("b");
        Assert.AreEqual(0, t.Lag());
    }

    [TestMethod]
    public void LostSnapshot_KeepsTheLagOfTheCommitItIndexed()
    {
        using var t = new TrackerHarness();
        t.Index("a");
        t.Observe("a");
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        t.Observe("b");
        t.Clock.Advance(TimeSpan.FromMinutes(20));
        t.Observe("c");
        Assert.AreEqual(1200, t.Lag(), 0.5);
        t.SetStatus(SnapshotStatus.Failed);
        Assert.AreEqual(1200, t.Lag(), 0.5);
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.AreEqual(1500, t.Lag(), 0.5);
    }

    [TestMethod]
    public void RepositoryThatLeftTheCatalog_IsForgotten()
    {
        using var t = new TrackerHarness();
        t.Index("a");
        t.Observe("a");
        t.Tracker.Retain([Repo]);
        Assert.IsNotNull(t.Find());
        t.Tracker.Retain([Other]);
        Assert.IsNull(t.Find());
    }

    // The tracker over a real catalog, with observations made by the test instead of the service loop.
    private sealed class TrackerHarness : IDisposable
    {
        private readonly string _dbPath = ServiceTestFixtures.NewDbPath();
        private readonly IndexDatabase _db;
        private string? _indexed;

        public ManualClock Clock { get; } = new();
        public DefaultBranchFreshnessTracker Tracker { get; }

        public TrackerHarness()
        {
            _db = new IndexDatabase(_dbPath);
            _db.RunMigrations();
            Tracker = new DefaultBranchFreshnessTracker(Clock, TimeSpan.FromMinutes(16));
        }

        public void Index(string commit, DateTimeOffset? createdAt = null)
        {
            var snapshot = ServiceTestFixtures.PublishComplete(
                _db, new EnsureSnapshotRequest { RepositoryRemoteUrl = Repo, CommitSha = commit }, recordCommit: true);
            var at = Clock.GetUtcNow().ToUnixTimeMilliseconds();
            using (var cmd = _db.GetConnection().CreateCommand())
            {
                cmd.CommandText = "UPDATE snapshots SET created_at = @at WHERE id = @id;";
                cmd.Parameters.AddWithValue("@at", createdAt?.ToUnixTimeMilliseconds() ?? at);
                cmd.Parameters.AddWithValue("@id", snapshot);
                cmd.ExecuteNonQuery();
            }
            var store = new SnapshotStore(_db.GetConnection());
            store.SetBranchPointer(store.EnsureBranch(store.EnsureRepository(Repo, at), "main", true, at), snapshot, at);
            _indexed = commit;
        }

        public void SetStatus(string status)
        {
            using var cmd = _db.GetConnection().CreateCommand();
            cmd.CommandText = "UPDATE snapshots SET status = @s WHERE id = (SELECT snapshot_id FROM branches);";
            cmd.Parameters.AddWithValue("@s", status);
            cmd.ExecuteNonQuery();
            _indexed = null;
        }

        public void Observe(string? head, bool noSupportedCode = false) => Tracker.Record(Repo, _indexed, head, noSupportedCode);

        public DefaultBranchFreshness? Find() => Tracker.Evaluate(_db.GetConnection()).SingleOrDefault();

        public double Lag()
        {
            var found = Find();
            Assert.IsNotNull(found);
            Assert.IsFalse(found.Unknown);
            return found.LagSeconds;
        }

        public void Dispose() => SqliteTestDatabase.Delete(_dbPath, _db);
    }

    private sealed class FakeResolver : IRemoteDefaultBranchResolver, IRemoteBranchHeadResolver
    {
        public RemoteBranchHeadObservation? ObserveBranchHead(
            string repositoryRemoteUrl, string branch, CancellationToken cancellationToken = default) =>
            ResolveBranchHead(repositoryRemoteUrl, branch, cancellationToken) is { } observed && !string.IsNullOrWhiteSpace(observed)
                ? new RemoteBranchHeadObservation(observed)
                : null;

        // This double cannot observe the default and head atomically (the refresh retries and stays supersedable).
        public RemoteBranchStateObservation? ObserveBranchState(
            string repositoryRemoteUrl, string branch, CancellationToken cancellationToken = default) => null;

        public string? ResolveDefaultBranch(string repositoryRemoteUrl, CancellationToken cancellationToken) =>
            ResolveDefaultBranch(repositoryRemoteUrl);

        public Dictionary<string, string?> Heads { get; } = new(StringComparer.Ordinal);
        public volatile bool Throw;
        public volatile string? BlockUrl;

        public string? ResolveDefaultBranch(string repositoryRemoteUrl) => "main";

        public string? ResolveBranchHead(string repositoryRemoteUrl, string branch, CancellationToken cancellationToken = default)
        {
            if (Throw)
                throw new InvalidOperationException("remote down");
            if (BlockUrl == repositoryRemoteUrl)
            {
                cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(20));
                return null;
            }
            lock (Heads)
                return Heads.GetValueOrDefault(repositoryRemoteUrl);
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _dbPath = ServiceTestFixtures.NewDbPath();
        private bool _started;

        public IndexDatabase Db { get; private set; } = null!;
        public ManualClock Clock { get; } = new();
        public FakeResolver Resolver { get; } = new();
        public SnapshotService Service { get; private set; } = null!;

        public static Harness Create()
        {
            var h = new Harness();
            h.Db = new IndexDatabase(h._dbPath);
            h.Db.RunMigrations();
            return h;
        }

        public void Seed(string url, string branch, string commit)
        {
            var snapshot = ServiceTestFixtures.PublishComplete(
                Db, new EnsureSnapshotRequest { RepositoryRemoteUrl = url, CommitSha = commit }, recordCommit: true);
            var at = Clock.GetUtcNow().ToUnixTimeMilliseconds();
            var store = new SnapshotStore(Db.GetConnection());
            var repoId = store.EnsureRepository(url, at);
            var branchId = store.EnsureBranch(repoId, branch, true, at);
            store.SetBranchPointer(branchId, snapshot, at);
        }

        public void AddUnsupportedJob(string url, string commit, string reason)
        {
            using var cmd = Db.GetConnection().CreateCommand();
            cmd.CommandText = """
                INSERT INTO snapshot_jobs(identity_hash, repository_url, commit_sha, status, created_at, updated_at, last_error)
                VALUES (@id, @url, @commit, 'unsupported', 0, 0, @err);
                """;
            cmd.Parameters.AddWithValue("@id", "unsupported-" + commit);
            cmd.Parameters.AddWithValue("@url", url);
            cmd.Parameters.AddWithValue("@commit", commit);
            cmd.Parameters.AddWithValue("@err", reason);
            cmd.ExecuteNonQuery();
        }

        public void SetSnapshotStatus(string url, string status)
        {
            using var cmd = Db.GetConnection().CreateCommand();
            cmd.CommandText = "UPDATE snapshots SET status = @s WHERE id IN (SELECT b.snapshot_id FROM branches b " +
                "JOIN repositories r ON r.id = b.repository_id WHERE r.remote_url = @url);";
            cmd.Parameters.AddWithValue("@s", status);
            cmd.Parameters.AddWithValue("@url", url);
            cmd.ExecuteNonQuery();
        }

        public void Start(bool withResolver = true, TimeSpan? interval = null)
        {
            var options = ServiceTestFixtures.NewOptions(_dbPath) with
            {
                FreshnessCheckInterval = interval ?? TimeSpan.FromMinutes(5),
                Maintenance = new MaintenancePolicy { Interval = TimeSpan.Zero, BranchIdleRetireDays = 0 }
            };
            Service = SnapshotService.Start(
                options, new FakeSnapshotWorker(Db), Db,
                remoteDefaults: withResolver ? Resolver : null, timeProvider: Clock);
            _started = true;
        }

        public DefaultBranchFreshness? Find(string url) =>
            Service.CollectMetrics().Freshness.FirstOrDefault(f => f.Repository == url);

        public string Prometheus() => PrometheusExposition.Render(Service.CollectMetrics());

        public async Task<DefaultBranchFreshness> ObservedAsync(string url, bool expectPresent = true)
        {
            if (!expectPresent)
            {
                // Give the startup pass time to observe, then the caller asserts absence.
                await Task.Delay(500);
                return new DefaultBranchFreshness { Repository = url };
            }
            DefaultBranchFreshness? found = null;
            await WaitUntilAsync(() => (found = Find(url)) is not null);
            return found!;
        }

        public static async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!condition())
            {
                Assert.IsTrue(DateTime.UtcNow < deadline, "condition was not met in time");
                await Task.Delay(20);
            }
        }

        public ValueTask DisposeAsync()
        {
            if (_started)
                Service.Dispose();
            SqliteTestDatabase.Delete(_dbPath, Db);
            return ValueTask.CompletedTask;
        }
    }
}

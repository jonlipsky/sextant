using System.Diagnostics;
using Microsoft.Build.Locator;
using Sextant.Core;
using Sextant.Core.Platform;
using Sextant.Indexer;
using Sextant.Service.Contributions;
using Sextant.Service.Restore;
using Sextant.Store;

namespace Sextant.Service.Tests;

[TestClass]
public class ExternalLaneTests
{
    private const string Repo = "https://github.com/example/demo";
    private readonly ServiceOptions _options = ServiceTestFixtures.NewOptions(ServiceTestFixtures.NewDbPath()) with
    {
        ExternalRepositories = ["https://github.com/example/*"]
    };
    private string _root = null!;
    private EnsureSnapshotRequest _request = null!;

    private void Run(string tool, params string[] args)
    {
        var info = new ProcessStartInfo(tool) { WorkingDirectory = _root };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode);
    }

    [TestInitialize]
    public void Init()
    {
        _root = Directory.CreateDirectory(Path.Combine(_options.Volumes.CheckoutRoot, ServicePaths.RepoDirectoryName(Repo))).FullName;
        Run("git", "init", "-b", "main");
        Run("git", "remote", "add", "origin", Repo);
        File.WriteAllText(Path.Combine(_root, ".gitignore"), "obj/\nbin/\n");
        foreach (var name in new[] { "One", "Two" })
        {
            var dir = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
            File.WriteAllText(Path.Combine(dir, name + ".csproj"),
                """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
            File.WriteAllText(Path.Combine(dir, "Demo.cs"), $"namespace Demo; public class {name} {{ public void Run() {{ }} }}");
            File.WriteAllText(Path.Combine(_root, name + ".slnx"), $"<Solution><Project Path=\"{name}/{name}.csproj\" /></Solution>");
        }
        var consumer = Path.Combine(_root, "Two", "Two.csproj");
        File.WriteAllText(consumer, File.ReadAllText(consumer).Replace("</Project>",
            """<ItemGroup><ProjectReference Include="../One/One.csproj"/></ItemGroup></Project>"""));
        File.WriteAllText(Path.Combine(_root, "Both.slnx"),
            """<Solution><Project Path="One/One.csproj"/><Project Path="Two/Two.csproj"/></Solution>""");
        Run("git", "add", ".");
        Run("git", "-c", "user.name=Test", "-c", "user.email=test@example.org", "commit", "-m", "fixture");
        _request = ServiceTestFixtures.Request(Repo, GitStateProbe.Default.Capture(_root)!.Head, "main");
    }

    private static async Task<ExternalClaim> Claim(SnapshotService service)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            if (service.ClaimExternal() is { } claim) return claim;
            await Task.Delay(10, timeout.Token);
        }
    }

    [TestMethod]
    public async Task OtherRepositoryProgressesAndDuplicatesShareFallback()
    {
        using var db = new IndexDatabase(_options.CatalogDbPath);
        var worker = new FakeSnapshotWorker(db);
        using var service = SnapshotService.Start(_options, worker, db);
        var first = service.EnsureSnapshotAsync(_request);
        var claim = await Claim(service);
        var duplicate = service.EnsureSnapshotAsync(_request with { BranchName = "other" });
        Assert.IsNull(service.ClaimExternal());
        Assert.IsNull(service.RenewExternal(claim.AttemptId, "wrong"));
        Assert.IsNotNull(service.RenewExternal(claim.AttemptId, claim.Fence));
        var other = await service.EnsureSnapshotAsync(ServiceTestFixtures.Request()).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("complete", other.Status);
        Assert.IsTrue(service.FailExternal(claim.AttemptId, claim.Fence));
        Assert.IsFalse(service.FailExternal(claim.AttemptId, claim.Fence));
        Assert.AreEqual((await first).JobId, (await duplicate).JobId);
        Assert.AreEqual(2, worker.Calls);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task TimeoutFallsBackOnce(bool claimIt)
    {
        using var db = new IndexDatabase(_options.CatalogDbPath);
        var worker = new FakeSnapshotWorker(db);
        using var service = SnapshotService.Start(_options with
        {
            ExternalLease = TimeSpan.FromMilliseconds(100),
            ExternalPlacementTimeout = claimIt ? TimeSpan.FromMinutes(2) : TimeSpan.FromMilliseconds(500)
        }, worker, db);
        var job = service.EnsureSnapshotAsync(_request);
        var claim = claimIt ? await Claim(service) : null;
        Assert.AreEqual("complete", (await job.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        if (claim != null)
            Assert.AreEqual(409, await service.CompleteExternalAsync(claim.AttemptId, claim.Fence, Stream.Null, null, default));
        Assert.AreEqual(1, worker.Calls);
    }

    [TestMethod]
    public void ExactOwnerAndCapacity()
    {
        var lane = new ExternalLane(_options with { ExternalMaxConcurrent = 2 }, TimeProvider.System);
        Assert.IsNull(lane.Reserve(1, "https://github.com/example-other/demo"));
        Assert.IsNull(lane.Reserve(1, "https://github.com/example/demo/extra"));
        Assert.IsNotNull(lane.Reserve(1, Repo));
        Assert.IsNull(lane.Reserve(2, Repo));
        Assert.IsNotNull(lane.Reserve(3, Repo + "2"));
        Assert.IsNull(lane.Reserve(4, Repo + "3"));
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [TestMethod]
    public async Task PublicationAfterHardCapLosesFence()
    {
        var clock = new ManualClock();
        var lane = new ExternalLane(_options, clock);
        var attempt = lane.Reserve(1, Repo)!;
        var plan = new ExternalPlan(Repo, "commit", "tree", "main", [], [], 1, "1", null, "1");
        var offered = lane.OfferAsync(attempt, plan, default);
        var claim = lane.Claim()!;
        var cap = clock.Now + _options.ExternalHardCap;
        while (clock.Now + TimeSpan.FromMinutes(4) < cap)
        {
            clock.Now += TimeSpan.FromMinutes(4);
            Assert.IsTrue(lane.Renew(claim.AttemptId, claim.Fence) <= cap);
        }
        var artifact = ContributionTestFixtures.BuildArtifact(Repo, new string('a', 40), "linux",
            [new PayloadProjectSpec("One/One.csproj", "net10.0")]);
        var staged = await StagedContribution.ReadAsync(new MemoryStream(artifact.ToArray()), long.MaxValue,
            new ServicePaths(_options.Volumes), default);
        var result = lane.Submit(claim.AttemptId, claim.Fence, new ExternalUpload(staged, null))!;
        Assert.IsNotNull(await offered);
        clock.Now = cap;
        Assert.IsFalse(lane.Commit(attempt, () => Assert.Fail("expired attempt committed")));
        lane.Finish(attempt);
        Assert.IsFalse(await result);
        Assert.IsFalse(File.Exists(staged.PayloadPath));
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(33, "exceeding the 32-byte limit")]
    [DataRow(12, "bad magic")]
    public async Task RejectedUploadLogsReasonAndFallsBack(int bytes, string reason)
    {
        using var db = new IndexDatabase(_options.CatalogDbPath);
        var worker = new FakeSnapshotWorker(db);
        using var service = SnapshotService.Start(_options with
        {
            Contribution = new ContributionPolicy { MaxArtifactBytes = 32 }
        }, worker, db);
        var job = service.EnsureSnapshotAsync(_request);
        var claim = await Claim(service);
        var line = await AssertRejected(service, claim, new byte[bytes]);
        StringAssert.Contains(line, reason);
        Assert.AreEqual("complete", (await job).Status);
        Assert.AreEqual(1, worker.Calls);
    }

    private static async Task<string> AssertRejected(SnapshotService service, ExternalClaim claim, byte[] bytes)
    {
        var original = Console.Error;
        using var log = new StringWriter();
        try
        {
            Console.SetError(log);
            Assert.AreEqual(422, await service.CompleteExternalAsync(claim.AttemptId, claim.Fence,
                new MemoryStream(bytes), "private-token", default));
        }
        finally { Console.SetError(original); }

        var output = log.ToString();
        Assert.IsFalse(output.Contains(claim.Fence) || output.Contains("private-token"));
        return output.Split(Environment.NewLine).Single(l => l.StartsWith($"External attempt {claim.AttemptId} rejected:", StringComparison.Ordinal));
    }

    private async Task PublishLargeUpload(SnapshotService service, ExternalClaim claim, ContributionArtifact artifact)
    {
        // Extend a real provider catalog beyond its final page without allocating
        // padding. SQLite ignores the tail, so the same graph must still publish.
        using var input = new FileStream(ServiceTestFixtures.NewDbPath(), FileMode.CreateNew, FileAccess.ReadWrite);
        artifact.WriteTo(input);
        input.SetLength(256L * 1024 * 1024);
        input.Position = 0;
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var status = await service.CompleteExternalAsync(claim.AttemptId, claim.Fence, input, null, default);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.AreEqual(200, status);
        Assert.AreEqual(input.Length, input.Position);
        Assert.IsLessThan(64L * 1024 * 1024, allocated, $"allocated {allocated} bytes");
        Assert.IsFalse(Directory.EnumerateDirectories(_options.Volumes.ScratchRoot, "contrib-*").Any());
    }

    private sealed class HeldWindow(IAsyncDisposable window, Task resume) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await resume; }
            finally { await window.DisposeAsync(); }
        }
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BorrowedUploadRespectsProvidersBeingBuiltLocally(bool sharedProvider)
    {
        if (!MSBuildLocator.IsRegistered) MSBuildLocator.RegisterDefaults();
        if (sharedProvider) AddProvider();
        const string localRepo = "https://github.com/other/local";
        var localRoot = Path.Combine(_options.Volumes.CheckoutRoot, ServicePaths.RepoDirectoryName(localRepo));
        Run("git", "clone", "--local", _root, localRoot);
        Run("git", "-C", localRoot, "remote", "set-url", "origin", localRepo);
        if (sharedProvider)
        {
            Run("git", "-C", localRoot, "-c", "protocol.file.allow=always", "submodule", "update", "--init");
            Run("git", "-C", Path.Combine(localRoot, "vendor/lib"), "remote", "set-url", "origin", Library);
        }
        var solution = sharedProvider ? "solutions/Both.slnx" : "Both.slnx";
        Run("dotnet", "restore", Path.Combine(localRoot, solution));
        Run("dotnet", "restore", solution);
        var config = new SextantConfiguration();
        var options = _options with { DefaultConfigHash = IndexProfileDescriptor.FromConfiguration(config).ConfigurationHash };
        using var db = new IndexDatabase(options.CatalogDbPath);
        var indexer = new LocalIndexerSnapshotWorker(db, config,
            new PersistentVolumeCheckoutProvider(new ServicePaths(options.Volumes)));
        var localRequest = _request with { RepositoryRemoteUrl = localRepo };
        var checkpointIdentity = localRequest.ToIdentity(options.DefaultConfigHash);
        if (sharedProvider)
            checkpointIdentity = checkpointIdentity with
            {
                RepositoryRemoteUrl = Library, CommitSha = GitStateProbe.Default.Capture(Path.Combine(_root, "vendor/lib"))!.Head,
                TreeSha = null
            };
        var staging = new TaskCompletionSource<SnapshotRow>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new FakeSnapshotWorker(db)
        {
            AsyncBehavior = (self, request, ct) =>
            {
                var hash = request.ToIdentity(options.DefaultConfigHash).Hash;
                // Hold the first real indexer checkpoint AFTER registration committed pending rows.
                IAsyncDisposable Checkpoint(long? run, IReadOnlySet<long>? providers)
                {
                    var row = staging.Task.IsCompleted ? null :
                        new SnapshotStore(db.GetConnection()).GetByIdentityHash(checkpointIdentity.Hash);
                    var window = request.AllowExternalPublish!(run, providers);
                    if (row is not { Status: SnapshotStatus.Pending }) return window;
                    if (sharedProvider) Assert.IsTrue(providers!.Contains(row.RepositoryId));
                    staging.SetResult(row);
                    return new HeldWindow(window, resume.Task.WaitAsync(ct));
                }
                return indexer.ProduceAsync(request with { AllowExternalPublish = Checkpoint }, hash,
                    Directory.CreateDirectory(Path.Combine(options.Volumes.ScratchRoot, "local")).FullName, ct);
            }
        };
        using var service = SnapshotService.Start(options, worker, db);
        service.EnableWriterTurnGuardForTesting();
        var job = service.EnsureSnapshotAsync(_request);
        var claim = await Claim(service);
        var artifact = await ContributionCapture.CaptureAsync(new ContributionCaptureRequest
        {
            Plan = claim.Plan, CheckoutRoot = _root, SolutionPath = Path.Combine(_root, claim.Plan.Solutions[0]),
            RepositoryRemoteUrl = Repo, CommitSha = claim.Plan.Commit, TreeSha = claim.Plan.Tree, BranchName = "main",
            Provenance = new() { Tenant = Repo, Producer = "test" }
        }, config);
        var local = service.EnsureSnapshotAsync(localRequest);
        var limit = TimeSpan.FromSeconds(30);
        try
        {
            await staging.Task.WaitAsync(limit);
            if (sharedProvider)
            {
                var line = await AssertRejected(service, claim, artifact.ToArray()).WaitAsync(limit);
                StringAssert.Contains(line, "provider is being built by an in-flight local production");
                Assert.AreEqual(1, worker.Calls, "The fallback must wait for the lender.");
            }
            else
            {
                Assert.AreEqual(200, await service.CompleteExternalAsync(claim.AttemptId, claim.Fence,
                    new MemoryStream(artifact.ToArray()), null, default).WaitAsync(limit));
                var published = await job.WaitAsync(limit);
                Assert.AreEqual("complete", published.Status, published.Reason);
                Assert.AreEqual(claim.AttemptId, service.GetStatus(published.JobId)!.Timings!.External!.AttemptId);
            }
            Assert.IsFalse(local.IsCompleted);
            var running = service.GetStatusByIdentity(localRequest.ToIdentity(options.DefaultConfigHash).Hash)!.Job;
            Assert.AreEqual(SnapshotJobStatus.Running, running.Status);
            Assert.IsNull(running.SnapshotId);
        }
        finally { resume.TrySetResult(); }

        var indexed = await local.WaitAsync(limit);
        Assert.AreEqual("complete", indexed.Status, indexed.Reason);
        var result = await job.WaitAsync(limit);
        Assert.AreEqual("complete", result.Status, result.Reason);
        Assert.AreNotEqual(result.SnapshotId, indexed.SnapshotId);
        Assert.AreEqual(sharedProvider ? 2 : 1, worker.Calls);
        if (sharedProvider)
        {
            var staged = await staging.Task;
            using var reader = db.CreateReadOnlyConnection();
            var snapshots = new SnapshotStore(reader);
            var provider = snapshots.GetById(staged.Id)!;
            Assert.AreEqual(SnapshotStatus.Complete, provider.Status);
            Assert.AreEqual(staged.RunId, provider.RunId);
            Assert.AreEqual(snapshots.GetById(indexed.SnapshotId!.Value)!.RunId, provider.RunId);
            ProviderGraph(db, indexed.SnapshotId.Value, Path.Combine(localRoot, solution));
            ProviderGraph(db, result.SnapshotId!.Value, Path.Combine(_root, solution));
        }
        Assert.AreEqual(0, service.WriterTraceViolationsForTesting);
    }

    [TestMethod]
    public async Task RejectedBorrowedUploadReturnsWriterBeforeLocalFallback()
    {
        using var db = new IndexDatabase(_options.CatalogDbPath);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = false;
        var worker = new FakeSnapshotWorker(db)
        {
            AsyncBehavior = async (self, request, ct) =>
            {
                if (request.RepositoryRemoteUrl != Repo)
                {
                    await using (request.AllowExternalPublish!(null))
                    {
                        started.SetResult();
                        await self.Gate.Task.WaitAsync(ct);
                    }
                }
                else
                    Assert.IsTrue(published, "Fallback started before the original worker published.");
                var id = ServiceTestFixtures.PublishComplete(db, request);
                published = true;
                return SnapshotWorkResult.Complete(id);
            }
        };
        using var service = SnapshotService.Start(_options, worker, db);
        service.EnableWriterTurnGuardForTesting();
        var job = service.EnsureSnapshotAsync(_request);
        var claim = await Claim(service);
        var other = service.EnsureSnapshotAsync(ServiceTestFixtures.Request());
        var limit = TimeSpan.FromSeconds(10);
        try
        {
            await started.Task.WaitAsync(limit);
            var wrong = ContributionTestFixtures.BuildArtifact(Repo, new string('a', 40), "linux",
                [new PayloadProjectSpec("One/One.csproj", "net10.0")]);
            Assert.AreEqual(422, await service.CompleteExternalAsync(claim.AttemptId, claim.Fence,
                new MemoryStream(wrong.ToArray()), null, default).WaitAsync(limit));
            Assert.AreEqual(1, worker.Calls);
        }
        finally { worker.Gate.TrySetResult(); }
        Assert.AreEqual("complete", (await other.WaitAsync(limit)).Status);
        Assert.AreEqual("complete", (await job.WaitAsync(limit)).Status);
        Assert.AreEqual(2, worker.Calls);
        Assert.AreEqual(0, service.WriterTraceViolationsForTesting);
    }

    [TestMethod]
    public async Task MismatchedContributionFallsBack()
    {
        using var db = new IndexDatabase(_options.CatalogDbPath);
        var worker = new FakeSnapshotWorker(db);
        using var service = SnapshotService.Start(_options, worker, db);
        var job = service.EnsureSnapshotAsync(_request);
        var claim = await Claim(service);
        var wrong = ContributionTestFixtures.BuildArtifact(Repo, new string('a', 40), "linux",
            [new PayloadProjectSpec("One/One.csproj", "net10.0")]);
        Assert.AreEqual(422, await service.CompleteExternalAsync(claim.AttemptId, claim.Fence,
            new MemoryStream(wrong.ToArray()), null, default));
        Assert.AreEqual("complete", (await job).Status);
        Assert.AreEqual(1, worker.Calls);
        Assert.IsNull(service.RenewExternal(claim.AttemptId, claim.Fence));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RestartReplaysLocally(bool disable)
    {
        using var db = new IndexDatabase(_options.CatalogDbPath);
        var worker = new FakeSnapshotWorker(db);
        ExternalClaim claim;
        using (var service = SnapshotService.Start(_options, worker, db))
        {
            var job = service.EnsureSnapshotAsync(_request);
            claim = await Claim(service);
            service.StopProduction();
            try { await job; } catch (OperationCanceledException) { }
        }
        Assert.AreEqual(0, worker.Calls);
        using var restarted = SnapshotService.Start(disable ? _options with { ExternalRepositories = [] } : _options, worker, db);
        Assert.IsNull(restarted.RenewExternal(claim.AttemptId, claim.Fence));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (worker.Calls == 0) await Task.Delay(20, timeout.Token);
        Assert.AreEqual("complete", (await restarted.EnsureSnapshotAsync(_request)).Status);
        Assert.AreEqual(1, worker.Calls);
    }

    [TestMethod]
    public void FloorRequiresEveryLiteralAndOnlyAllowsAmbiguousExtras()
    {
        var literal = new CoveredProject("Lib.csproj", "net10.0");
        var other = new CoveredProject("Inherited.csproj", "net9.0");
        var plan = new ExternalPlan(Repo, "commit", "tree", "main", [], [literal], 1, "1", null, "1")
        {
            AmbiguousProjects = [other.Path]
        };
        Assert.IsTrue(plan.AcceptsProjects([literal]));
        Assert.IsTrue(plan.AcceptsProjects([literal, other, other with { Framework = "net10.0" }]));
        Assert.IsFalse(plan.AcceptsProjects([other]));
        Assert.IsFalse(plan.AcceptsProjects([literal, literal with { Framework = "net8.0" }]));
        Assert.IsFalse(plan.AcceptsProjects([literal, other with { Path = "Unexpected.csproj" }]));
    }

    [TestMethod]
    [DataRow("<TargetFrameworks>net10.0;$(OtherFramework)</TargetFrameworks>")]
    [DataRow("<TargetFramework>net9.0</TargetFramework><TargetFramework>net10.0</TargetFramework>")]
    public void AmbiguousDeclarationDoesNotDiluteOtherProjects(string declaration)
    {
        File.WriteAllText(Path.Combine(_root, "One", "One.csproj"),
            $"<Project><PropertyGroup>{declaration}</PropertyGroup></Project>");
        Run("git", "-c", "user.name=Test", "-c", "user.email=test@example.org", "commit", "-am", "frameworks");
        var request = _request with { CommitSha = GitStateProbe.Default.Capture(_root)!.Head };
        var provider = new PersistentVolumeCheckoutProvider(new ServicePaths(_options.Volumes));
        Assert.IsTrue(provider.TryResolve(request, out var resolution));
        var plan = ExternalPlan.Create(request, resolution, null)!;
        CollectionAssert.AreEqual(new[] { "One/One.csproj" }, plan.AmbiguousProjects);
        CollectionAssert.AreEqual(new[] { new CoveredProject("Two/Two.csproj", "net10.0") }, plan.Projects);
    }

    [TestMethod]
    [DataRow("$(LibraryPath)/Lib/Lib.csproj")]
    [DataRow("@(Libraries)")]
    [DataRow("../Missing/Missing.csproj")]
    [DataRow("../../../Outside/Outside.csproj")]
    public void AnUnfollowableProjectReferenceMakesItsProjectAmbiguousInsteadOfVoidingThePlan(string include)
    {
        File.WriteAllText(Path.Combine(_root, "One", "One.csproj"),
            $"<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>" +
            $"<ItemGroup><ProjectReference Include=\"{include}\" /></ItemGroup></Project>");
        Run("git", "-c", "user.name=Test", "-c", "user.email=test@example.org", "commit", "-am", "reference");
        var request = _request with { CommitSha = GitStateProbe.Default.Capture(_root)!.Head };
        var provider = new PersistentVolumeCheckoutProvider(new ServicePaths(_options.Volumes));
        Assert.IsTrue(provider.TryResolve(request, out var resolution));
        var plan = ExternalPlan.Create(request, resolution, null);
        Assert.IsNotNull(plan, "one unfollowable reference must not void the whole plan");
        CollectionAssert.AreEqual(new[] { "One/One.csproj" }, plan.AmbiguousProjects);
        CollectionAssert.AreEqual(new[] { new CoveredProject("Two/Two.csproj", "net10.0") }, plan.Projects);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public void UnverifiedSubmoduleWithProjectsStillPreventsPlacement(bool withProject, bool eligible)
    {
        File.WriteAllText(Path.Combine(_root, ".gitmodules"), "[submodule \"Lib\"]\n\tpath = External/Lib\n\turl = ../Lib.git\n");
        var lib = Directory.CreateDirectory(Path.Combine(_root, "External", "Lib")).FullName;
        File.WriteAllText(Path.Combine(lib, withProject ? "Lib.csproj" : "README.md"), "<Project />");
        Run("git", "init", "-q", lib); // a populated submodule has its own repository
        Run("git", "add", ".gitmodules");
        Run("git", "-c", "user.name=Test", "-c", "user.email=test@example.org", "commit", "-m", "submodule");
        var request = _request with { CommitSha = GitStateProbe.Default.Capture(_root)!.Head };
        var provider = new PersistentVolumeCheckoutProvider(new ServicePaths(_options.Volumes));
        Assert.IsTrue(provider.TryResolve(request, out var resolution));
        Assert.AreEqual(eligible, ExternalPlan.Create(request, resolution, null) != null);
    }

    private const string Library = "https://github.com/example/library";

    private void AddProvider()
    {
        var origin = Directory.CreateDirectory(ServiceTestFixtures.NewDataRoot()).FullName;
        Run("git", "init", "-b", "main", origin);
        File.WriteAllText(Path.Combine(origin, ".gitignore"), "obj/\nbin/\n");
        File.Copy(Path.Combine(_root, "One", "One.csproj"), Path.Combine(origin, "Lib.csproj"));
        File.WriteAllText(Path.Combine(origin, "Lib.cs"),
            "namespace Library; public class Api { public static int Read() => 42; } public class Unused : Api { }");
        Run("git", "-C", origin, "add", ".");
        Run("git", "-C", origin, "-c", "user.name=Test", "-c", "user.email=test@example.org", "commit", "-m", "library");
        Run("git", "-c", "protocol.file.allow=always", "submodule", "add", origin, "vendor/lib");
        Run("git", "-C", "vendor/lib", "remote", "set-url", "origin", Library);
        var app = Path.Combine(_root, "Two", "Two.csproj");
        File.WriteAllText(app, File.ReadAllText(app).Replace("</ItemGroup>",
            """<ProjectReference Include="../vendor/lib/Lib.csproj"/></ItemGroup>"""));
        File.WriteAllText(Path.Combine(_root, "Two", "Demo.cs"),
            "namespace Demo; public class Two { public int Run() => Library.Api.Read(); }");
        File.Delete(Path.Combine(_root, "One.slnx"));
        File.Delete(Path.Combine(_root, "Two.slnx"));
        File.Delete(Path.Combine(_root, "Both.slnx"));
        Directory.CreateDirectory(Path.Combine(_root, "solutions"));
        File.WriteAllText(Path.Combine(_root, "solutions", "Both.slnx"),
            """<Solution><Project Path="../One/One.csproj"/><Project Path="../Two/Two.csproj"/><Project Path="../vendor/lib/Lib.csproj"/></Solution>""");
        Run("git", "add", ".");
        Run("git", "-c", "user.name=Test", "-c", "user.email=test@example.org", "commit", "-m", "use library");
        _request = _request with { CommitSha = GitStateProbe.Default.Capture(_root)!.Head, IsDefaultBranch = true };
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow(SnapshotStatus.Pending, false)]
    [DataRow(SnapshotStatus.Failed, false)]
    [DataRow(SnapshotStatus.Partial, false)]
    [DataRow(SnapshotStatus.Failed, true)]
    public async Task ExternalPublishRestagesOrphanedProviderAtomically(string status, bool reject)
    {
        if (!MSBuildLocator.IsRegistered) MSBuildLocator.RegisterDefaults();
        AddProvider();
        var config = new SextantConfiguration();
        var options = _options with { DefaultConfigHash = IndexProfileDescriptor.FromConfiguration(config).ConfigurationHash };
        using var db = new IndexDatabase(options.CatalogDbPath);
        db.RunMigrations();
        var conn = db.GetConnection();
        var snapshots = new SnapshotStore(conn);
        var coverage = new SnapshotCoverageStore(conn);
        var runs = new IndexRunStore(conn);
        var run = runs.BeginRun("full", 1);
        var identity = _request.ToIdentity(options.DefaultConfigHash) with
        {
            RepositoryRemoteUrl = Library, CommitSha = GitStateProbe.Default.Capture(Path.Combine(_root, "vendor/lib"))!.Head,
            TreeSha = null
        };
        var repo = snapshots.EnsureProviderRepository(Library, 1);
        var commit = snapshots.EnsureCommit(repo, identity.CommitSha, null, 1);
        var (id, _, _) = snapshots.BeginPending(identity, repo, commit, run, 1, isProvider: true);
        // A crashed run can leave committed project batches, including the same file the capture imports.
        var project = new ProjectIdentity
        {
            GitRemoteUrl = Library, RepoRelativePath = "Lib.csproj", TargetFramework = "net10.0",
            CanonicalId = CanonicalIdGenerator.Generate(Library, "Lib.csproj", "net10.0")
        };
        var logical = snapshots.EnsureLogicalProject(repo, project.CanonicalId, project.RepoRelativePath, project.TargetFramework, 1);
        var version = new ProjectStore(conn).UpsertSnapshotProject(project, id, logical, 1);
        snapshots.MapProject(id, version);
        var file = new FileStore(conn).ResolveFileVersionId(version, "Lib.cs", new byte[32]);
        coverage.Record(id, new SnapshotCoverage { Verdict = SnapshotCoverageVerdict.Partial, Reasons = ["old"] }, 1);
        snapshots.MarkStatus(id, status);
        var original = snapshots.GetById(id);
        if (reject)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TEMP TRIGGER reject_provider BEFORE UPDATE OF status ON snapshots
                WHEN NEW.is_provider = 1 AND NEW.status = 'complete' BEGIN SELECT RAISE(IGNORE); END;
                """;
            cmd.ExecuteNonQuery();
        }

        var worker = new FakeSnapshotWorker(db, FakeSnapshotWorker.Unsupported("no local rebuild"));
        using var service = SnapshotService.Start(options, worker, db);
        Assert.AreEqual(IndexRunState.Abandoned, runs.GetById(run)!.Status);
        var job = service.EnsureSnapshotAsync(_request);
        var claim = await Claim(service);
        var solution = Path.Combine(_root, claim.Plan.Solutions.Single());
        var artifact = await ContributionCapture.CaptureAsync(new ContributionCaptureRequest
        {
            Plan = claim.Plan, CheckoutRoot = _root, SolutionPath = solution, RepositoryRemoteUrl = Repo,
            CommitSha = claim.Plan.Commit, TreeSha = claim.Plan.Tree, BranchName = "main",
            Provenance = new() { Tenant = Repo, Producer = "test" }
        }, config);

        if (reject)
        {
            StringAssert.Contains(await AssertRejected(service, claim, artifact.ToArray()), "provider snapshot could not be completed");
            await job;
            Assert.AreEqual(original, snapshots.GetById(id));
            Assert.AreEqual("old", coverage.Get(id)!.Reasons.Single());
            Assert.AreEqual(version, snapshots.GetSnapshotProjectIds(id).Single());
            CollectionAssert.AreEqual(new byte[32], new FileStore(conn).GetFileVersion(file)!.Value.contentHash);
            Assert.AreEqual(1, snapshots.GetSnapshotsForRetention().Count);
            Assert.AreEqual(1, runs.GetAllRuns().Count);
            return;
        }

        Assert.AreEqual(200, await service.CompleteExternalAsync(claim.AttemptId, claim.Fence,
            new MemoryStream(artifact.ToArray()), null, default));
        var result = await job;
        Assert.AreEqual("complete", result.Status, result.Reason);
        Assert.AreEqual(0, worker.Calls);
        var parent = snapshots.GetById(result.SnapshotId!.Value)!;
        var provider = snapshots.GetById(id)!;
        Assert.AreEqual(SnapshotStatus.Complete, parent.Status);
        Assert.AreEqual(SnapshotStatus.Complete, provider.Status);
        Assert.AreEqual(runs.GetLastCompleteRun()!.Id, provider.RunId);
        Assert.AreEqual(parent.RunId, provider.RunId);
        Assert.AreEqual(SnapshotCoverageVerdict.Complete, coverage.Get(id)!.Verdict);
        Assert.AreEqual(id, new SnapshotDependencyStore(conn).GetByConsumerSnapshot(parent.Id).Single().ProviderSnapshotId);
        ProviderGraph(db, parent.Id, solution);
    }

    [TestMethod]
    public void DirtyProviderPreventsPlacementAndInvalidatesAnExistingPlan()
    {
        AddProvider();
        var checkout = new PersistentVolumeCheckoutProvider(new ServicePaths(_options.Volumes));
        Assert.IsTrue(checkout.TryResolve(_request, out var resolution));
        var plan = ExternalPlan.Create(_request, resolution, null)!;
        Assert.IsTrue(plan.MatchesProviders(_root));
        File.AppendAllText(Path.Combine(_root, "vendor", "lib", "Lib.cs"), "// local edit");
        Assert.IsFalse(plan.MatchesProviders(_root));
        Assert.IsNull(ExternalPlan.Create(_request, resolution, null));
    }

    private sealed class ParentOnlyAuthorizer : IContributionAuthorizer
    {
        public ContributionAuthorization Authorize(ContributionAuthContext context) =>
            context.RepositoryRemoteUrl == Repo ? ContributionAuthorization.Allow() : ContributionAuthorization.Deny("provider");
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow("kernel", null)]
    [DataRow("legacy-match", null)]
    [DataRow("legacy-mismatch", "toolchain fingerprint (no runtime metadata)")]
    [DataRow("family", "toolchain OS family")]
    [DataRow("arch", null)]
    [DataRow("framework", "toolchain framework")]
    [DataRow("capability-arch", null)]
    [DataRow("legacy-capability-arch", "capability fingerprint")]
    [DataRow("capability-workloads", "capability fingerprint (workloads)")]
    [DataRow("capability-sdk", "capability fingerprint (SDK feature bands)")]
    [DataRow("capability-inconsistent", "capability metadata does not match the payload fingerprint")]
    [DataRow("inconsistent", "toolchain metadata does not match the payload fingerprint")]
    public async Task FreshProviderRequiresCompatibleRuntimeAndCapability(string scenario, string? rejection)
    {
        if (!MSBuildLocator.IsRegistered) MSBuildLocator.RegisterDefaults();
        AddProvider();
        var config = new SextantConfiguration();
        var capability = WorkerCapability.LocalDefault;
        var otherArch = capability with { Architecture = capability.Architecture == "x64" ? "arm64" : "x64" };
        var captured = scenario switch
        {
            "arch" or "capability-arch" or "legacy-capability-arch" => otherArch,
            "capability-workloads" => otherArch with { InstalledWorkloads = ["macos"] },
            "capability-sdk" => capability with { SdkFeatureBands = ["8.0.400"] },
            _ => capability
        };
        var options = _options with
        {
            DefaultConfigHash = IndexProfileDescriptor.FromConfiguration(config).ConfigurationHash,
            DefaultCapabilityFingerprint = capability.Fingerprint
        };
        var checkout = new PersistentVolumeCheckoutProvider(new ServicePaths(options.Volumes));
        using var db = new IndexDatabase(options.CatalogDbPath);
        using var service = SnapshotService.Start(options, new LocalIndexerSnapshotWorker(db, config, checkout,
            capability: capability), db);
        var job = service.EnsureSnapshotAsync(_request);
        var claim = await Claim(service);
        var plan = claim.Plan;
        var artifact = await ContributionCapture.CaptureAsync(new ContributionCaptureRequest
        {
            Plan = plan, CheckoutRoot = _root, SolutionPath = Path.Combine(_root, plan.Solutions[0]),
            RepositoryRemoteUrl = Repo, CommitSha = plan.Commit, TreeSha = plan.Tree, BranchName = "main",
            Capability = captured,
            Provenance = new() { Tenant = Repo, Producer = "test" }
        }, config);
        var local = ToolchainRuntime.Current;
        Assert.AreEqual(local, artifact.Manifest.ProviderRuntime);
        Assert.AreEqual(captured.Fingerprint, artifact.Manifest.ProviderCapability?.Fingerprint);
        if (scenario is "legacy-match" or "legacy-mismatch" or "legacy-capability-arch" or "capability-inconsistent")
        {
            artifact = ContributionArtifact.Create(artifact.Manifest with
            {
                ProviderCapability = scenario == "capability-inconsistent" ? otherArch : null
            }, artifact.Payload.ToArray());
        }
        var worker = scenario switch
        {
            "family" => local with { OsFamily = local.OsFamily == "linux" ? "windows" : "linux" },
            "arch" => local with { OsArchitecture = local.OsArchitecture == "X64" ? "Arm64" : "X64" },
            "framework" => local with { FrameworkDescription = ".NET 8.0.1" },
            "kernel" or "legacy-mismatch" or "inconsistent" => local with { OsDescription = local.OsDescription + " other-kernel" },
            _ => local
        };
        var pin = plan.Providers.Single();
        artifact = WithProviderRuntime(artifact, pin, worker, scenario switch
        {
            "legacy-match" or "legacy-mismatch" => null,
            "inconsistent" => local,
            _ => worker
        });
        if (rejection == null)
            Assert.AreEqual(200, await service.CompleteExternalAsync(claim.AttemptId, claim.Fence,
                new MemoryStream(artifact.ToArray()), null, default));
        else
        {
            var line = await AssertRejected(service, claim, artifact.ToArray());
            StringAssert.Contains(line, "new provider " + rejection);
            if (scenario is not ("inconsistent" or "capability-inconsistent"))
            {
                var (actual, expected) = scenario switch
                {
                    "family" => (worker.OsFamily, local.OsFamily),
                    "framework" => (worker.FrameworkDescription, local.FrameworkDescription),
                    "capability-workloads" or "capability-sdk" or "legacy-capability-arch" =>
                        (artifact.Manifest.CapabilityFingerprint, capability.Fingerprint),
                    _ => (worker.Fingerprint(), ToolchainFingerprint.Current)
                };
                StringAssert.Contains(line, $"worker={actual}, service={expected}");
            }
        }

        var result = await job;
        Assert.AreEqual("complete", result.Status, result.Reason);
        Assert.AreEqual(rejection == null, service.GetStatus(result.JobId)!.Timings?.External != null);
        var provider = _request.ToIdentity(options.DefaultConfigHash, capability.Fingerprint) with
        {
            RepositoryRemoteUrl = pin.Repository, CommitSha = pin.Commit, TreeSha = null
        };
        var stored = new SnapshotStore(db.GetConnection()).GetByIdentityHash(provider.Hash);
        Assert.IsTrue(stored is { IsProvider: true, Status: SnapshotStatus.Complete });
        Assert.AreEqual(ToolchainFingerprint.Current, stored.ToolchainFingerprint);
        Assert.AreEqual(capability.Fingerprint, stored.CapabilityFingerprint);
    }

    // Simulate a capture on another host, including both payload identities and the provider section.
    private static ContributionArtifact WithProviderRuntime(ContributionArtifact artifact, ExternalProvider pin,
        ToolchainRuntime runtime, ToolchainRuntime? reported)
    {
        var path = ServiceTestFixtures.NewDbPath();
        File.WriteAllBytes(path, artifact.Payload.ToArray());
        var main = artifact.Manifest;
        var identity = main.ToSnapshotIdentity() with
        {
            ToolchainFingerprint = runtime.Fingerprint(), CapabilityFingerprint = main.CapabilityFingerprint
        };
        var provider = identity with { RepositoryRemoteUrl = pin.Repository, CommitSha = pin.Commit, TreeSha = null };
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE snapshots SET toolchain_fingerprint = @toolchain,
                    identity_hash = CASE WHEN is_provider = 1 THEN @provider ELSE @main END
                """;
            cmd.Parameters.AddWithValue("@toolchain", identity.ToolchainFingerprint);
            cmd.Parameters.AddWithValue("@provider", provider.Hash);
            cmd.Parameters.AddWithValue("@main", identity.Hash);
            Assert.AreEqual(2, cmd.ExecuteNonQuery());
            main = main with
            {
                ToolchainFingerprint = identity.ToolchainFingerprint, PayloadSnapshotIdentityHash = identity.Hash,
                ProviderRuntime = reported,
                PayloadSections = ContributionManifestBuilder.Providers(conn, main)
                    .Select(ContributionManifestBuilder.ProviderSection).ToArray()
            };
        }
        return ContributionArtifact.Create(main, File.ReadAllBytes(path));
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow("publish")]
    [DataRow("interrupted-growth")]
    [DataRow("unauthorized")]
    [DataRow("missing-edge")]
    [DataRow("orphan-edge")]
    [DataRow("missing-both")]
    [DataRow("inactive")]
    [DataRow("build-only")]
    [DataRow("skipped-consumer")]
    [DataRow("unused-symbol")]
    [DataRow("unmatched-relationship")]
    [DataRow("unmatched-symbol")]
    public async Task ProviderPublicationAndFallbackMatchLocal(string scenario)
    {
        if (!MSBuildLocator.IsRegistered) MSBuildLocator.RegisterDefaults();
        AddProvider();
        if (scenario is "inactive" or "build-only" or "skipped-consumer")
        {
            // Two still uses the library. One has a literal reference that Roslyn
            // does not emit, or a third consumer fails before entering the graph.
            if (scenario == "skipped-consumer") AddUnavailableTargets();
            var name = scenario == "skipped-consumer" ? "Broken" : "One";
            var path = Path.Combine(_root, name, name + ".csproj");
            var metadata = scenario switch
            {
                "inactive" => """Condition="'$(TargetFramework)' == 'net9.0'" """,
                "build-only" => """ReferenceOutputAssembly="false" """,
                _ => ""
            };
            File.WriteAllText(path, File.ReadAllText(path).Replace("</Project>",
                $"""<ItemGroup><ProjectReference Include="../vendor/lib/Lib.csproj" {metadata}/></ItemGroup></Project>"""));
            Run("git", "-c", "user.name=Test", "-c", "user.email=test@example.org", "commit", "-am", "optional compiler edge");
            _request = _request with { CommitSha = GitStateProbe.Default.Capture(_root)!.Head };
        }
        var config = new SextantConfiguration();
        var options = _options with { DefaultConfigHash = IndexProfileDescriptor.FromConfiguration(config).ConfigurationHash };
        var checkout = new PersistentVolumeCheckoutProvider(new ServicePaths(options.Volumes));
        using var db = new IndexDatabase(options.CatalogDbPath);
        using var service = SnapshotService.Start(options, new LocalIndexerSnapshotWorker(db, config, checkout), db,
            authorizer: scenario == "unauthorized" ? new ParentOnlyAuthorizer() : null);
        using var local = new IndexDatabase(ServiceTestFixtures.NewDbPath());
        local.RunMigrations();
        var indexer = new LocalIndexerSnapshotWorker(local, config, checkout);
        long? firstProvider = null;
        var firstCommit = _request.CommitSha;
        var rounds = scenario is "publish" or "interrupted-growth" or "unused-symbol" or "unmatched-relationship" or "unmatched-symbol" ? 2 : 1;
        for (var round = 0; round < rounds; round++)
        {
            if (round != 0)
            {
                Run("git", "-c", "user.name=Test", "-c", "user.email=test@example.org", "commit", "--allow-empty", "-m", "reuse");
                _request = _request with { CommitSha = GitStateProbe.Default.Capture(_root)!.Head };
            }
            var job = service.EnsureSnapshotAsync(_request);
            var claim = await Claim(service);
            Assert.AreEqual(scenario == "skipped-consumer" ? 5 : 2, claim.Plan.Projects.Length);
            Assert.AreEqual(scenario == "skipped-consumer" ? 2 : 1, claim.Plan.ProviderReferences.Count);
            var pin = claim.Plan.Providers.Single();
            Assert.AreEqual(Library, pin.Repository);
            Assert.AreEqual(new CoveredProject("Lib.csproj", "net10.0"), pin.Projects.Single());
            var wire = System.Text.Json.JsonSerializer.Serialize(claim.Plan, ServiceJson.Options);
            var artifact = await ContributionCapture.CaptureAsync(new ContributionCaptureRequest
            {
                Plan = System.Text.Json.JsonSerializer.Deserialize<ExternalPlan>(wire, ServiceJson.Options),
                CheckoutRoot = _root, SolutionPath = Path.Combine(_root, claim.Plan.Solutions[0]),
                RepositoryRemoteUrl = Repo, CommitSha = claim.Plan.Commit, TreeSha = claim.Plan.Tree, BranchName = "main",
                Provenance = new() { Tenant = Repo, Producer = "test" }
            }, config, Console.WriteLine);
            Assert.AreEqual("3", artifact.Manifest.Version);
            Assert.AreEqual(2, artifact.Manifest.Projects.Count);
            Assert.AreEqual(1L, artifact.Manifest.PayloadSections.Single().Count);
            var modify = scenario is "missing-edge" or "orphan-edge" or "missing-both" || round == 1 && scenario is not ("publish" or "interrupted-growth");
            if (modify)
            {
                var path = ServiceTestFixtures.NewDbPath();
                File.WriteAllBytes(path, artifact.Payload.ToArray());
                using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
                {
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    // Change one key to produce both a worker-only and a stored-only symbol.
                    cmd.CommandText = scenario switch
                    {
                        "missing-edge" => "DELETE FROM snapshot_dependencies",
                        "orphan-edge" or "missing-both" => "DELETE FROM project_dependencies WHERE reference_kind = 'submodule_ref'",
                        "unmatched-symbol" => "UPDATE symbols SET symbol_key = 'M:Library.Api.Other' WHERE symbol_key = 'M:Library.Api.Read'",
                        _ => "UPDATE symbols SET symbol_key = 'T:Library.WorkerOnly' WHERE symbol_key = 'T:Library.Unused'"
                    };
                    Assert.AreEqual(1, cmd.ExecuteNonQuery());
                    if (scenario == "missing-both")
                    {
                        cmd.CommandText = "DELETE FROM snapshot_dependencies";
                        Assert.AreEqual(1, cmd.ExecuteNonQuery());
                    }
                    if (scenario == "unmatched-relationship")
                    {
                        cmd.CommandText = """
                            INSERT INTO relationships (from_symbol_id, to_symbol_id, kind)
                            SELECT a.id, b.id, 0 FROM symbols a, symbols b
                            WHERE a.symbol_key = 'T:Demo.Two' AND b.symbol_key = 'T:Library.WorkerOnly'
                            """;
                        Assert.AreEqual(1, cmd.ExecuteNonQuery());
                    }
                }
                artifact = ContributionArtifact.Create(artifact.Manifest, File.ReadAllBytes(path));
            }
            var reject = scenario == "unauthorized" || modify && scenario != "unused-symbol";
            if (reject)
            {
                var line = await AssertRejected(service, claim, artifact.ToArray());
                if (scenario is "orphan-edge" or "missing-both")
                {
                    const string pair = "Two/Two.csproj -> vendor/lib/Lib.csproj";
                    StringAssert.Contains(line, $"planned references missing from payload: 1 [{pair}]");
                    StringAssert.Contains(line, "snapshot edges without project dependencies: " +
                        (scenario == "orphan-edge" ? $"1 [{pair}]" : "0 []"));
                }
                if (scenario is "unmatched-symbol" or "unmatched-relationship")
                {
                    StringAssert.Contains(line, "Lib.csproj");
                    StringAssert.Contains(line, scenario == "unmatched-symbol" ? "M:Library.Api.Other" : "T:Library.WorkerOnly");
                }
            }
            else if (scenario == "publish" && round == 0)
                await PublishLargeUpload(service, claim, artifact);
            else
            {
                Assert.AreEqual(200, await service.CompleteExternalAsync(claim.AttemptId, claim.Fence,
                    new MemoryStream(artifact.ToArray()), null, default));
            }
            var result = await job;
            Assert.AreEqual(scenario == "skipped-consumer" ? "partial" : "complete", result.Status, result.Reason);
            Assert.AreEqual(!reject, service.GetStatus(result.JobId)!.Timings?.External != null);
            var indexed = await indexer.ProduceAsync(_request, result.IdentityHash!,
                Directory.CreateDirectory(Path.Combine(options.Volumes.ScratchRoot, $"local{round}")).FullName, default);
            Assert.AreEqual(result.Status, indexed.Status, indexed.Error);
            var solution = Path.Combine(_root, claim.Plan.Solutions.Single(s => s.EndsWith("Both.slnx", StringComparison.Ordinal)));
            var actual = ProviderGraph(db, result.SnapshotId!.Value, solution);
            Assert.AreEqual(ProviderGraph(local, indexed.SnapshotId!.Value, solution), actual);
            Assert.AreEqual(3L, new IndexRunStore(db.GetConnection()).GetLastCompleteRun()!.Projects);
            var edge = new SnapshotDependencyStore(db.GetConnection()).GetByConsumerSnapshot(result.SnapshotId.Value).Single();
            firstProvider ??= edge.ProviderSnapshotId;
            Assert.AreEqual(firstProvider, edge.ProviderSnapshotId);
            Assert.AreEqual(pin.Commit, edge.ProviderCommitSha);
            if (scenario == "interrupted-growth")
            {
                // A previous parent still pins this project's symbols when a later local run
                // reopens the provider for growth and dies before publishing.
                if (round == 0)
                {
                    var run = new IndexRunStore(db.GetConnection()).BeginRun("full", 1);
                    new SnapshotStore(db.GetConnection()).RestageForRun(edge.ProviderSnapshotId, run);
                }
                else
                {
                    var history = new SnapshotDependencyStore(db.GetConnection()).FindCrossRepositoryUsages(
                        Library, "M:Library.Api.Read", new CrossRepoUsageScope { ConsumerCommitSha = firstCommit }, null);
                    Assert.IsTrue(history.Count > 0);
                }
            }
            if (scenario == "unused-symbol" && round == 1)
            {
                var symbols = new SymbolStore(db.GetConnection());
                Assert.IsNotNull(symbols.GetBySymbolKey("T:Library.Unused", edge.ProviderProjectId));
                Assert.IsNull(symbols.GetBySymbolKey("T:Library.WorkerOnly", edge.ProviderProjectId));
                var read = symbols.GetBySymbolKey("M:Library.Api.Read", edge.ProviderProjectId)!;
                using var usage = db.GetConnection().CreateCommand();
                usage.CommandText = "SELECT COUNT(*) FROM occurrences WHERE in_project_id = @consumer AND target_symbol_id = @read";
                usage.Parameters.AddWithValue("@consumer", edge.ConsumerProjectId);
                usage.Parameters.AddWithValue("@read", read.Id);
                Assert.IsTrue((long)usage.ExecuteScalar()! > 0);
            }
            var published = new SnapshotStore(db.GetConnection()).GetSnapshotsForRetention();
            Assert.AreEqual(1, published.Count(s => s.isProvider));
            Assert.AreEqual(round + 2, published.Count, "a rejected import must roll back every staged snapshot");
        }
    }

    private static string ProviderGraph(IndexDatabase db, long snapshot, string solution)
    {
        using var conn = db.CreateReadOnlyConnection();
        var snapshots = new SnapshotStore(conn);
        var links = new SnapshotDependencyStore(conn);
        var edge = links.GetByConsumerSnapshot(snapshot).Single();
        var provider = snapshots.GetById(edge.ProviderSnapshotId)!;
        Assert.IsTrue(provider.IsProvider);
        Assert.AreEqual(SnapshotStatus.Complete, provider.Status);
        Assert.AreEqual(provider.RepositoryId, edge.ProviderRepositoryId);
        Assert.AreEqual(edge.ProviderProjectId, snapshots.GetSnapshotProjectIds(provider.Id).Single());
        var projects = new ProjectStore(conn);
        string PathOf(long id) => projects.GetById(id)!.Value.project.RepoRelativePath;
        // Solution mappings retain historical versions. A local index may share a main project
        // across commits, so compare membership within the current snapshot and its provider.
        var current = snapshots.GetSnapshotProjectIds(snapshot);
        var membership = new SolutionStore(conn).GetProjectIdsForSolution(solution);
        Assert.IsTrue(current.Append(edge.ProviderProjectId).All(membership.Contains));
        var main = current.Select(PathOf).Order().ToArray();
        CollectionAssert.AreEqual(new[] { "One/One.csproj", "Two/Two.csproj" }, main);
        Assert.AreEqual("Lib.csproj", PathOf(edge.ProviderProjectId));
        Assert.AreEqual("Two/Two.csproj", PathOf(edge.ConsumerProjectId));
        var dep = new ProjectDependencyStore(conn).GetByConsumer(edge.ConsumerProjectId)
            .Single(d => d.DependencyProjectId == edge.ProviderProjectId);
        var usages = links.FindCrossRepositoryUsages(Library, "M:Library.Api.Read", CrossRepoUsageScope.DefaultHeads, null);
        Assert.IsTrue(usages.Count > 0);
        var coverage = new SnapshotCoverageStore(conn).Get(provider.Id);
        Assert.IsNotNull(coverage);
        return System.Text.Json.JsonSerializer.Serialize(new
        {
            main, provider.IdentityHash, edge.ProviderCommitSha, edge.SubmoduleDirty, edge.ReferenceKind,
            consumer = PathOf(edge.ConsumerProjectId), library = PathOf(edge.ProviderProjectId),
            dep.SubmodulePinnedCommit, kind = dep.ReferenceKind, usages, coverage
        });
    }

    [TestMethod]
    public void MissingTargetsNeedMatchingCapabilityOrSkipEvidence()
    {
        var win = new CoveredProject("App.csproj", "net10.0-windows10.0.19041.0");
        var portable = new CoveredProject(win.Path, "net10.0");
        var plan = new ExternalPlan(Repo, "commit", "tree", "main", [], [portable, win], 1, "1", null, "1");
        var excluded = new ProjectExclusion(win.Path, win.Framework, ProjectExclusionReason.PlatformUnavailable,
            "windows; windows_tooling");
        var coverage = new SnapshotCoverage { Verdict = "complete", Exclusions = [excluded], ProjectVersionsExcluded = 1 };
        Assert.IsTrue(plan.AcceptsProjects([portable], coverage));
        Assert.IsFalse(plan.AcceptsProjects([], coverage));
        foreach (var invalid in new[] { excluded with { Project = "Other.csproj" }, excluded with { TargetFramework = null },
                     excluded with { TargetFramework = portable.Framework }, excluded with { Reason = "unknown" },
                     excluded with { Detail = null }, excluded with { Detail = "windows; unknown_evidence" },
                     excluded with { Reason = ProjectExclusionReason.ProjectFileMissing } })
            Assert.IsFalse(plan.AcceptsProjects([portable], coverage with { Exclusions = [invalid] }));
        var skipped = new ProjectEvaluationGap(win.Path, win.Framework, false, "declared target framework did not load");
        var partial = new SnapshotCoverage { Verdict = "partial", ProjectsSkipped = 1, EvaluationGaps = [skipped] };
        Assert.IsTrue(plan.AcceptsProjects([portable], partial));
        Assert.IsFalse(plan.AcceptsProjects([portable], partial with { EvaluationGaps = null }));
        Assert.IsFalse(plan.AcceptsProjects([portable], partial with { EvaluationGaps = [skipped with { HasDocuments = true }] }));
        Assert.IsFalse(plan.AcceptsProjects([portable], partial with { EvaluationGaps = [skipped with { Reason = "" }] }));
        var single = plan with { Projects = [win] };
        Assert.IsTrue(single.AcceptsProjects([], partial with { EvaluationGaps = [skipped with { TargetFramework = null }] }));
        Assert.IsTrue(single.AcceptsProjects([], coverage with
        {
            Exclusions = [excluded with { Reason = ProjectExclusionReason.LegacyProjectFormat }]
        }));
    }

    private void AddUnavailableTargets()
    {
        // Reproduce design-time failures without requiring a platform workload or downloading packages.
        foreach (var (name, tfm, error) in new[]
        {
            ("Desktop", "net10.0-windows10.0.19041.0", "WindowsAppSDKSelfContained requires a supported Windows architecture."),
            ("Mobile", "net10.0-android", "There is no application host available for the specified RuntimeIdentifier 'android-arm64'."),
            ("Broken", "net10.0", "The design-time build failed.")
        })
        {
            var dir = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
            File.WriteAllText(Path.Combine(dir, name + ".csproj"), $"""
                <Project>
                  <PropertyGroup><TargetFramework>{tfm}</TargetFramework></PropertyGroup>
                  <Target Name="Restore" />
                  <Target Name="Compile"><Error Text="{error}" /></Target>
                  <Target Name="CoreCompile"><Error Text="{error}" /></Target>
                </Project>
                """);
            File.WriteAllText(Path.Combine(_root, name + ".slnx"),
                $"""<Solution><Project Path="{name}/{name}.csproj"/></Solution>""");
        }
        Run("git", "add", ".");
        Run("git", "-c", "user.name=Test", "-c", "user.email=test@example.org", "commit", "-m", "unavailable targets");
        _request = _request with { CommitSha = GitStateProbe.Default.Capture(_root)!.Head };
    }

    private void AddAmbiguousProjects()
    {
        File.WriteAllText(Path.Combine(_root, "One", "Directory.Build.props"),
            """<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>""");
        File.WriteAllText(Path.Combine(_root, "One", "One.csproj"), """<Project Sdk="Microsoft.NET.Sdk"/>""");
        var conditional = Path.Combine(_root, "Two", "Two.csproj");
        File.WriteAllText(conditional, File.ReadAllText(conditional).Replace("<TargetFramework>",
            """<TargetFramework Condition="'$(TargetFramework)' == ''">"""));
        var legacy = Directory.CreateDirectory(Path.Combine(_root, "Legacy")).FullName;
        File.WriteAllText(Path.Combine(legacy, "Legacy.csproj"), """
            <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <PropertyGroup><TargetFrameworkVersion>v4.8</TargetFrameworkVersion></PropertyGroup>
              <ItemGroup><Compile Include="Legacy.cs"/></ItemGroup>
              <Import Project="Missing.Build.targets"/>
            </Project>
            """);
        File.WriteAllText(Path.Combine(legacy, "Legacy.cs"), "public class Legacy {}");
        File.WriteAllText(Path.Combine(_root, "Legacy.slnx"),
            """<Solution><Project Path="Legacy/Legacy.csproj"/></Solution>""");
        Run("git", "add", ".");
        Run("git", "-c", "user.name=Test", "-c", "user.email=test@example.org", "commit", "-m", "mixed frameworks");
        _request = _request with { CommitSha = GitStateProbe.Default.Capture(_root)!.Head };
    }

    [TestMethod]
    [DataRow("", true, false)]
    [DataRow("stale-head", false, false)]
    [DataRow("", true, true)]
    public Task CaptureAndPublishMatchesLocal(string expected, bool advances, bool mixed) =>
        VerifyPublication(expected, advances, mixed, unavailable: false);

    [TestMethod]
    public async Task CapabilityExclusionsAndSkippedTargetsPublishLikeLocal()
    {
        if (OperatingSystem.IsWindows()) return;
        AddUnavailableTargets();
        await VerifyPublication("", true, mixed: false, unavailable: true);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task PlanCapture_RunsPackageRestoreBeforeLoading_AndRecordsItsOutcome(bool restored)
    {
        if (!MSBuildLocator.IsRegistered) MSBuildLocator.RegisterDefaults();
        var config = new SextantConfiguration();
        var options = _options with { DefaultConfigHash = IndexProfileDescriptor.FromConfiguration(config).ConfigurationHash };
        using var db = new IndexDatabase(options.CatalogDbPath);
        var worker = new FakeSnapshotWorker(db);
        using var service = SnapshotService.Start(options, worker, db);
        var job = service.EnsureSnapshotAsync(_request);
        var claim = await Claim(service);

        var original = ContributionCapture.PlanPackageRestore;
        ContributionArtifact? artifact = null;
        var restoreCalls = 0;
        var logLines = new List<string>();
        try
        {
            ContributionCapture.PlanPackageRestore = (root, solutions, scratchDir, log, cancellationToken) =>
            {
                restoreCalls++;
                Assert.IsTrue(Directory.Exists(root));
                Assert.IsTrue(solutions.Count > 0);
                Assert.IsTrue(Directory.Exists(scratchDir));
                var outcome = new PackageRestoreOutcome
                    { SolutionsAttempted = solutions.Count, SolutionsSelected = solutions.Count, SolutionsSucceeded = restored ? solutions.Count : 0 };
                log?.Invoke(outcome.Summary());
                return Task.FromResult(outcome);
            };

            artifact = await ContributionCapture.CaptureAsync(new ContributionCaptureRequest
            {
                Plan = claim.Plan,
                CheckoutRoot = _root,
                SolutionPath = Path.Combine(_root, claim.Plan.Solutions[0]),
                RepositoryRemoteUrl = Repo,
                CommitSha = claim.Plan.Commit,
                TreeSha = claim.Plan.Tree,
                BranchName = "main",
                Provenance = new() { Tenant = Repo, Producer = "test" }
            }, config, logLines.Add);
        }
        finally
        {
            ContributionCapture.PlanPackageRestore = original;
        }

        Assert.AreEqual(1, restoreCalls);
        Assert.IsTrue(logLines.Any(line => line.StartsWith("package restore summary:", StringComparison.Ordinal)));
        // The captured coverage reflects the restore, as the service worker's does.
        var payload = Path.Combine(_options.Volumes.CheckoutRoot, "..", $"payload-{Guid.NewGuid():N}.db");
        await File.WriteAllBytesAsync(payload, artifact!.Payload.ToArray());
        string summary;
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={payload};Pooling=False"))
        {
            connection.Open();
            using var read = connection.CreateCommand();
            read.CommandText = "SELECT summary_json FROM snapshot_coverage";
            summary = (string)read.ExecuteScalar()!;
        }
        File.Delete(payload);
        Assert.AreEqual(!restored, summary.Contains("package restore was incomplete", StringComparison.Ordinal), summary);
        // No upload in this capture-only test. Release the lease instead of waiting five minutes for expiry.
        Assert.IsTrue(service.FailExternal(claim.AttemptId, claim.Fence));
        await job;
    }

    private async Task VerifyPublication(string expected, bool advances, bool mixed, bool unavailable)
    {
        if (!MSBuildLocator.IsRegistered) MSBuildLocator.RegisterDefaults();
        if (mixed) AddAmbiguousProjects();
        Run("dotnet", "restore", "One.slnx");
        Run("dotnet", "restore", "Two.slnx");
        var config = new SextantConfiguration();
        var options = _options with { DefaultConfigHash = IndexProfileDescriptor.FromConfiguration(config).ConfigurationHash };
        using var db = new IndexDatabase(options.CatalogDbPath);
        var worker = new FakeSnapshotWorker(db);
        using var service = SnapshotService.Start(options, worker, db);
        var job = service.EnsureSnapshotAsync(_request with { ExpectedHeadCommit = expected });
        var claim = await Claim(service);
        Assert.AreEqual(mixed ? 0 : unavailable ? 5 : 2, claim.Plan.Projects.Length);
        if (mixed)
            CollectionAssert.AreEquivalent(new[] { "One/One.csproj", "Two/Two.csproj", "Legacy/Legacy.csproj" },
                claim.Plan.AmbiguousProjects);
        var artifact = await ContributionCapture.CaptureAsync(new ContributionCaptureRequest
        {
            Plan = claim.Plan, CheckoutRoot = _root, SolutionPath = Path.Combine(_root, claim.Plan.Solutions[0]),
            RepositoryRemoteUrl = Repo, CommitSha = claim.Plan.Commit, TreeSha = claim.Plan.Tree, BranchName = "main",
            Provenance = new() { Tenant = Repo, Producer = "test" }
        }, config, Console.WriteLine);
        if (unavailable)
        {
            var report = await ContributionReport.InspectAsync(new MemoryStream(artifact.ToArray()),
                ContributionPolicy.Default.MaxArtifactBytes, default);
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report));
        }
        Assert.AreEqual(200, await service.CompleteExternalAsync(claim.AttemptId, claim.Fence,
            new MemoryStream(artifact.ToArray()), null, default));
        var result = await job;
        Assert.AreEqual(advances, result.BranchAdvanced);
        Assert.AreEqual(0, worker.Calls);
        var bytes = File.ReadAllBytes(Path.Combine(_root, "One", "Demo.cs"));
        CollectionAssert.AreEqual(bytes, service.SourceTexts.TryGet(System.Security.Cryptography.SHA256.HashData(bytes)));
        Assert.AreEqual(claim.AttemptId, service.GetStatus(result.JobId)!.Timings!.External!.AttemptId);
        using var local = new IndexDatabase(ServiceTestFixtures.NewDbPath());
        local.RunMigrations();
        var indexer = new LocalIndexerSnapshotWorker(local, config, new PersistentVolumeCheckoutProvider(new ServicePaths(options.Volumes)));
        var indexed = await indexer.ProduceAsync(_request, result.IdentityHash!,
            Directory.CreateDirectory(Path.Combine(options.Volumes.ScratchRoot, "local")).FullName, default);
        Assert.AreEqual(mixed || unavailable ? "partial" : "complete", indexed.Status, indexed.Error);
        Assert.AreEqual(indexed.Status, result.Status);
        Assert.AreEqual(indexed.Status, service.GetStatus(result.JobId)!.Job.Status);
        var localCoverage = new SnapshotCoverageStore(local.GetConnection()).Get(indexed.SnapshotId!.Value)!;
        Assert.AreEqual(System.Text.Json.JsonSerializer.Serialize(localCoverage, ServiceJson.Options),
            System.Text.Json.JsonSerializer.Serialize(result.Coverage, ServiceJson.Options));
        if (unavailable)
        {
            var coverage = result.Coverage!;
            Assert.IsTrue(coverage.Exclusions!.Any(e => e.Project == "Desktop/Desktop.csproj"
                && e.TargetFramework == "net10.0-windows10.0.19041.0" && e.Reason == ProjectExclusionReason.PlatformUnavailable));
            Assert.IsTrue(coverage.Exclusions.Any(e => e.Project == "Mobile/Mobile.csproj"
                && e.Reason == ProjectExclusionReason.PlatformUnavailable));
            Assert.IsTrue(coverage.EvaluationGaps!.Any(g => g.Project == "Broken/Broken.csproj" && !g.HasDocuments));
        }
        if (mixed)
            Assert.IsTrue(result.Coverage!.ProjectsDegraded > 0 || result.Coverage.ProjectsSkipped > 0);
        static string[] Query(IndexDatabase database)
        {
            using var cmd = database.GetConnection().CreateCommand();
            cmd.CommandText = "SELECT fully_qualified_name FROM symbols ORDER BY fully_qualified_name";
            using var reader = cmd.ExecuteReader();
            var names = new List<string>();
            while (reader.Read()) names.Add(reader.GetString(0));
            return names.ToArray();
        }
        foreach (var solution in claim.Plan.Solutions)
        {
            var path = Path.Combine(_root, solution);
            Assert.AreEqual(new SolutionStore(local.GetConnection()).GetProjectIdsForSolution(path).Count,
                new SolutionStore(db.GetConnection()).GetProjectIdsForSolution(path).Count);
        }
        using var api = db.GetConnection().CreateCommand();
        api.CommandText = "SELECT COUNT(*) FROM api_surface_snapshots";
        Assert.IsTrue((long)api.ExecuteScalar()! > 0);
        Assert.IsTrue(Query(local).Length >= 4);
        CollectionAssert.AreEqual(Query(local), Query(db));
    }
}

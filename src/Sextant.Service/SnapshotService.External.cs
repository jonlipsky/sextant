using Microsoft.Data.Sqlite;
using Sextant.Core;
using Sextant.Indexer;
using Sextant.Service.Contributions;
using Sextant.Store;

namespace Sextant.Service;

public sealed partial class SnapshotService
{
    private readonly ExternalLane _external;
    private readonly ICheckoutProvider _planCheckout;
    public ExternalClaim? ClaimExternal() => _external.Claim();
    public ExternalStatus[] ExternalStatus() => _external.Status();
    public DateTimeOffset? RenewExternal(string id, string fence) => _external.Renew(id, fence);
    public bool FailExternal(string id, string fence, string? reason = null)
    {
        if (_external.Submit(id, fence, null) == null) return false;
        if (reason is { Length: > 0 and <= 64 } && reason.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            Console.Error.WriteLine($"External attempt {id} failed: {reason}");
        return true;
    }

    public async Task<int> CompleteExternalAsync(string id, string fence, Stream body, string? token, CancellationToken ct)
    {
        if (!_external.Accepts(id, fence)) return 409;
        ContributionArtifact artifact;
        try
        {
            artifact = await ContributionArtifact.ReadFromAsync(body, _contributionPolicy.MaxArtifactBytes, ct);
        }
        catch (Exception ex) when (ex is ContributionFormatException or ContributionTooLargeException or InvalidDataException)
        {
            if (!FailExternal(id, fence)) return 409;
            // Manifest parse details after the colon can contain arbitrary values from the upload.
            var reason = ex is ContributionFormatException ? ex.Message.Split(':', 2)[0] : ex.Message;
            Console.Error.WriteLine($"External attempt {id} rejected: {reason.ReplaceLineEndings(" ")}");
            return 422;
        }
        var result = _external.Submit(id, fence, new(artifact, token));
        if (result == null) return 409;
        return await result.WaitAsync(ct) ? 200 : 422;
    }

    private async Task<EnsureSnapshotResult> AwaitProductionAsync(InFlightProduction active)
    {
        if (active.Production.IsCompleted) return await active.Production.ConfigureAwait(false);
        var turn = _writerTurn.Value!;
        _writeGate.Release();
        try { return await active.Production.ConfigureAwait(false); }
        finally { await _writeGate.ResumeAsync(turn).ConfigureAwait(false); }
    }

    private async Task<EnsureSnapshotResult?> TryExternalAsync(ExternalLane.Attempt attempt,
        EnsureSnapshotRequest request, SnapshotJobStore jobs, SnapshotStore snapshots, bool existed, CancellationToken ct)
    {
        var turn = _writerTurn.Value!;
        try
        {
            ExternalUpload? upload = null;
            _writeGate.Release();
            try
            {
                if (_planCheckout.TryResolve(request, out var checkout) &&
                    ExternalPlan.Create(request, checkout, _options.DefaultConfigHash) is { } plan)
                {
                    if (plan.Providers.Length > 0 && (request.RebuildGeneration != null ||
                        _options.RestoreIdentityComponent != null || _options.SdkPinIdentityComponent != null))
                        Console.Error.WriteLine($"External plan for job {attempt.Job} requires local provider rebuild or evaluation policy.");
                    else
                        upload = await _external.OfferAsync(attempt, plan, ct).ConfigureAwait(false);
                }
                else
                    Console.Error.WriteLine($"External plan for job {attempt.Job} is unavailable; producing locally.");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Planning is optional: the local worker produces the job and owns provisioning diagnostics and
                // cancellation. Say why it fell back, or an ineligible repository looks like an idle lane.
                if (ex is not OperationCanceledException)
                    Console.Error.WriteLine($"External plan for job {attempt.Job} failed ({ex.GetType().Name}); producing locally.");
            }
            finally
            {
                attempt.Planned.TrySetResult();
                var waitedFrom = _timeProvider.GetUtcNow();
                if (upload != null)
                    Console.Error.WriteLine($"External attempt {attempt.Id} uploaded {upload.Artifact.SizeBytes} bytes; waiting for the writer.");
                await _writeGate.ResumeAsync(turn, priority: upload != null).ConfigureAwait(false);
                if (upload != null)
                    Console.Error.WriteLine($"External attempt {attempt.Id} resumed the writer after " +
                        $"{(long)(_timeProvider.GetUtcNow() - waitedFrom).TotalSeconds} s; publishing.");
            }

            EnsureLeaseHeld();
            if (upload == null || ct.IsCancellationRequested || !_external.CanPublish(attempt)) return null;
            var scratch = _paths.AllocateScratch($"external-{attempt.Id}");
            try
            {
                var path = Path.Combine(scratch, "payload.db");
                await using (var output = File.Create(path))
                    await output.WriteAsync(upload.Artifact.Payload, ct).ConfigureAwait(false);
                using var payload = OpenReadOnly(path);
                using var safety = payload.CreateCommand();
                safety.CommandText = "PRAGMA trusted_schema=OFF";
                safety.ExecuteNonQuery();
                return PublishExternal(attempt, request, jobs, snapshots, existed, upload, payload, ct);
            }
            catch (InvalidDataException ex) when (!LeaseLost)
            {
                Console.Error.WriteLine($"External attempt {attempt.Id} rejected: {ex.Message.ReplaceLineEndings(" ")}; producing locally.");
                return null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && !LeaseLost)
            {
                Console.Error.WriteLine($"External attempt {attempt.Id} rejected ({ex.GetType().Name}).");
                return null;
            }
            finally { _paths.ReleaseScratch(scratch); }
        }
        finally { _external.Finish(attempt); }
    }

    private EnsureSnapshotResult? PublishExternal(ExternalLane.Attempt attempt, EnsureSnapshotRequest request,
        SnapshotJobStore jobs, SnapshotStore snapshots, bool existed, ExternalUpload upload, SqliteConnection payload,
        CancellationToken ct)
    {
        var artifact = upload.Artifact;
        var plan = attempt.Plan!;
        var manifest = artifact.Manifest;
        // Each refusal names its check, so a refused upload can be diagnosed from the service log.
        EnsureSnapshotResult? Reject(string why)
        {
            Console.Error.WriteLine($"External attempt {attempt.Id} rejected: {why}.");
            return null;
        }
        var validator = ContributionValidator.ForService(_contributionPolicy, _gitContent, _authorizer);
        var validation = validator.ValidateSnapshot(manifest, payload, upload.Token);
        if (!validation.Ok || validation.PayloadSnapshotId is not long source)
            return Reject($"contribution validation {validation.Code}: {validation.Message}");
        var providers = ExternalProviderInput.Validate(payload, manifest, source, plan, validator, upload.Token);
        var providerCount = providers.Sum(p => p.Projects.Count);
        var run = new IndexRunStore(payload).GetLastCompleteRun();
        if (run == null || run.Id != new SnapshotStore(payload).GetById(source)?.RunId ||
            run.ConfigHash != plan.ConfigHash || run.Projects - providerCount != manifest.Projects.Count)
            return Reject("index run does not match the snapshot, plan profile or manifest project count");
        var actual = ContributionManifestBuilder.Build(payload, manifest.PayloadSnapshotIdentityHash,
            new ContributionProvenance { Tenant = manifest.Tenant, Producer = manifest.Producer }, manifest.CreatedAtUnixMs);
        var coverage = new SnapshotCoverageStore(payload).Get(source);
        if (manifest.CommitSha != plan.Commit || manifest.TreeSha != plan.Tree || manifest.ConfigHash != plan.ConfigHash ||
            RemoteUrlIdentity.Normalize(manifest.RepositoryRemoteUrl) != RemoteUrlIdentity.Normalize(plan.Repository) || manifest.CliVersion != plan.SextantVersion ||
            actual.CommitSha != plan.Commit || actual.TreeSha != plan.Tree || actual.ConfigHash != plan.ConfigHash ||
            RemoteUrlIdentity.Normalize(actual.RepositoryRemoteUrl) != RemoteUrlIdentity.Normalize(plan.Repository) || actual.SchemaVersion != plan.SchemaVersion ||
            actual.AnalyzerVersion != plan.AnalyzerVersion || coverage is null ||
            coverage.SolutionsSelected != plan.Solutions.Length)
            return Reject("manifest or payload differs from the plan (commit, tree, profile, repository, version or solutions)");
        var observed = actual.Projects.Select(p => new CoveredProject(p.RepoRelativePath, p.TargetFramework)).ToArray();
        if (!plan.AcceptsProjects(observed, coverage))
            return Reject($"captured projects do not satisfy the plan floor ({observed.Length} captured, {plan.Projects.Length} planned, " +
                $"{plan.Projects.Except(observed).Count()} planned pairs missing, {coverage.ProjectVersionsExcluded} excluded)");
        if (manifest.Projects.Count != observed.Length ||
            !observed.ToHashSet().SetEquals(manifest.Projects.Select(p => new CoveredProject(p.RepoRelativePath, p.TargetFramework))))
            return Reject("manifest projects differ from the payload");

        // The source store is content-addressed and swept by retention. A lost fence can
        // leave unreferenced blobs, but no snapshot or pointer can expose them.
        using (var read = payload.CreateCommand())
        {
            read.CommandText = """
                SELECT hash, content FROM external_sources
                WHERE hash IN (SELECT content_hash FROM file_versions) AND length(content) <= @limit
                """;
            read.Parameters.AddWithValue("@limit", SourceTexts.MaxBytes);
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                var bytes = (byte[])reader[1];
                var hash = (byte[])reader[0];
                if (!System.Security.Cryptography.SHA256.HashData(bytes).AsSpan().SequenceEqual(hash))
                    return Reject("a source blob does not match its hash");
                SourceTexts.Put(hash, bytes);
            }
        }

        var identity = request.ToIdentity(_options.DefaultConfigHash, _options.DefaultCapabilityFingerprint,
            _options.SdkPinIdentityComponent, _options.RestoreIdentityComponent);
        var now = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        BeginRaw("external-publish");
        var committed = false;
        try
        {
            var repo = snapshots.EnsureRepository(plan.Repository, now);
            var commit = snapshots.EnsureCommit(repo, plan.Commit, plan.Tree, now);
            var runs = new IndexRunStore(_conn);
            var runId = runs.BeginRun("full", attempt.Claimed.ToUnixTimeMilliseconds(), run.ConfigHash,
                run.IndexingProfile, run.Features);
            var (sid, existing, _) = snapshots.BeginPending(identity, repo, commit, runId, now);
            if (existing) return null;
            var targets = providers.Select(p => p.Stage(snapshots, identity, runId, now)).ToArray();
            // A fresh provider can be selected by other, locally built parents. Only store
            // it under the service's reuse key when the toolchain and capability agree.
            if (targets.Any(p => !p.Reused) && (actual.ToolchainFingerprint != identity.ToolchainFingerprint ||
                identity.CapabilityFingerprint != null && actual.CapabilityFingerprint != identity.CapabilityFingerprint))
                return Reject("new provider toolchain or capability differs from the service");
            var imported = new ContributionImporter(_conn).ImportSnapshots(payload, source, sid, repo, manifest, now, targets,
                plan.Solutions, Path.Combine(_paths.CheckoutRoot, ServicePaths.RepoDirectoryName(plan.Repository)));
            if (imported.ProjectsImported != observed.Length + providerCount)
                return Reject("imported project count differs from the capture");
            foreach (var provider in targets.Where(p => !p.Reused))
            {
                new SnapshotCoverageStore(_conn).Record(provider.Snapshot, provider.Input.Coverage, now);
                if (snapshots.MarkComplete(provider.Snapshot, now) != 1)
                    return Reject("provider snapshot could not be completed");
            }
            new SnapshotCoverageStore(_conn).Record(sid, coverage, now);
            if (runs.MarkComplete(runId, now, imported.ProjectsImported) != 1 ||
                snapshots.MarkComplete(sid, now) != 1) return null;
            var previous = RequestedBranchPointer(snapshots, request);
            IndexOrchestrator.AdvanceBranchToSnapshot(snapshots, repo,
                LocalIndexerSnapshotWorker.CreateSnapshotContext(request, capability: null), sid, now);
            var advanced = BranchAdvancedTo(sid, previous, RequestedBranchPointer(snapshots, request));
            RecordPublishedVerdict(jobs, attempt.Job, sid, coverage);
            var elapsed = (long)(_timeProvider.GetUtcNow() - attempt.Claimed).TotalMilliseconds;
            jobs.ReplaceTimings(attempt.Job, JobTimingsJson.Serialize(new JobTimings
            {
                TotalMs = elapsed, Phases = [new JobPhaseTiming("external", elapsed, null, null)],
                External = new(attempt.Id, manifest.Producer, (long)(attempt.Claimed - attempt.Offered).TotalMilliseconds,
                    elapsed, artifact.SizeBytes)
            }));
            var result = Attach(jobs.GetJob(attempt.Job)!, existed, coverage) with { BranchAdvanced = advanced };
            ct.ThrowIfCancellationRequested();
            EnsureLeaseHeld();
            committed = _external.Commit(attempt, () => ExecRaw("COMMIT;"));
            return committed ? result : null;
        }
        finally { if (!committed) ExecRaw("ROLLBACK;"); }
    }
}

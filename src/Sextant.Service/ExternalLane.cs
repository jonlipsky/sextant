using System.Reflection;
using System.Xml.Linq;
using Sextant.Core;
using Sextant.Indexer;
using Sextant.Service.Contributions;
using Sextant.Service.SdkPin;

namespace Sextant.Service;

public sealed record ExternalProvider(string Path, string Repository, string Commit,
    CoveredProject[] Projects, string[] AmbiguousProjects)
{
    internal static (string Repository, string Commit)? ReadPin(string root, string parentCommit, string path)
    {
        var dir = System.IO.Path.Combine(root, path);
        if (GitStateProbe.Default.Capture(dir) is not { IsClean: true } pin ||
            GitRemoteResolver.ReadOriginRemote(dir) is not { } origin ||
            GitCheckoutContentVerifier.Instance.GitlinkProblem(root, parentCommit, dir, pin.Head) != null)
            return null;
        return (GitRemoteNormalizer.Normalize(origin), pin.Head);
    }
}

public sealed record ExternalPlan(string Repository, string Commit, string Tree, string? Branch,
    string[] Solutions, CoveredProject[] Projects, int SchemaVersion, string AnalyzerVersion,
    string? ConfigHash, string SextantVersion)
{
    public string[] AmbiguousProjects { get; init; } = [];
    public ExternalProvider[] Providers { get; init; } = [];
    // Only unconditional compiler references can be required without evaluating MSBuild.
    internal List<(string Consumer, string Provider)> ProviderReferences { get; init; } = [];

    internal bool MatchesProviders(string root)
    {
        if (Providers.Length == 0) return true;
        // A plan is a file supplied to the CLI. Only probe submodule paths verified by the
        // checkout inventory (inside this root, populated, no symlink traversal).
        var errors = new List<string>();
        var populated = CheckoutInventory.FindDeclaredSubmodules(root, errors)
            .Where(s => s.Populated).Select(s => s.Path).ToHashSet(StringComparer.Ordinal);
        return errors.Count == 0 && Providers.All(p => populated.Contains(p.Path) &&
            ExternalProvider.ReadPin(root, Commit, p.Path) == (p.Repository, p.Commit));
    }

    internal bool AcceptsProjects(IReadOnlyCollection<CoveredProject> observed, SnapshotCoverage? coverage = null)
    {
        var actual = observed.ToHashSet();
        var required = Projects.ToHashSet();
        var ambiguous = AmbiguousProjects.ToHashSet(StringComparer.Ordinal);
        if (actual.Count != observed.Count || actual.Any(p => !required.Contains(p) && !ambiguous.Contains(p.Path)))
            return false;

        // The local loader can fail before it knows the TFM. A path-only reason is
        // unambiguous only for a project with one required target and no surviving version.
        var missing = required.Except(actual).ToHashSet();
        if (missing.Count == 0) return true;
        if (coverage == null) return false;
        var single = required.GroupBy(p => p.Path).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single(), StringComparer.Ordinal);
        void AccountFor(string path, string? framework)
        {
            if (!string.IsNullOrWhiteSpace(framework))
                missing.Remove(new CoveredProject(path, framework));
            else if (single.TryGetValue(path, out var only))
                missing.Remove(only);
        }

        foreach (var exclusion in coverage.Exclusions ?? [])
        {
            if (exclusion.Reason == ProjectExclusionReason.LegacyProjectFormat)
            {
                AccountFor(exclusion.Project, exclusion.TargetFramework);
                continue;
            }
            if (exclusion.Reason == ProjectExclusionReason.PlatformUnavailable &&
                HasPlatformExclusionEvidence(exclusion.Detail))
                AccountFor(exclusion.Project, exclusion.TargetFramework);
        }
        if (coverage.IsPartial && coverage.ProjectsSkipped > 0)
            foreach (var gap in coverage.EvaluationGaps ?? [])
                if (!gap.HasDocuments && !string.IsNullOrWhiteSpace(gap.Reason))
                    AccountFor(gap.Project, gap.TargetFramework);
        return missing.Count == 0;
    }

    private static bool HasPlatformExclusionEvidence(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
            return false;
        var evidence = detail.Split(';', 2).ElementAtOrDefault(1)?.Trim();
        return evidence is PlatformEvidence.WorkloadMissing
            or PlatformEvidence.NoApplicationHost
            or PlatformEvidence.WindowsTooling
            or PlatformEvidence.DesktopMsbuildRequired
            or PlatformEvidence.RestoreRepaired
            or PlatformEvidence.ReferenceAssembliesMissing;
    }

    public static string BuildVersion => (Assembly.GetEntryAssembly()?.GetName().Name == "Sextant.Cli"
        ? Assembly.GetEntryAssembly()! : typeof(ExternalPlan).Assembly)
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    public string? SextantCommit => SextantVersion.Split('+', 2).ElementAtOrDefault(1);

    private static bool RequiresCompilerReference(XElement reference)
    {
        // Roslyn records the evaluated compiler graph. Keep following every literal
        // target for provider identity and coverage, even for build-only references.
        if (reference.AncestorsAndSelf().Any(e => e.Name.LocalName is "Choose" or "Target" ||
            e.Attribute("Condition") is { } condition && !string.IsNullOrWhiteSpace(condition.Value)))
            return false;
        var output = reference.Attribute("ReferenceOutputAssembly")?.Value ??
            reference.Elements().FirstOrDefault(e => e.Name.LocalName == "ReferenceOutputAssembly")?.Value;
        return !string.Equals(output?.Trim(), "false", StringComparison.OrdinalIgnoreCase);
    }

    // Avoid executing repository MSBuild on the service to plan a remote build. Ambiguous
    // declarations (imports, conditions, properties) cannot justify a coverage floor.
    internal static ExternalPlan? Create(EnsureSnapshotRequest request, CheckoutResolution checkout, string? config)
    {
        var root = checkout.CheckoutDir;
        if (!checkout.HasSelectedSolutions || checkout.SkippedSolutions.Count != 0 ||
            GitStateProbe.Default.Capture(root) is not { Tree: { } tree } pin ||
            pin.Head != request.CommitSha || request.TreeSha is { } expected && tree != expected)
            return null;
        string Relative(string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
        var errors = new List<string>();
        var submodules = CheckoutInventory.FindDeclaredSubmodules(root, errors);
        var roots = submodules.Where(s => s.Populated &&
            CheckoutInventory.FindProjectFiles(Path.Combine(root, s.Path), errors).Count != 0)
            .Select(s => s.Path).ToArray();
        if (errors.Count != 0) return null;
        string? Owner(string relative) => roots.FirstOrDefault(r => relative.StartsWith(r + "/", StringComparison.Ordinal));
        var references = new List<(string Consumer, string Provider)>();
        var projects = new List<CoveredProject>();
        var ambiguous = new List<string>();
        var pending = new Queue<string>(checkout.SelectedSolutions.SelectMany(SolutionProjectEnumerator.Enumerate));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (pending.TryDequeue(out var path))
        {
            var relative = Relative(path);
            if (!seen.Add(relative)) continue;
            if (relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative)) return null;
            // A project the solution lists but the commit lacks (or that does not parse) has no static graph; MSBuild
            // reports it locally, so the plan just leaves it out of the floor.
            if (!File.Exists(path)) { ambiguous.Add(relative); continue; }
            for (var current = path; current != root; current = Path.GetDirectoryName(current)!)
                if (current == null || (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
            XDocument project;
            try { project = XDocument.Load(path); }
            catch (System.Xml.XmlException) { ambiguous.Add(relative); continue; }
            var unresolvedReference = false;
            foreach (var reference in project.Descendants().Where(e => e.Name.LocalName == "ProjectReference"))
            {
                if (reference.Attribute("Include")?.Value is not { } include) continue;
                // An include built from MSBuild properties or items (e.g. "$(LibraryPath)/Lib.csproj") only resolves under
                // evaluation, and a literal one may point outside the checkout or at a file the commit lacks. None of them
                // can be followed statically, so the referencing project is ambiguous instead of voiding the plan.
                if (include.Contains('$') || include.Contains("@(") || include.Contains("%("))
                {
                    unresolvedReference = true;
                    continue;
                }
                var target = Path.GetFullPath(include.Replace('\\', '/'), Path.GetDirectoryName(path)!);
                var targetRelative = Relative(target);
                if (targetRelative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(targetRelative) ||
                    !File.Exists(target))
                {
                    unresolvedReference = true;
                    continue;
                }
                if (Owner(relative) == null && Owner(targetRelative) != null && RequiresCompilerReference(reference))
                    references.Add((relative, targetRelative));
                pending.Enqueue(target);
            }
            if (unresolvedReference)
            {
                ambiguous.Add(relative);
                continue;
            }
            var declarations = project.Descendants()
                .Where(e => e.Name.LocalName is "TargetFramework" or "TargetFrameworks").ToArray();
            // Classify the entire declaration before adding any pairs. A mixed
            // literal/expression list can expand differently under MSBuild.
            var frameworks = declarations.Length == 1
                ? declarations[0].Value.Split(';', StringSplitOptions.TrimEntries) : [];
            if (frameworks.Length == 0 || frameworks.Any(t => t.Length == 0 || t.Contains('$') || t.Contains("@(") || t.Contains("%("))
                || declarations[0].AncestorsAndSelf().Any(e => e.Attribute("Condition") != null || e.Name.LocalName == "Choose"))
                ambiguous.Add(relative);
            else
                projects.AddRange(frameworks.Distinct().Select(t => new CoveredProject(relative, t)));
        }
        // Keep following references through submodules, then partition the closure using each
        // repository's own paths. Never let a parent exclusion excuse an absent provider.
        var providers = new List<ExternalProvider>();
        foreach (var prefix in roots)
        {
            if (roots.Any(other => prefix.StartsWith(other + "/", StringComparison.Ordinal)) ||
                ExternalProvider.ReadPin(root, pin.Head, prefix) is not { } sub)
            {
                Console.Error.WriteLine($"External plan skipped: nested, dirty or unverified submodule '{prefix}'.");
                return null;
            }
            var required = projects.Where(p => Owner(p.Path) == prefix)
                .Select(p => p with { Path = p.Path[(prefix.Length + 1)..] }).ToArray();
            var uncertain = ambiguous.Where(p => Owner(p) == prefix).Select(p => p[(prefix.Length + 1)..]).ToArray();
            if (required.Length + uncertain.Length == 0) continue;
            if (providers.Any(p => p.Repository == sub.Repository && p.Commit == sub.Commit))
            {
                Console.Error.WriteLine("External plan skipped: multiple paths for the same provider pin.");
                return null;
            }
            providers.Add(new(prefix, sub.Repository, sub.Commit, required, uncertain));
        }
        return seen.Count == 0 ? null : new(request.RepositoryRemoteUrl, pin.Head, tree, request.BranchName,
            checkout.SelectedSolutions.Select(Relative).ToArray(), projects.Where(p => Owner(p.Path) == null).ToArray(),
            request.ToIdentity().SchemaVersion, request.ToIdentity().AnalyzerVersion, request.ConfigHash ?? config, BuildVersion)
        {
            AmbiguousProjects = ambiguous.Where(p => Owner(p) == null).ToArray(),
            Providers = providers.ToArray(), ProviderReferences = references
        };
    }
}

public sealed record ExternalClaim(string AttemptId, string Fence, DateTimeOffset Deadline, ExternalPlan Plan);
public sealed record ExternalStatus(string AttemptId, long JobId, string State, DateTimeOffset Deadline);
public sealed record ExternalProvenance(string AttemptId, string Worker, long PlacementMs, long DurationMs, long Bytes);
internal sealed record ExternalUpload(StagedContribution Artifact, string? Token);

internal sealed class ExternalLane(ServiceOptions options, TimeProvider clock)
{
    private readonly Dictionary<string, Attempt> _active = [];
    private readonly Lock _lock = new();
    private DateTimeOffset Now => clock.GetUtcNow();

    internal sealed class Attempt(long job, string repository)
    {
        public readonly long Job = job;
        public readonly string Repository = repository;
        public readonly string Id = Guid.NewGuid().ToString("N");
        public readonly string Fence = Guid.NewGuid().ToString("N");
        public readonly TaskCompletionSource LeaseStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Planned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ExternalPlan? Plan;
        public DateTimeOffset Offered, Claimed, Deadline;
        public string State = "planning";
        public readonly TaskCompletionSource<ExternalUpload?> Input = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal static bool Matches(string pattern, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            uri.Segments.Length != 3 || uri.AbsoluteUri != url || url.Contains('%')) return false;
        var normalized = RemoteUrlIdentity.Normalize(pattern);
        return normalized == RemoteUrlIdentity.Normalize(url) ||
            normalized == RemoteUrlIdentity.Normalize(uri.GetLeftPart(UriPartial.Authority) + uri.Segments[0] + uri.Segments[1] + "*");
    }

    public Attempt? Reserve(long job, string url)
    {
        if (!options.ExternalRepositories.Any(p => Matches(p, url))) return null;
        var repo = RemoteUrlIdentity.Normalize(url);
        lock (_lock)
        {
            if (_active.Count >= options.ExternalMaxConcurrent || _active.Values.Any(a => a.Repository == repo)) return null;
            var attempt = new Attempt(job, repo);
            _active.Add(attempt.Id, attempt);
            return attempt;
        }
    }

    public async Task<ExternalUpload?> OfferAsync(Attempt a, ExternalPlan plan, CancellationToken ct)
    {
        lock (_lock)
        {
            a.Planned.TrySetResult();
            a.Plan = plan;
            a.Offered = Now;
            a.Deadline = Now + options.ExternalPlacementTimeout;
            a.State = "offered";
        }
        // Claim can shorten the deadline when the lease is shorter than placement.
        try { await a.LeaseStarted.Task.WaitAsync(options.ExternalPlacementTimeout, clock, ct).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            lock (_lock) if (a.State == "offered") return null;
        }
        while (true)
        {
            TimeSpan remaining;
            lock (_lock)
            {
                remaining = a.Deadline - Now;
                if (remaining <= TimeSpan.Zero) return null;
            }
            try { return await a.Input.Task.WaitAsync(remaining, clock, ct).ConfigureAwait(false); }
            catch (TimeoutException) { /* a renewal may have moved the deadline */ }
        }
    }

    public Task? Planning(string url)
    {
        var repository = RemoteUrlIdentity.Normalize(url);
        lock (_lock) return _active.Values.FirstOrDefault(a => a.Repository == repository)?.Planned.Task;
    }

    public bool CanPublish(Attempt attempt)
    {
        lock (_lock) return Live(attempt.Id, attempt.Fence) == attempt;
    }

    public ExternalStatus[] Status()
    {
        lock (_lock) return _active.Values.Select(a => new ExternalStatus(a.Id, a.Job, a.State, a.Deadline)).ToArray();
    }

    public ExternalClaim? Claim()
    {
        lock (_lock)
        {
            var a = _active.Values.FirstOrDefault(x => x.State == "offered" && x.Deadline > Now);
            if (a == null) return null;
            a.State = "leased";
            a.Claimed = Now;
            a.LeaseStarted.TrySetResult();
            var plan = a.Plan!;
            return new(a.Id, a.Fence, Extend(a), plan with
            {
                Projects = [.. plan.Projects], Solutions = [.. plan.Solutions],
                AmbiguousProjects = [.. plan.AmbiguousProjects]
            });
        }
    }

    private DateTimeOffset Extend(Attempt a) => a.Deadline = new[] { Now + options.ExternalLease,
        a.Claimed + options.ExternalHardCap }.Min();

    private Attempt? Live(string id, string fence) =>
        _active.TryGetValue(id, out var a) && a.Fence == fence && a.Deadline > Now &&
        a.State is "leased" or "publishing" ? a : null;

    public DateTimeOffset? Renew(string id, string fence)
    {
        lock (_lock) return Live(id, fence) is { } a ? Extend(a) : null;
    }

    public bool Accepts(string id, string fence)
    {
        lock (_lock) return Live(id, fence)?.State == "leased";
    }

    public Task<bool>? Submit(string id, string fence, ExternalUpload? upload)
    {
        lock (_lock)
        {
            if (Live(id, fence) is not { State: "leased" } a) return null;
            a.State = upload == null ? "failed" : "publishing";
            a.Input.SetResult(upload);
            return a.Result.Task;
        }
    }

    public bool Commit(Attempt a, Action commit)
    {
        lock (_lock)
        {
            if (Live(a.Id, a.Fence) != a) return false;
            commit();
            a.State = "complete";
            return true;
        }
    }

    public void Finish(Attempt a)
    {
        lock (_lock) _active.Remove(a.Id);
        // Submit may have won a race with cancellation of OfferAsync. Always clean up
        // the accepted input, even if the writer never received it.
        try
        {
            if (a.Input.Task.IsCompletedSuccessfully) a.Input.Task.Result?.Artifact.Dispose();
        }
        finally { a.Result.TrySetResult(a.State == "complete"); }
    }
}

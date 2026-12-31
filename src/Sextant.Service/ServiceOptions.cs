using Sextant.Core;
using Sextant.Core.Platform;
using Sextant.Indexer;
using Sextant.Service.CallerIdentity;
using Sextant.Service.Contributions;
using Sextant.Service.Restore;
using Sextant.Service.Sandbox;

namespace Sextant.Service;

/// <summary>
/// Configuration for the standalone Sextant index service (Phase 13). Binds from environment variables
/// (<c>SEXTANT_SERVICE_*</c>) so a single-node development deployment needs zero config while a scaled
/// deployment can point the persistent volumes at durable storage. The service is a DATA PLANE: it owns
/// the durable snapshot catalog + semantic store and answers control + query requests. It never depends
/// on ProcessStack (Phase 14 orchestrates OVER these options), and the local stdio MCP path is entirely
/// independent of it (criterion 6).
/// </summary>
public sealed record ServiceOptions
{
    public override string ToString() => "ServiceOptions { credentials = *** }";

    /// <summary>The durable catalog + semantic store (the Phase-9 snapshot catalog lives here).</summary>
    public required string CatalogDbPath { get; init; }

    /// <summary>Persistent checkout/artifact/cache volumes, kept SEPARATE from worker scratch.</summary>
    public required ServiceVolumes Volumes { get; init; }

    /// <summary>Bearer token required by the control endpoints (<c>/control/*</c>). The service refuses to start without one unless <see cref="InsecureOpenControlPlane"/> is set (SX-6d).</summary>
    public string? ControlToken { get; init; }

    /// <summary>
    /// The explicit, DANGEROUS opt-out that lets the service start with no <see cref="ControlToken"/>, leaving the
    /// whole control plane (<c>/control/*</c>: ensure, retire, retention, backup, grants, audit) open to anyone who
    /// can reach the control port (SX-6d, issue #198). Off by default: without a control token the service refuses to
    /// start (<see cref="ValidateControlPlane"/>). Meant only for a loopback-bound single-node dev service or tests;
    /// the service logs a loud warning when it is in effect. Ignored when a control token is set.
    /// <c>SEXTANT_SERVICE_INSECURE_OPEN_CONTROL_PLANE</c>.
    /// </summary>
    public bool InsecureOpenControlPlane { get; init; }

    /// <summary>True when the control plane has no token and the service was told to run it open anyway.</summary>
    public bool ControlPlaneIsOpen => string.IsNullOrEmpty(ControlToken) && InsecureOpenControlPlane;

    /// <summary>Bearer token required by the query endpoints (<c>/mcp</c>, <c>/query/*</c>). Null allows anonymous read (local default).</summary>
    public string? QueryToken { get; init; }

    /// <summary>
    /// A LEAST-PRIVILEGE contributor token for <c>/control/contribute</c>, SEPARATE from the control token
    /// (issue #71). A contributor holding only this token can upload contributions but CANNOT reach the
    /// other control-plane endpoints (ensure/status/resolve/retention). The full <see cref="ControlToken"/>
    /// remains a superset that also authorizes contribution. Null → the contribute endpoint falls back to
    /// the control token (or open, when neither is set — dev default).
    /// </summary>
    public string? ContributeToken { get; init; }
    public string? ExternalToken { get; init; }
    public string[] ExternalRepositories { get; init; } = [];
    public int ExternalMaxConcurrent { get; init; } = 1;
    public TimeSpan ExternalPlacementTimeout { get; init; } = TimeSpan.FromSeconds(120);
    public TimeSpan ExternalLease { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan ExternalHardCap { get; init; } = TimeSpan.FromHours(2);

    /// <summary>
    /// The enforced read-authorization policy for the query plane (Phase 17, criterion 1). When
    /// <see cref="ReadAuthorizationPolicy.Enabled"/> the query plane authenticates KNOWN principals and the
    /// <c>PolicyReadAuthorizer</c> fails closed on any repository a principal is not granted. The default
    /// <see cref="ReadAuthorizationPolicy.Disabled"/> keeps single-node local operation zero-friction.
    /// </summary>
    public ReadAuthorizationPolicy ReadPolicy { get; init; } = ReadAuthorizationPolicy.Disabled;

    /// <summary>
    /// When true, every query-plane read must name the repository it reads (the <c>X-Sextant-Repository</c>
    /// header); a read that names none fails with <c>repository_required</c> instead of reading the
    /// unselected default (which spans every repository of a multi-repository catalog). The default
    /// (false) keeps the legacy behavior for callers that send no selector. Independent of
    /// <see cref="ReadPolicy"/>: the selector is honored either way. <c>SEXTANT_SERVICE_REQUIRE_REPOSITORY_SELECTION</c>.
    /// </summary>
    public bool RequireRepositorySelection { get; init; }

    /// <summary>
    /// Delegate bearer tokens for the query plane (SVC-3): <c>SEXTANT_SERVICE_DELEGATE_TOKENS</c>, as <c>tok1;tok2</c>.
    /// A delegate token grants nothing by itself. A <c>tools/call</c> or <c>/query/*</c> request made with one needs
    /// a verified caller assertion, and what that caller may read is decided per caller by its repository grants
    /// (SVC-4). Requires <see cref="CallerAssertion"/> keys, and must differ from every other configured token.
    /// </summary>
    public IReadOnlyList<string> DelegateTokens { get; init; } = [];

    /// <summary>
    /// How caller assertions are verified (SVC-3): the keys, audience, issuers, header, identity providers and
    /// applications bound from <c>SEXTANT_SERVICE_CALLER_*</c>. Off (no keys) by default, in which case any request
    /// that carries an assertion is refused.
    /// </summary>
    public CallerAssertionOptions CallerAssertion { get; init; } = CallerAssertionOptions.Disabled;

    /// <summary>
    /// The most repository grants one user may hold in a tenant (SVC-4, <c>PUT /control/grants/self</c>); creating
    /// one more is 409 <c>grant_limit</c>. Re-granting an existing grant never counts. Tenant-wide grants are bounded
    /// by <see cref="MaxGrantsPerTenant"/> only. <c>SEXTANT_SERVICE_MAX_GRANTS_PER_PRINCIPAL</c> (default 200).
    /// </summary>
    public int MaxGrantsPerPrincipal { get; init; } = DefaultMaxGrantsPerPrincipal;

    /// <summary>
    /// The most repository grants a tenant may hold across all its principals, tenant-wide grants included (SVC-4);
    /// creating one more is 409 <c>grant_limit</c>. <c>SEXTANT_SERVICE_MAX_GRANTS_PER_TENANT</c> (default 5000).
    /// </summary>
    public int MaxGrantsPerTenant { get; init; } = DefaultMaxGrantsPerTenant;

    /// <summary>
    /// The lease of a tenant-wide ('*') grant (issue #179): it authorizes reads only while it was last written
    /// (<c>PUT /control/grants/tenant</c>, which the application's reconcile repeats) within this window, so a tenant
    /// whose application deployment is gone stops authorizing reads without any platform hook. Keep it comfortably
    /// longer than the reconcile interval (nightly). Per-user grants are not leased. <see cref="TimeSpan.Zero"/> =
    /// tenant grants never lapse. <c>SEXTANT_SERVICE_TENANT_GRANT_LEASE_HOURS</c> (whole hours, <c>0</c>-<c>8760</c>;
    /// default 0 = disabled until the application renews grants; see docs/service.md for the rollout order);
    /// anything else fails startup.
    /// </summary>
    public TimeSpan TenantGrantLease { get; init; } = TimeSpan.FromHours(DefaultTenantGrantLeaseHours);

    internal const int DefaultTenantGrantLeaseHours = 0;

    internal const int DefaultMaxGrantsPerPrincipal = 200;
    internal const int DefaultMaxGrantsPerTenant = 5000;

    /// <summary>
    /// The most characters one <c>/mcp</c> tool result may hold, measured on the text the client receives
    /// (<see cref="Sextant.Mcp.ResponseBudget"/>): a list that does not fit ends at the last row that does, with
    /// <c>meta.next_cursor</c> or a hint to narrow the query. <c>SEXTANT_SERVICE_MAX_RESPONSE_CHARS</c> (default
    /// 20,000); a missing, non-positive or unparseable value keeps the default, and a smaller value than
    /// <see cref="Sextant.Mcp.ResponseBudget.MinMaxChars"/> is raised to it.
    /// </summary>
    public int MaxResponseChars { get; init; } = Sextant.Mcp.ResponseBudget.DefaultMaxChars;

    /// <summary>Maximum concurrent MCP reads; zero selects the CPU-based default.</summary>
    public int ReadConcurrency { get; init; }

    /// <summary>Maximum seconds an MCP read waits for reserved capacity or a reader connection.</summary>
    public int ReadAdmissionTimeoutSeconds { get; init; } = 5;

    /// <summary>
    /// Throws when the caller-identity settings are inconsistent (fail closed): invalid <see cref="CallerAssertion"/>
    /// options, delegate tokens without caller keys, or a delegate token that is blank or equal to the control,
    /// query or contribute token or to a read-policy principal's token. Messages never contain a token or key.
    /// </summary>
    /// <exception cref="InvalidOperationException">The settings are invalid.</exception>
    public void ValidateCallerIdentity()
    {
        CallerAssertion.Validate();
        if (DelegateTokens.Count == 0)
            return;
        if (!CallerAssertion.Enabled)
            throw new InvalidOperationException(
                $"{EnvPrefix}DELEGATE_TOKENS requires {EnvPrefix}CALLER_KEYS: a delegate token is only usable with a " +
                "verified caller assertion. Refusing to start with an unverifiable delegate token (fail closed).");

        var others = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in new[] { ControlToken, QueryToken, ContributeToken, ExternalToken })
        {
            if (!string.IsNullOrEmpty(token))
                others.Add(token);
        }
        foreach (var principal in ReadPolicy.Principals)
            others.Add(principal.Token);
        for (var i = 0; i < DelegateTokens.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(DelegateTokens[i]))
                throw new InvalidOperationException(
                    $"{EnvPrefix}DELEGATE_TOKENS entry #{i + 1} is blank. Refusing to start (fail closed).");
            if (others.Contains(DelegateTokens[i]))
                throw new InvalidOperationException(
                    $"{EnvPrefix}DELEGATE_TOKENS entry #{i + 1} equals another configured token (the control, query or " +
                    "contribute token, or a read-policy principal). A delegate token must be distinct so it can never " +
                    "act as a legacy credential. Refusing to start (fail closed).");
        }
    }

    /// <summary>
    /// Throws when the control plane would start unauthenticated by accident (SX-6d, issue #198): no
    /// <see cref="ControlToken"/> and no <see cref="InsecureOpenControlPlane"/> opt-out, or a control token that is
    /// only whitespace (no bearer can ever match it). Run by the host before it serves; the offline backup and restore
    /// commands build their options from the same environment but serve nothing, so they do not call it.
    /// Messages never contain a token.
    /// </summary>
    /// <exception cref="InvalidOperationException">The control plane is not safely configured.</exception>
    public void ValidateControlPlane()
    {
        if (ExternalToken is not null && (string.IsNullOrWhiteSpace(ExternalToken)
            || ExternalToken == ControlToken || ExternalToken == QueryToken || ExternalToken == ContributeToken
            || ReadPolicy.Principals.Any(p => p.Token == ExternalToken)))
            throw new InvalidOperationException($"{EnvPrefix}EXTERNAL_TOKEN must be nonblank and distinct from other tokens.");
        if (!string.IsNullOrEmpty(ControlToken))
        {
            if (string.IsNullOrWhiteSpace(ControlToken))
                throw new InvalidOperationException(
                    $"{EnvPrefix}CONTROL_TOKEN is blank (only whitespace), so no bearer can match it. Set a real " +
                    "control token. Refusing to start (fail closed).");
            return;
        }
        if (!InsecureOpenControlPlane)
            throw new InvalidOperationException(
                $"{EnvPrefix}CONTROL_TOKEN is not set, which would leave the control plane (/control/*: ensure, " +
                "retire, retention, backup, grants, audit) open to anyone who can reach the control port. Set " +
                $"{EnvPrefix}CONTROL_TOKEN, or, for a loopback-only dev service, set " +
                $"{EnvPrefix}INSECURE_OPEN_CONTROL_PLANE=true to run it open. Refusing to start (fail closed).");
    }

    /// <summary>The loud startup warning printed (and logged) while <see cref="ControlPlaneIsOpen"/> holds.</summary>
    public const string OpenControlPlaneWarning =
        "WARNING: INSECURE: " + EnvPrefix + "INSECURE_OPEN_CONTROL_PLANE is set and " + EnvPrefix + "CONTROL_TOKEN is " +
        "not: the control plane (/control/*: ensure, retire, retention, backup, grants, audit) is OPEN to anyone who " +
        "can reach the control port. Use this only for a loopback-bound dev service; set a control token otherwise.";

    /// <summary>
    /// The network interface the HTTP surface binds to. Defaults to <c>localhost</c> (loopback only),
    /// preserving the original dev-safe behavior. Set it to a routable address (e.g. <c>0.0.0.0</c> or a
    /// specific IP) to make the service reachable from other hosts/containers — that widens exposure, so
    /// pair it with network/firewall scoping and the control/query tokens. Kestrel only binds a SPECIFIC
    /// interface for <c>localhost</c> or an IP literal; a non-IP hostname (like <c>0.0.0.0</c>) binds ALL
    /// interfaces, so prefer an IP literal when you need to pin one interface.
    /// </summary>
    public string BindAddress { get; init; } = "localhost";

    /// <summary>Port for the control + query surface (one port hosts both when <see cref="QueryPort"/> matches or is null).</summary>
    public int ControlPort { get; init; } = 3011;

    /// <summary>Optional dedicated query port; when null the query surface shares <see cref="ControlPort"/>.</summary>
    public int? QueryPort { get; init; }

    /// <summary>
    /// How the service obtains the on-disk checkout an ensure request indexes.
    /// <see cref="ServiceCheckoutMode.Locate"/> (the DEFAULT) only LOCATES an already-provisioned checkout
    /// on the persistent checkout volume — byte-identical to the pre-provisioning behavior, no outbound git.
    /// <see cref="ServiceCheckoutMode.Clone"/> makes the node self-sufficient: on a locate miss it clones the
    /// repository at the requested commit into the checkout volume (a durable cache) and then indexes it.
    /// </summary>
    public ServiceCheckoutMode CheckoutMode { get; init; } = ServiceCheckoutMode.Locate;

    /// <summary>
    /// An OPTIONAL access token used only in <see cref="ServiceCheckoutMode.Clone"/> mode to authenticate an
    /// outbound clone of a PRIVATE <c>https</c> repository (and of its submodules on the SAME host). Public
    /// repositories need none. It is never logged, never written into any git config, remote URL or process
    /// argument: it is handed to git only TRANSIENTLY, through environment-scoped config
    /// (<c>GIT_CONFIG_COUNT</c> → an <c>http.https://&lt;repository-host&gt;/.extraheader</c> Basic credential)
    /// scoped to the top-level repository's https host (issue #125). Null → unauthenticated clone.
    /// </summary>
    public string? CheckoutToken { get; init; }

    /// <summary>
    /// Extra https hosts (<c>host</c> or <c>host:port</c>, lower-cased, default port 443 dropped) whose
    /// submodules <see cref="ServiceCheckoutMode.Clone"/> mode may fetch — ANONYMOUSLY: the checkout token is
    /// only ever sent to the top-level repository's own host. A submodule on any other host is left
    /// unpopulated with a <c>url_refused</c> reason (coverage partial). Bound from
    /// <c>SEXTANT_SERVICE_SUBMODULE_HOSTS</c> (comma-separated); a malformed entry fails startup (fail closed).
    /// </summary>
    public IReadOnlyList<string> SubmoduleHosts { get; init; } = [];

    /// <summary>
    /// SSRF policy applied to every <c>POST /control/ensure</c> repository URL BEFORE any job row exists
    /// (SVC-5): https only, no userinfo/query/fragment/non-443 port, a multi-label DNS host (no IP literal or
    /// <c>localhost</c>) on the host allow-list, a path of exactly <c>/{owner}/{repo}</c>, and an optional owner
    /// allow-list. Bound from <c>SEXTANT_SERVICE_REPOSITORY_HOSTS</c> (default <c>github.com</c>; <c>*</c> = any
    /// host that passes the shape rules) and <c>SEXTANT_SERVICE_REPOSITORY_OWNERS</c> (<c>host/owner</c> or
    /// <c>host/*</c>; unset = any owner). A malformed entry fails startup (fail closed). Applies in both
    /// checkout modes; direct <see cref="SnapshotService"/> callers bypass it.
    /// </summary>
    public RepositoryUrlPolicy RepositoryUrlPolicy { get; init; } = RepositoryUrlPolicy.Default;

    /// <summary>
    /// How long an intake refusal waits for its <c>ensure</c>/<c>denied</c> audit row before answering 400
    /// (SVC-5). The refusal itself is a pure decision; the bound only stops it waiting out a running production
    /// that holds the single writer. The write stays service-owned and lands once the writer frees.
    /// </summary>
    internal TimeSpan DeniedAuditWait { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long a persisted queued ensure (issue #406) is still replayed after a restart; an older row is dropped.
    /// <c>SEXTANT_SERVICE_QUEUED_ENSURE_MAX_AGE_HOURS</c> (default 168 = 7 days; a missing, non-positive or
    /// unparseable value keeps the default, and a larger one is clamped to 8760).
    /// </summary>
    public TimeSpan QueuedEnsureMaxAge { get; init; } = TimeSpan.FromHours(DefaultQueuedEnsureMaxAgeHours);

    public int RefreshMaxAttempts { get; init; } = 10;

    internal static int ParseRefreshMaxAttempts(string? value)
    {
        if (value is null)
            return 10;
        if (int.TryParse(value, out var attempts) && attempts > 0)
            return attempts;
        throw new InvalidOperationException("SEXTANT_SERVICE_REFRESH_MAX_ATTEMPTS must be a positive integer.");
    }

    internal const int DefaultQueuedEnsureMaxAgeHours = 168;
    /// <summary>
    /// How long a control write waits before it answers without the single writer (issue #158): a
    /// <c>POST /control/ensure?wait=false</c> returns <c>202</c> with a reserved <c>job_id</c> after its queued
    /// admission is durable, and a <c>POST /control/branches/retire</c> returns <c>202 {"status":"accepted"}</c>.
    /// If SQLite cannot durably record an ensure admission within this bound, it returns <c>503</c> instead. Either
    /// accepted write stays queued, service-owned, and applies in submission order once the writer frees. Keep it
    /// well under the callers' HTTP timeout. <c>SEXTANT_SERVICE_CONTROL_WRITE_WAIT_SECONDS</c> (default 5); a missing,
    /// non-positive or unparseable value keeps the default, and a larger value is clamped to
    /// <see cref="MaxControlWriteWaitSeconds"/>.
    /// </summary>
    public TimeSpan ControlWriteWait { get; init; } = TimeSpan.FromSeconds(DefaultControlWriteWaitSeconds);

    internal const int DefaultControlWriteWaitSeconds = 5;

    /// <summary>
    /// How long a grant write waits for SQLite's write lock before it answers <c>503</c> with <c>Retry-After</c>
    /// (issue #342). It runs on its own connection outside the write gate, so a long index batch or checkpoint can
    /// hold the lock; keep it well under the callers' HTTP timeout (commonly 30 s) so they see the 503, not a
    /// timeout. The wait is rounded up to whole seconds (the connection's command timeout).
    /// <c>SEXTANT_SERVICE_GRANT_WRITE_BUSY_TIMEOUT_SECONDS</c> (default 10); must be positive.
    /// </summary>
    public TimeSpan GrantWriteBusyTimeout { get; init; } = TimeSpan.FromSeconds(DefaultGrantWriteBusyTimeoutSeconds);

    internal const int DefaultGrantWriteBusyTimeoutSeconds = 10;

    /// <summary>
    /// A write transaction that holds the catalog's write lock longer than this, or a lock acquisition that waits
    /// longer, is logged as a warning naming its owner and counted in <c>/control/metrics</c> (issue #342).
    /// <c>SEXTANT_SERVICE_WRITE_LOCK_WARN_SECONDS</c> (default 5); must be positive.
    /// </summary>
    public TimeSpan WriteLockWarnThreshold { get; init; } = TimeSpan.FromSeconds(DefaultWriteLockWarnSeconds);

    internal const int DefaultWriteLockWarnSeconds = 5;

    /// <summary>
    /// The write-lock hold the incremental vacuum steps aim for (issue #344): each step's page count adapts toward it,
    /// starting small. <c>SEXTANT_SERVICE_VACUUM_TARGET_HOLD_MS</c> (default 1000); 10 to 60000.
    /// </summary>
    public TimeSpan VacuumTargetHold { get; init; } = Sextant.Store.IncrementalVacuum.DefaultTargetHold;

    /// <summary>
    /// Longest an index write batch holds the catalog write lock before it is committed at the next row (issue #344).
    /// <c>SEXTANT_SERVICE_INDEX_BATCH_MAX_HOLD_MS</c> (default 2000); 0 disables the cap, otherwise 100 to 600000.
    /// </summary>
    public TimeSpan IndexBatchMaxHold { get; init; } = TimeSpan.FromMilliseconds(DefaultIndexBatchMaxHoldMs);

    /// <summary>
    /// How long an index write session lets a waiting in-process writer (grant write, lease renewal) take the lock
    /// between two batches (issue #344). <c>SEXTANT_SERVICE_INDEX_YIELD_TO_WAITERS_MS</c> (default 500); 0 disables,
    /// otherwise 10 to 60000.
    /// </summary>
    public TimeSpan IndexYieldToWaitersCap { get; init; } = TimeSpan.FromMilliseconds(DefaultIndexYieldToWaitersMs);

    internal const int DefaultIndexBatchMaxHoldMs = 2000;
    internal const int DefaultIndexYieldToWaitersMs = 500;

    /// <summary>Applies the service's write-session tunables to <paramref name="options"/>.</summary>
    public Sextant.Store.IndexWriteOptions ApplyTo(Sextant.Store.IndexWriteOptions options) =>
        options with { MaxBatchHold = IndexBatchMaxHold, YieldToWaitersCap = IndexYieldToWaitersCap };

    internal static TimeSpan ParseMillis(string name, string? value, int defaultMs, int minMs, int maxMs, bool zeroAllowed)
    {
        if (value is null)
            return TimeSpan.FromMilliseconds(defaultMs);
        if (!int.TryParse(value.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var ms)
            || !((zeroAllowed && ms == 0) || (ms >= minMs && ms <= maxMs)))
            throw new InvalidOperationException(
                $"Environment variable {EnvPrefix}{name} has an invalid value '{value}'. Use a whole number of milliseconds " +
                (zeroAllowed ? $"(0 turns it off) from {minMs} to {maxMs}." : $"from {minMs} to {maxMs}."));
        return TimeSpan.FromMilliseconds(ms);
    }

    internal static TimeSpan ParsePositiveSeconds(string name, string? value, int defaultSeconds, int maximum = 3600)
    {
        if (value is null)
            return TimeSpan.FromSeconds(defaultSeconds);
        if (!int.TryParse(value.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds) || seconds <= 0 || seconds > maximum)
            throw new InvalidOperationException(
                $"Environment variable {EnvPrefix}{name} has an invalid value '{value}'. Use a whole number of seconds " +
                $"from 1 to {maximum}.");
        return TimeSpan.FromSeconds(seconds);
    }

    internal static TimeSpan ParseTenantGrantLeaseHours(string? value)
    {
        if (value is null)
            return TimeSpan.FromHours(DefaultTenantGrantLeaseHours);
        if (!int.TryParse(value.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var hours) || hours > 8760)
            throw new InvalidOperationException(
                $"Environment variable {EnvPrefix}TENANT_GRANT_LEASE_HOURS has an invalid value '{value}'. Use a whole " +
                "number of hours from 0 (no lease) to 8760.");
        return TimeSpan.FromHours(hours);
    }

    /// <summary>The largest <see cref="ControlWriteWait"/> the environment can set, in seconds.</summary>
    public const int MaxControlWriteWaitSeconds = 25;

    /// <summary>
    /// Upper bound on how many times an identity's job may run before a persistently-RETRYABLE provisioning
    /// failure (a transient clone/fetch error in <see cref="ServiceCheckoutMode.Clone"/> mode — network,
    /// DNS, timeout, remote 5xx/429) is recorded as a terminal <see cref="SnapshotJobStatus.Failed"/> instead
    /// of being requeued for the next ensure. This is the safety bound that stops a MIS-classified permanent
    /// failure (or a genuinely-down remote) from retrying forever. It conservatively shares the job-wide
    /// attempt counter, so any prior cancellation re-attempts or reclaimed-snapshot regenerations for the
    /// same identity also count toward it. DETERMINISTIC failures (no solution, commit/repo not found, auth
    /// refused, bad URL) are never retried — they stay terminal on the FIRST ensure regardless of this bound.
    /// </summary>
    public int MaxProvisioningAttempts { get; init; } = 5;

    /// <summary>Writer-lease TTL. The service holds a single-writer lease for its lifetime (issue #38).</summary>
    public TimeSpan LeaseTtl { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long <see cref="SnapshotService.Dispose"/> waits for in-flight ensures to finish after shutdown
    /// cancelled their workers (issue #148), so each cancelled job is requeued while the writer lease is
    /// still held. A worker that ignores cancellation past this bound is abandoned: the writer lease is
    /// abandoned too (left to expire by its TTL, never released under the straggler), its job stays running,
    /// and the next service instance's startup reconcile requeues it.
    /// </summary>
    public TimeSpan ShutdownDrainTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Remote peer base URLs for snapshot federation (issue #51). Empty for a standalone node.</summary>
    public IReadOnlyList<string> Peers { get; init; } = [];

    /// <summary>Per-request timeout for a remote federation fetch before falling back to the cached base (issue #51).</summary>
    public TimeSpan RemoteFetchTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Retention policy applied by the service-owned retention/GC pass (issues #46/#37/#54).</summary>
    public RetentionPolicy Retention { get; init; } = new();

    /// <summary>
    /// The service-owned maintenance loop (issue #299): idle-branch retirement every tick and the daily scheduled
    /// retention pass. Bound from <c>SEXTANT_SERVICE_MAINTENANCE_INTERVAL_MINUTES</c>,
    /// <c>SEXTANT_SERVICE_BRANCH_IDLE_RETIRE_DAYS</c>, <c>SEXTANT_SERVICE_BRANCH_IDLE_RETIRE_MAX_PER_PASS</c>,
    /// <c>SEXTANT_SERVICE_RETENTION_SCHEDULE</c>, <c>SEXTANT_SERVICE_RETENTION_SCHEDULE_HOUR_UTC</c>,
    /// <c>SEXTANT_SERVICE_REPOSITORY_RECLAIM_DAYS</c> and <c>SEXTANT_SERVICE_REPOSITORY_RECLAIM_MAX_PER_PASS</c>.
    /// </summary>
    public MaintenancePolicy Maintenance { get; init; } = new();

    /// <summary>A human-readable identifier for this service instance (lease holder + logs).</summary>
    public string Holder { get; init; } = $"sextant-service@{Environment.MachineName}#{Environment.ProcessId}";

    /// <summary>
    /// The node's own profile/feature configuration hash, folded into a request's snapshot identity when
    /// the request omits <see cref="EnsureSnapshotRequest.ConfigHash"/>. The live worker publishes under
    /// the orchestrator's <c>IndexProfileDescriptor.ConfigurationHash</c>, so defaulting the request
    /// identity to the SAME hash is what lets the service's idempotency lookup find the worker's published
    /// snapshot. Null for tests whose fake worker publishes under the request's own (config-less) identity.
    /// </summary>
    public string? DefaultConfigHash { get; init; }

    /// <summary>
    /// The producing NODE's default worker-capability fingerprint (Phase 15), folded into a request's
    /// snapshot identity (and stamped into the published snapshot) so request identity == published
    /// identity and an incompatible-capability reuse is blocked (criterion 5). Defaults to this host's
    /// <see cref="WorkerCapability.LocalDefault"/> fingerprint. Null for tests whose fake worker publishes
    /// under the request's own (capability-less) identity — keeping their identity byte-identical to
    /// before Phase 15.
    /// </summary>
    public string? DefaultCapabilityFingerprint { get; init; }

    /// <summary>
    /// The per-repository/profile platform-routing policy (Phase 15): whether the service may escalate a
    /// project off the default (Linux) worker to a native one, and to which OS families. Defaults to
    /// <see cref="PlatformRoutingPolicy.Default"/> (auto-escalate to any compatible native worker).
    /// </summary>
    public PlatformRoutingPolicy PlatformRouting { get; init; } = PlatformRoutingPolicy.Default;

    /// <summary>
    /// The client/CI contribution policy (Phase 16): how strictly the service authorizes and Git-content-
    /// verifies an uploaded contribution, and the max artifact size. Defaults to the dev-open posture
    /// (<see cref="ContributionPolicy.Default"/>) so a single-node service accepts contributions with no
    /// auth server / Git provider wired; a multi-tenant deployment sets the require-* flags true.
    /// </summary>
    public ContributionPolicy Contribution { get; init; } = ContributionPolicy.Default;

    /// <summary>
    /// The enforced evaluation-sandbox limits for the service worker (Phase 17, criterion 2). MSBuild
    /// evaluation of a checkout is an UNTRUSTED execution boundary even for a private repo, so the worker
    /// always evaluates under this policy. Defaults to <see cref="SandboxPolicy.Enforced"/>; the single-node
    /// local CLI/daemon path does not run the service worker, so local operation stays byte-identical.
    /// </summary>
    public SandboxPolicy Sandbox { get; init; } = SandboxPolicy.Enforced;

    /// <summary>
    /// Issue #113: when true (the default) the worker temporarily neutralizes a checkout's <c>global.json</c>
    /// SDK pin that hostfxr cannot satisfy on this node (e.g. <c>"rollForward": "disable"</c> on an SDK band
    /// the container lacks) for the MSBuild load only, restoring the committed file before indexing, and
    /// records a <c>sdk_pin_overridden</c> diagnostic. When false such a pin fails the load (or skips the
    /// projects it governs) with a typed <c>sdk_resolution_failed</c> diagnostic. A pin that resolves is
    /// never touched either way. <c>SEXTANT_SERVICE_SDK_PIN_OVERRIDE</c>.
    /// </summary>
    public bool SdkPinOverride { get; init; } = true;

    /// <summary>
    /// The <see cref="SnapshotIdentity.SdkPinPolicy"/> component folded into every ensure request's identity
    /// (issue #113). It is null for the default override-on policy, so identities stay byte-identical to before
    /// #113, and <c>strict</c> when <see cref="SdkPinOverride"/> is off. Flipping the toggle therefore changes the
    /// identity, and the next ensure of a commit REBUILDS it rather than reusing a snapshot (or a failed job)
    /// produced under the other policy. The worker publishes under the same value
    /// (<see cref="SdkPin.SdkPinGuard.IdentityComponent"/>), because the host builds its guard from this toggle.
    /// </summary>
    public string? SdkPinIdentityComponent => SdkPin.SdkPinOptions.IdentityComponentFor(SdkPinOverride);

    /// <summary>
    /// When true (the default) the worker runs <c>dotnet restore</c> on each selected solution before loading it,
    /// so package compile assets and the SDK's transitive project references are present and code that uses
    /// them binds. A failed or partial restore never fails the job: the load proceeds and the recorded coverage
    /// names what the restore could not resolve. <c>SEXTANT_SERVICE_PACKAGE_RESTORE</c>.
    /// </summary>
    public bool PackageRestore { get; init; } = true;

    /// <summary>
    /// When true (the default) each per-solution <c>dotnet restore</c> runs with
    /// <c>-p:RestoreUseStaticGraphEvaluation=true</c> (faster), and a pass that fails as a whole is re-run once without
    /// it (issue #272). Turn it off for a service whose repositories inject package or project references from MSBuild
    /// targets. Not part of the snapshot identity. <c>SEXTANT_SERVICE_RESTORE_STATIC_GRAPH</c>.
    /// </summary>
    public bool RestoreStaticGraph { get; init; } = PackageRestoreRunner.DefaultStaticGraphRestore;

    /// <summary>
    /// The cap on MSBuild worker processes (<c>-maxcpucount:N</c>) of every restore invocation (issue #325): without it
    /// MSBuild starts one ~200 MB node per CPU, which adds GiBs to the container during a large restore. Default
    /// <see cref="PackageRestoreRunner.DefaultMaxNodes"/> (2); a missing, malformed or non-positive value means the default;
    /// clamped to <see cref="PackageRestoreRunner.MaxMaxNodes"/>. Not part of the snapshot identity.
    /// <c>SEXTANT_SERVICE_RESTORE_MAX_NODES</c>.
    /// </summary>
    public int RestoreMaxNodes { get; init; } = PackageRestoreRunner.DefaultMaxNodes;

    /// <summary>
    /// The wall-clock bound on the restore step of one job, across every selected solution
    /// (<c>SEXTANT_SERVICE_PACKAGE_RESTORE_TIMEOUT_SECONDS</c>, default 300). On expiry the restore process tree
    /// is killed and the load proceeds with whatever was restored.
    /// </summary>
    public TimeSpan PackageRestoreTimeout { get; init; } = PackageRestoreRunner.DefaultTimeout;

    /// <summary>
    /// Credentials for private package source HOSTS (issue #231), from
    /// <c>SEXTANT_SERVICE_PACKAGE_SOURCE_CREDENTIALS</c> (<c>host=username:password;…</c>; unset → none; malformed →
    /// refuse to start). The restore hands each to NuGet only for an <c>https</c> request to exactly its host, through
    /// <see cref="FeedCredentialPlugin"/>; a repository's <c>nuget.config</c> cannot redirect it. They do not change
    /// a snapshot identity: a commit indexed before they were configured keeps its snapshot until a rebuild.
    /// </summary>
    public IReadOnlyList<PackageSourceCredential> PackageSourceCredentials { get; init; } = [];

    /// <summary>
    /// The bound on all per-repository NuGet package folders together (issue #272,
    /// <c>SEXTANT_SERVICE_PACKAGE_CACHE_MAX_MB</c>, default 10240 MiB). Over it, whole folders are evicted least
    /// recently used first. Zero disables the cache: each job restores into its own scratch folder again.
    /// </summary>
    public long PackageCacheMaxBytes { get; init; } = PackageCache.DefaultMaxBytes;

    /// <summary>
    /// Maximum size of one repository's persistent ancestry graph
    /// (<c>SEXTANT_SERVICE_ANCESTRY_CACHE_MAX_MB</c>, default 1024 MiB). An oversized graph is rotated and that
    /// ancestry check returns unknown; the next check rebuilds it. Must be a positive whole number of MiB.
    /// </summary>
    public long AncestryCacheMaxBytes { get; init; } = CloningCheckoutProvider.DefaultAncestryCacheMaxBytes;

    /// <summary>Independent timeout for background ancestry graph builds.</summary>
    public TimeSpan AncestryBuildTimeout { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// In <c>clone</c> mode, fetch each new commit into a per-repository bare object store on the cache volume and
    /// copy the checkout from it, so only objects the store lacks cross the network (issue #272,
    /// <c>SEXTANT_SERVICE_GIT_OBJECT_STORE</c>, default true). False fetches every commit from the remote afresh.
    /// </summary>
    public bool GitObjectStore { get; init; } = true;

    /// <summary>Priority among eligible default-branch repositories, keyed by canonical repository URL.</summary>
    public IReadOnlyDictionary<string, int> RepositoryQueuePriorities { get; init; } =
        new Dictionary<string, int>();

    /// <summary>
    /// Minimum time between two production starts of one branch, keyed by canonical repository URL (issue #489,
    /// <c>SEXTANT_SERVICE_REPOSITORY_INDEX_INTERVAL_MINUTES</c>). A repository that is not listed has none.
    /// </summary>
    public IReadOnlyDictionary<string, TimeSpan> RepositoryIndexIntervals { get; init; } =
        new Dictionary<string, TimeSpan>();

    internal const int MaxRepositoryIndexIntervalMinutes = 1440;

    /// <summary>
    /// Maximum consecutive expedited default-branch writer turns while normal work waits
    /// (<c>SEXTANT_SERVICE_EXPEDITED_STREAK_LIMIT</c>, default 8; range 1–1000).
    /// </summary>
    public int ExpeditedStreakLimit { get; init; } = WriteGate.DefaultExpeditedStreakLimit;

    /// <summary>
    /// Build a source generator that a project references as a PROJECT, from the workspace, and run it in the service process
    /// (<c>SEXTANT_SERVICE_BUILD_GENERATOR_PROJECTS</c>, default true; issue #352). That code is repository source, so false
    /// builds nothing and leaves such a generator unresolved.
    /// </summary>
    public bool BuildGeneratorProjects { get; init; } = true;

    /// <summary>
    /// How often the service reads each tracked default branch's head from its remote, for the index-freshness metric
    /// (issue #355, <c>SEXTANT_SERVICE_FRESHNESS_CHECK_MINUTES</c>, default 5, clamped to 1440; 0 turns it off). Active
    /// only in clone mode, where the service can reach remotes.
    /// </summary>
    public TimeSpan FreshnessCheckInterval { get; init; } = TimeSpan.FromMinutes(DefaultFreshnessCheckMinutes);

    /// <summary>The most repositories <c>GET /control/report</c> lists; a longer catalog is cut and flagged <c>truncated</c>.</summary>
    public int ReportMaxRepositories { get; init; } = 500;

    /// <summary>
    /// The wall-clock bound of one <c>GET /control/report</c>. The catalog reads are interrupted when it passes; counts
    /// not measured by then are left out of the report and measured by a later one.
    /// </summary>
    public TimeSpan ReportBudget { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>The most no-supported-code repositories <c>GET /control/report</c> reads; more are cut and flagged <c>truncated</c>.</summary>
    public int ReportMaxNoCodeJobs { get; init; } = 10_000;

    public const int DefaultFreshnessCheckMinutes = 5;
    public const int MaxFreshnessCheckMinutes = 1440;

    /// <summary>
    /// The <see cref="SnapshotIdentity.RestorePolicy"/> component folded into every ensure request's identity:
    /// null for the default restore-on policy and <c>off</c> when <see cref="PackageRestore"/> is disabled, so
    /// flipping the toggle rebuilds a commit instead of reusing a snapshot produced under the other policy.
    /// The worker publishes under the same value (<see cref="PackageRestoreRunner.IdentityComponentFor"/>).
    /// </summary>
    public string? RestoreIdentityComponent => PackageRestoreRunner.IdentityComponentFor(PackageRestore);

    private const string EnvPrefix = "SEXTANT_SERVICE_";

    /// <summary>
    /// Builds options from environment variables, falling back to the repo <see cref="SextantConfiguration"/>
    /// for the database path and to a data directory rooted at <c>.sextant/service</c> for volumes. Missing
    /// values take documented defaults so a bare <c>sextant service</c> works out of the box.
    /// </summary>
    public static ServiceOptions FromEnvironment(SextantConfiguration? config = null)
    {
        config ??= SextantConfiguration.Load();
        var dbPath = Env("DB_PATH") ?? config.DbPath;
        var dataRoot = Env("DATA_ROOT")
            ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(dbPath)) is { Length: > 0 } dir ? dir : ".", "service");

        var options = new ServiceOptions
        {
            CatalogDbPath = dbPath,
            Volumes = ServiceVolumes.Rooted(dataRoot,
                checkoutRoot: Env("CHECKOUT_ROOT"),
                artifactRoot: Env("ARTIFACT_ROOT"),
                cacheRoot: Env("CACHE_ROOT"),
                scratchRoot: Env("SCRATCH_ROOT")),
            ControlToken = SecretEnv("CONTROL_TOKEN"),
            InsecureOpenControlPlane = EnvBool("INSECURE_OPEN_CONTROL_PLANE") ?? false,
            QueryToken = SecretEnv("QUERY_TOKEN"),
            ContributeToken = SecretEnv("CONTRIBUTE_TOKEN"),
            ExternalToken = SecretEnv("EXTERNAL_TOKEN"),
            ExternalRepositories = (Env("EXTERNAL_REPOSITORIES") ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
            ExternalMaxConcurrent = EnvInt("EXTERNAL_MAX_CONCURRENT") ?? 1,
            ExternalPlacementTimeout = ParsePositiveSeconds("EXTERNAL_PLACEMENT_SECONDS", Env("EXTERNAL_PLACEMENT_SECONDS"), 120),
            ExternalLease = ParsePositiveSeconds("EXTERNAL_LEASE_SECONDS", Env("EXTERNAL_LEASE_SECONDS"), 300),
            ExternalHardCap = ParsePositiveSeconds("EXTERNAL_HARD_CAP_SECONDS", Env("EXTERNAL_HARD_CAP_SECONDS"), 7200, 86400),
            ReadPolicy = ReadAuthorizationPolicy.Parse(SecretEnv("READ_POLICY")),
            RequireRepositorySelection = EnvBool("REQUIRE_REPOSITORY_SELECTION") ?? false,
            DelegateTokens = ParseDelegateTokens(SecretEnv("DELEGATE_TOKENS")),
            CallerAssertion = ParseCallerAssertion(
                SecretEnv("CALLER_KEYS"), Env("CALLER_AUDIENCE"), Env("CALLER_ISSUERS"), Env("CALLER_HEADER"),
                Env("CALLER_IDPS"), Env("CALLER_APPS")),
            MaxGrantsPerPrincipal = EnvInt("MAX_GRANTS_PER_PRINCIPAL") is int perPrincipal and > 0
                ? perPrincipal : DefaultMaxGrantsPerPrincipal,
            MaxGrantsPerTenant = EnvInt("MAX_GRANTS_PER_TENANT") is int perTenant and > 0
                ? perTenant : DefaultMaxGrantsPerTenant,
            TenantGrantLease = ParseTenantGrantLeaseHours(Env("TENANT_GRANT_LEASE_HOURS")),
            MaxResponseChars = Sextant.Mcp.ResponseBudget.Clamp(EnvInt("MAX_RESPONSE_CHARS")),
            ReadConcurrency = EnvInt("READ_CONCURRENCY") is int readConcurrency and >= 0
                ? readConcurrency : config.ReadConcurrency,
            ReadAdmissionTimeoutSeconds = EnvInt("READ_ADMISSION_TIMEOUT_SECONDS") is int readTimeout and > 0
                ? Math.Min(readTimeout, 120) : Math.Clamp(config.ReadAdmissionTimeoutSeconds, 1, 120),
            BindAddress = EnvHost("BIND_ADDRESS") ?? "localhost",
            ControlPort = EnvInt("CONTROL_PORT") ?? 3011,
            QueryPort = EnvInt("QUERY_PORT"),
            CheckoutMode = ParseCheckoutMode(Env("CHECKOUT_MODE")),
            CheckoutToken = SecretEnv("CHECKOUT_TOKEN"),
            SubmoduleHosts = ParseSubmoduleHosts(Env("SUBMODULE_HOSTS")),
            RepositoryUrlPolicy = ParseRepositoryUrlPolicy(Env("REPOSITORY_HOSTS"), Env("REPOSITORY_OWNERS")),
            // Bound retryable-provisioning re-attempts. Out-of-range/invalid values fall back to the default
            // (5) rather than failing start, and are clamped to a sane ceiling so a huge configured value
            // cannot defeat the safety bound.
            MaxProvisioningAttempts = EnvInt("MAX_PROVISIONING_ATTEMPTS") is int a and > 0 and <= 100 ? a : 5,
            LeaseTtl = EnvInt("LEASE_TTL_SECONDS") is int ttl and > 0 ? TimeSpan.FromSeconds(ttl) : TimeSpan.FromSeconds(30),
            ControlWriteWait = TimeSpan.FromSeconds(EnvInt("CONTROL_WRITE_WAIT_SECONDS") is int writeWait and > 0
                ? Math.Min(writeWait, MaxControlWriteWaitSeconds) : DefaultControlWriteWaitSeconds),
            Peers = Env("PEERS") is { Length: > 0 } peers
                ? peers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : [],
            RemoteFetchTimeout = EnvInt("REMOTE_TIMEOUT_SECONDS") is int t and > 0 ? TimeSpan.FromSeconds(t) : TimeSpan.FromSeconds(10),
            Retention = WithUnitMax(config.Retention, EnvInt("RETENTION_UNIT_MAX_SECONDS")),
            Maintenance = ParseMaintenance(
                Env("MAINTENANCE_INTERVAL_MINUTES"), Env("BRANCH_IDLE_RETIRE_DAYS"),
                Env("BRANCH_IDLE_RETIRE_MAX_PER_PASS"), EnvBool("RETENTION_SCHEDULE"),
                Env("RETENTION_SCHEDULE_HOUR_UTC"), Env("RETENTION_PASS_SECONDS"),
                Env("REPOSITORY_RECLAIM_DAYS"), Env("REPOSITORY_RECLAIM_MAX_PER_PASS"),
                Env("RETENTION_BURST_SECONDS"), Env("RETENTION_CONTINUE_MINUTES"), Env("MAINTENANCE_TICK_DEADLINE_SECONDS"),
                Env("BRANCH_UPSTREAM_CHECK_MINUTES"), Env("BRANCH_UPSTREAM_CHECK_MAX_REPOSITORIES_PER_TICK"),
                Env("BRANCH_UPSTREAM_HEAL_MAX_PER_TICK"), Env("BRANCH_IDLE_PASS_SECONDS"), Env("RETENTION_INTERLEAVE_SECONDS")),
            // Fold the node's own profile hash into request identities by default, so an ensure request that
            // omits ConfigHash resolves to the SAME identity_hash the local worker's orchestrator publishes
            // under (IndexProfileDescriptor.ConfigurationHash) — without it the idempotency lookup misses.
            DefaultConfigHash = IndexProfileDescriptor.FromConfiguration(config).ConfigurationHash,
            // The producing node's default capability (Phase 15). Folded into request identity and stamped
            // into published snapshots so request identity == published identity and cross-node reuse under
            // an incompatible capability is blocked (criterion 5).
            DefaultCapabilityFingerprint = WorkerCapability.LocalDefault.Fingerprint,
            PlatformRouting = PlatformRoutingPolicy.Parse(config.PlatformRouting),
            // Client/CI contribution policy (Phase 16). Dev-open by default; a multi-tenant deployment sets
            // the require-* flags true (and wires a real authorizer/provider — enforced fail-closed at Start).
            Contribution = new ContributionPolicy
            {
                RequireAuthorization = EnvBool("CONTRIB_REQUIRE_AUTH") ?? false,
                RequireGitContentVerification = EnvBool("CONTRIB_REQUIRE_GIT_VERIFY") ?? false,
                MaxArtifactBytes = EnvLong("CONTRIB_MAX_ARTIFACT_BYTES") is long max and > 0
                    ? max : ContributionPolicy.Default.MaxArtifactBytes
            },
            // Evaluation sandbox (criterion 2). Enforced by default; a deployment can widen the budgets or
            // (rarely, e.g. a fully trusted single-tenant node) allow network. Secrets are always scrubbed
            // unless explicitly disabled.
            Sandbox = new SandboxPolicy
            {
                Enabled = EnvBool("SANDBOX_ENABLED") ?? true,
                TimeBudget = EnvInt("SANDBOX_TIME_BUDGET_SECONDS") is int secs and > 0
                    ? TimeSpan.FromSeconds(secs) : SandboxPolicy.Enforced.TimeBudget,
                MemoryBudgetBytes = EnvLong("SANDBOX_MEMORY_BUDGET_BYTES") is long mem and > 0
                    ? mem : SandboxPolicy.Enforced.MemoryBudgetBytes,
                AllowNetwork = EnvBool("SANDBOX_ALLOW_NETWORK") ?? false,
                ScrubSecrets = EnvBool("SANDBOX_SCRUB_SECRETS") ?? true
            },
            SdkPinOverride = EnvBool("SDK_PIN_OVERRIDE") ?? true,
            PackageRestore = EnvBool("PACKAGE_RESTORE") ?? true,
            RestoreStaticGraph = EnvBool("RESTORE_STATIC_GRAPH") ?? PackageRestoreRunner.DefaultStaticGraphRestore,
            RestoreMaxNodes = EnvInt("RESTORE_MAX_NODES") is int maxNodes and > 0
                ? Math.Min(maxNodes, PackageRestoreRunner.MaxMaxNodes) : PackageRestoreRunner.DefaultMaxNodes,
            PackageRestoreTimeout = EnvInt("PACKAGE_RESTORE_TIMEOUT_SECONDS") is int restoreSeconds and > 0
                ? TimeSpan.FromSeconds(restoreSeconds) : PackageRestoreRunner.DefaultTimeout,
            PackageSourceCredentials = ParsePackageSourceCredentials(SecretEnv("PACKAGE_SOURCE_CREDENTIALS")),
            PackageCacheMaxBytes = ParsePackageCacheMaxBytes(Env("PACKAGE_CACHE_MAX_MB")),
            GitObjectStore = EnvBool("GIT_OBJECT_STORE") ?? true,
            AncestryCacheMaxBytes = ParseAncestryCacheMaxBytes(Env("ANCESTRY_CACHE_MAX_MB")),
            AncestryBuildTimeout = ParsePositiveSeconds("ANCESTRY_BUILD_TIMEOUT_SECONDS", Env("ANCESTRY_BUILD_TIMEOUT_SECONDS"), 900),
            RepositoryQueuePriorities = ParseRepositoryQueuePriorities(Env("REPOSITORY_QUEUE_PRIORITIES")),
            RepositoryIndexIntervals = ParseRepositoryIndexIntervals(Env("REPOSITORY_INDEX_INTERVAL_MINUTES"), Console.Error.WriteLine),
            ExpeditedStreakLimit = ParseExpeditedStreakLimit(Env("EXPEDITED_STREAK_LIMIT")),
            RefreshMaxAttempts = ParseRefreshMaxAttempts(Environment.GetEnvironmentVariable(EnvPrefix + "REFRESH_MAX_ATTEMPTS")),
            QueuedEnsureMaxAge = TimeSpan.FromHours(EnvInt("QUEUED_ENSURE_MAX_AGE_HOURS") is int ageHours && ageHours > 0
                ? Math.Min(ageHours, 8760) : DefaultQueuedEnsureMaxAgeHours),
            BuildGeneratorProjects = EnvBool("BUILD_GENERATOR_PROJECTS") ?? true,
            FreshnessCheckInterval = TimeSpan.FromMinutes(EnvInt("FRESHNESS_CHECK_MINUTES") is int freshnessMinutes && freshnessMinutes >= 0
                ? Math.Min(freshnessMinutes, MaxFreshnessCheckMinutes) : DefaultFreshnessCheckMinutes),
            GrantWriteBusyTimeout = ParsePositiveSeconds(
                "GRANT_WRITE_BUSY_TIMEOUT_SECONDS", Env("GRANT_WRITE_BUSY_TIMEOUT_SECONDS"), DefaultGrantWriteBusyTimeoutSeconds),
            WriteLockWarnThreshold = ParsePositiveSeconds(
                "WRITE_LOCK_WARN_SECONDS", Env("WRITE_LOCK_WARN_SECONDS"), DefaultWriteLockWarnSeconds),
            VacuumTargetHold = ParseMillis(
                "VACUUM_TARGET_HOLD_MS", Env("VACUUM_TARGET_HOLD_MS"), 1000, 10, 60_000, zeroAllowed: false),
            IndexBatchMaxHold = ParseMillis(
                "INDEX_BATCH_MAX_HOLD_MS", Env("INDEX_BATCH_MAX_HOLD_MS"), DefaultIndexBatchMaxHoldMs, 100, 600_000, zeroAllowed: true),
            IndexYieldToWaitersCap = ParseMillis(
                "INDEX_YIELD_TO_WAITERS_MS", Env("INDEX_YIELD_TO_WAITERS_MS"), DefaultIndexYieldToWaitersMs, 10, 60_000, zeroAllowed: true)
        };
        options.ValidateCallerIdentity();
        return options;
    }

    /// <summary>
    /// Parses <c>SEXTANT_SERVICE_PACKAGE_CACHE_MAX_MB</c> (MiB). Unset → <see cref="PackageCache.DefaultMaxBytes"/>;
    /// <c>0</c> → disabled; anything that is not a non-negative whole number THROWS, since the setting bounds disk use.
    /// </summary>
    internal static long ParsePackageCacheMaxBytes(string? value)
    {
        if (value is null)
            return PackageCache.DefaultMaxBytes;
        if (!long.TryParse(value.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var mib) || mib > long.MaxValue / (1024 * 1024))
            throw new InvalidOperationException(
                $"Environment variable {EnvPrefix}PACKAGE_CACHE_MAX_MB has an invalid value '{value}'. Use a whole number " +
                "of MiB (0 disables the package cache). Refusing to start with an unbounded or ambiguous cache size.");
        return mib * 1024 * 1024;
    }

    internal static long ParseAncestryCacheMaxBytes(string? value)
    {
        if (value is null)
            return CloningCheckoutProvider.DefaultAncestryCacheMaxBytes;
        if (!long.TryParse(value.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var mib)
            || mib <= 0 || mib > long.MaxValue / (1024 * 1024))
            throw new InvalidOperationException(
                $"Environment variable {EnvPrefix}ANCESTRY_CACHE_MAX_MB has an invalid value '{value}'. " +
                "Use a positive whole number of MiB. Refusing to start with an unbounded ancestry cache.");
        return mib * 1024 * 1024;
    }

    internal static IReadOnlyDictionary<string, int> ParseRepositoryQueuePriorities(string? value)
    {
        var priorities = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(value))
            return priorities;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(value);
            foreach (var entry in document.RootElement.EnumerateObject())
            {
                var key = Grants.RepositoryGrantKey.Of(entry.Name);
                if (key.Length == 0 || !entry.Value.TryGetInt32(out var priority) || !priorities.TryAdd(key, priority))
                    throw new FormatException();
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            throw new InvalidOperationException(
                $"Environment variable {EnvPrefix}REPOSITORY_QUEUE_PRIORITIES must be a JSON object mapping unique repository URLs to integer priorities.");
        }
        return priorities;
    }

    /// <summary>
    /// Parses <c>SEXTANT_SERVICE_REPOSITORY_INDEX_INTERVAL_MINUTES</c>, a JSON object like
    /// <c>REPOSITORY_QUEUE_PRIORITIES</c>. It only limits write load, so an invalid value never stops the service: it is
    /// ignored with a warning that names the entry by position (a URL may carry credentials). <c>0</c> is off.
    /// </summary>
    internal static IReadOnlyDictionary<string, TimeSpan> ParseRepositoryIndexIntervals(string? value, Action<string>? warn = null)
    {
        const string Name = EnvPrefix + "REPOSITORY_INDEX_INTERVAL_MINUTES";
        var intervals = new Dictionary<string, TimeSpan>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(value))
            return intervals;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(value);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var position = 0;
            foreach (var entry in document.RootElement.EnumerateObject())
            {
                position++;
                var key = Grants.RepositoryGrantKey.Of(entry.Name);
                if (key.Length == 0 || entry.Value.ValueKind != System.Text.Json.JsonValueKind.Number
                    || !entry.Value.TryGetInt32(out var minutes) || minutes < 0 || !seen.Add(key))
                {
                    warn?.Invoke($"WARNING: {Name} entry {position} is ignored: use a unique repository URL and a whole number of minutes from 0 to {MaxRepositoryIndexIntervalMinutes}.");
                    continue;
                }
                if (minutes > MaxRepositoryIndexIntervalMinutes)
                    warn?.Invoke($"WARNING: {Name} entry {position} is above the maximum; using {MaxRepositoryIndexIntervalMinutes} minutes.");
                if (minutes > 0)
                    intervals[key] = TimeSpan.FromMinutes(Math.Min(minutes, MaxRepositoryIndexIntervalMinutes));
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
        {
            warn?.Invoke($"WARNING: {Name} is ignored: it must be a JSON object mapping repository URLs to minutes.");
        }
        return intervals;
    }

    internal static int ParseExpeditedStreakLimit(string? value)
    {
        if (value is null)
            return WriteGate.DefaultExpeditedStreakLimit;
        if (!int.TryParse(value.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var limit) || limit is < 1 or > 1000)
            throw new InvalidOperationException(
                $"Environment variable {EnvPrefix}EXPEDITED_STREAK_LIMIT has an invalid value '{value}'. " +
                "Use a whole number from 1 through 1000.");
        return limit;
    }

    /// <summary>
    /// Parses <c>SEXTANT_SERVICE_PACKAGE_SOURCE_CREDENTIALS</c>. A malformed value THROWS, naming the entry by
    /// position only (fail closed); no value is ever echoed.
    /// </summary>
    internal static IReadOnlyList<PackageSourceCredential> ParsePackageSourceCredentials(string? value)
    {
        try
        {
            return PackageSourceCredential.ParseList(value);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException(
                $"Environment variable {EnvPrefix}PACKAGE_SOURCE_CREDENTIALS is invalid: {ex.Message} Refusing to start (fail closed).", ex);
        }
    }

    /// <summary>
    /// Parses <c>SEXTANT_SERVICE_DELEGATE_TOKENS</c> (<c>tok1;tok2</c>; unset → none). A set variable that lists no
    /// token THROWS (fail closed). The tokens are never echoed.
    /// </summary>
    internal static IReadOnlyList<string> ParseDelegateTokens(string? value)
    {
        if (value is null)
            return [];
        var tokens = value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
            throw new InvalidOperationException(
                $"Environment variable {EnvPrefix}DELEGATE_TOKENS is set but lists no tokens. Refusing to start (fail closed).");
        return tokens.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Parses the <c>SEXTANT_SERVICE_CALLER_*</c> variables into <see cref="CallerAssertionOptions"/>. A malformed key
    /// entry, identity provider or application THROWS, naming the entry by position only (fail closed); consistency
    /// (for example the audience a key ring requires) is checked by <see cref="ValidateCallerIdentity"/>.
    /// </summary>
    internal static CallerAssertionOptions ParseCallerAssertion(
        string? keys, string? audience, string? issuers, string? header, string? idps, string? apps)
    {
        CallerKeyRing ring;
        try
        {
            ring = keys is null ? CallerKeyRing.Empty : CallerKeyRing.Parse(keys);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException(
                $"Environment variable {EnvPrefix}CALLER_KEYS is invalid: {ex.Message} Refusing to start (fail closed).", ex);
        }

        var defaults = CallerAssertionOptions.Disabled;
        return new CallerAssertionOptions
        {
            Keys = ring,
            Audience = audience?.Trim(),
            Issuers = issuers is null ? defaults.Issuers : ParseCallerList(issuers, "CALLER_ISSUERS", _ => true, "a non-blank issuer"),
            Header = header?.Trim() ?? CallerAssertionOptions.DefaultHeader,
            Idps = idps is null ? defaults.Idps : ParseCallerList(idps, "CALLER_IDPS", CallerAssertionOptions.IsValidIdp, "[a-z0-9-]{1,32}"),
            Apps = apps is null ? defaults.Apps : ParseCallerList(apps, "CALLER_APPS", CallerAssertionOptions.IsValidApp, "[A-Za-z0-9._-]{1,64}")
        };
    }

    private static HashSet<string> ParseCallerList(string value, string name, Func<string, bool> isValid, string shape)
    {
        var entries = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length == 0)
            throw new InvalidOperationException(
                $"Environment variable {EnvPrefix}{name} is set but has no entries. Refusing to start (fail closed).");
        for (var i = 0; i < entries.Length; i++)
        {
            if (!isValid(entries[i]))
                throw new InvalidOperationException(
                    $"Environment variable {EnvPrefix}{name} entry #{i + 1} is malformed (expected {shape}). " +
                    "Refusing to start (fail closed).");
        }
        return entries.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Builds the maintenance policy (issue #299) from its environment values. An unset, unparseable or out-of-range
    /// number keeps its default (the interval and the idle days accept <c>0</c>, which disables them); the interval is
    /// clamped to <see cref="MaintenancePolicy.MaxIntervalMinutes"/>, the idle days to
    /// <see cref="MaintenancePolicy.MaxBranchIdleRetireDays"/> and the per-pass cap to
    /// <see cref="MaintenancePolicy.MaxBranchIdleRetireMaxPerPass"/>.
    /// </summary>
    internal static MaintenancePolicy ParseMaintenance(
        string? intervalMinutes, string? idleDays, string? maxPerPass, bool? scheduledRetention, string? retentionHourUtc,
        string? retentionPassSeconds = null, string? repositoryReclaimDays = null, string? repositoryReclaimMaxPerPass = null,
        string? retentionBurstSeconds = null, string? retentionContinueMinutes = null, string? tickDeadlineSeconds = null,
        string? upstreamCheckMinutes = null, string? upstreamCheckMaxRepositories = null,
        string? upstreamHealMax = null, string? idlePassSeconds = null,
        string? interleaveSeconds = null) => new()
        {
            RetentionInterleaveSeconds = int.TryParse(interleaveSeconds, out var slice) && slice >= 0
                ? Math.Min(slice, MaintenancePolicy.MaxRetentionBurstSeconds) : MaintenancePolicy.DefaultRetentionInterleaveSeconds,
            BranchIdlePassSeconds = int.TryParse(idlePassSeconds, out var idlePass) && idlePass > 0
                ? Math.Min(idlePass, MaintenancePolicy.MaxBranchIdlePassSeconds) : MaintenancePolicy.DefaultBranchIdlePassSeconds,
            Interval = TimeSpan.FromMinutes(int.TryParse(intervalMinutes, out var minutes) && minutes >= 0
                ? Math.Min(minutes, MaintenancePolicy.MaxIntervalMinutes) : MaintenancePolicy.DefaultIntervalMinutes),
            BranchIdleRetireDays = int.TryParse(idleDays, out var days) && days >= 0
                ? Math.Min(days, MaintenancePolicy.MaxBranchIdleRetireDays) : MaintenancePolicy.DefaultBranchIdleRetireDays,
            BranchIdleRetireMaxPerPass = int.TryParse(maxPerPass, out var cap) && cap > 0
                ? Math.Min(cap, MaintenancePolicy.MaxBranchIdleRetireMaxPerPass) : MaintenancePolicy.DefaultBranchIdleRetireMaxPerPass,
            ScheduledRetention = scheduledRetention ?? true,
            RetentionHourUtc = int.TryParse(retentionHourUtc, out var hour) && hour is >= 0 and <= 23
                ? hour : MaintenancePolicy.DefaultRetentionHourUtc,
            RetentionPassSeconds = int.TryParse(retentionPassSeconds, out var pass) && pass > 0
                ? Math.Min(pass, MaintenancePolicy.MaxRetentionPassSeconds) : MaintenancePolicy.DefaultRetentionPassSeconds,
            RepositoryReclaimDays = int.TryParse(repositoryReclaimDays, out var reclaimDays) && reclaimDays >= 0
                ? Math.Min(reclaimDays, MaintenancePolicy.MaxRepositoryReclaimDays) : MaintenancePolicy.DefaultRepositoryReclaimDays,
            RepositoryReclaimMaxPerPass = int.TryParse(repositoryReclaimMaxPerPass, out var reclaimCap) && reclaimCap > 0
                ? Math.Min(reclaimCap, MaintenancePolicy.MaxRepositoryReclaimMaxPerPass) : MaintenancePolicy.DefaultRepositoryReclaimMaxPerPass,
            RetentionBurstSeconds = int.TryParse(retentionBurstSeconds, out var burst) && burst >= 0
                ? Math.Min(burst, MaintenancePolicy.MaxRetentionBurstSeconds) : MaintenancePolicy.DefaultRetentionBurstSeconds,
            RetentionContinueMinutes = int.TryParse(retentionContinueMinutes, out var cont) && cont >= 0
                ? Math.Min(cont, MaintenancePolicy.MaxRetentionContinueMinutes) : MaintenancePolicy.DefaultRetentionContinueMinutes,
            TickDeadlineSeconds = int.TryParse(tickDeadlineSeconds, out var deadline) && deadline > 0
                ? Math.Min(deadline, MaintenancePolicy.MaxTickDeadlineSeconds) : MaintenancePolicy.DefaultTickDeadlineSeconds,
            BranchUpstreamCheckMinutes = int.TryParse(upstreamCheckMinutes, out var upstreamMinutes) && upstreamMinutes >= 0
                ? Math.Min(upstreamMinutes, MaintenancePolicy.MaxBranchUpstreamCheckMinutes) : MaintenancePolicy.DefaultBranchUpstreamCheckMinutes,
            BranchUpstreamCheckMaxRepositoriesPerTick = int.TryParse(upstreamCheckMaxRepositories, out var upstreamCap) && upstreamCap > 0
                ? Math.Min(upstreamCap, MaintenancePolicy.MaxBranchUpstreamCheckMaxRepositoriesPerTick)
                : MaintenancePolicy.DefaultBranchUpstreamCheckMaxRepositoriesPerTick,
            BranchUpstreamHealMaxPerTick = int.TryParse(upstreamHealMax, out var healCap) && healCap >= 0
                ? Math.Min(healCap, MaintenancePolicy.MaxBranchUpstreamHealMaxPerTick)
                : MaintenancePolicy.DefaultBranchUpstreamHealMaxPerTick
        };

    internal static RetentionPolicy WithUnitMaxForTesting(RetentionPolicy policy) =>
        WithUnitMax(policy, EnvInt("RETENTION_UNIT_MAX_SECONDS"));

    private static RetentionPolicy WithUnitMax(RetentionPolicy policy, int? seconds)
    {
        var normalized = policy.Normalized();
        if (seconds is > 0) normalized.UnitMaxSeconds = Math.Min(seconds.Value, RetentionPolicy.MaxUnitMaxSeconds);
        return normalized;
    }

    private static string? Env(string name) =>
        Environment.GetEnvironmentVariable(EnvPrefix + name) is { Length: > 0 } v ? v : null;

    private static string? SecretEnv(string name) => SecretEnvironmentVariable.Read(EnvPrefix + name);

    private static int? EnvInt(string name) =>
        int.TryParse(Env(name), out var v) ? v : null;

    /// <summary>
    /// Parses the checkout-provisioning mode. Unset → the safe <see cref="ServiceCheckoutMode.Locate"/>
    /// default (no outbound git). Any nonempty value other than <c>locate</c>/<c>clone</c> THROWS rather
    /// than silently falling back — an operator who typo'd the mode that governs outbound network access
    /// must fail startup loudly, never quietly run in the wrong mode (fail closed, matching the boolean and
    /// host-token conventions).
    /// </summary>
    private static ServiceCheckoutMode ParseCheckoutMode(string? value)
    {
        if (value is null)
            return ServiceCheckoutMode.Locate;
        return value.Trim().ToLowerInvariant() switch
        {
            "locate" => ServiceCheckoutMode.Locate,
            "clone" => ServiceCheckoutMode.Clone,
            _ => throw new InvalidOperationException(
                $"Environment variable {EnvPrefix}CHECKOUT_MODE has an invalid value '{value}'. Use 'locate' " +
                "(default; index only an already-provisioned checkout) or 'clone' (provision the checkout by " +
                "cloning the requested commit). Refusing to start with an ambiguous checkout mode (fail closed).")
        };
    }

    private static long? EnvLong(string name) =>
        long.TryParse(Env(name), out var v) ? v : null;

    /// <summary>
    /// Parses <c>SEXTANT_SERVICE_SUBMODULE_HOSTS</c>: a comma-separated list of extra https hosts
    /// (<c>host</c> or <c>host:port</c>) whose submodules clone mode may fetch anonymously. Unset → none.
    /// Any malformed entry (a scheme, a path, userinfo, whitespace inside, an invalid DNS name or port)
    /// THROWS rather than being skipped — the list widens outbound fetches, so a typo must fail startup
    /// loudly (fail closed, matching the checkout-mode convention). Entries are normalized (lower-cased,
    /// default port 443 dropped) and de-duplicated.
    /// </summary>
    internal static IReadOnlyList<string> ParseSubmoduleHosts(string? value)
    {
        if (value is null)
            return [];
        var hosts = new List<string>();
        foreach (var raw in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalized = SubmoduleUrlPolicy.NormalizeAuthority(raw);
            if (normalized is null)
                throw new InvalidOperationException(
                    $"Environment variable {EnvPrefix}SUBMODULE_HOSTS has an invalid entry '{raw}'. Provide " +
                    "comma-separated https host names with an optional port (e.g. 'gitlab.example.com' or " +
                    "'git.example.com:8443') — no scheme, path or credentials. Refusing to start with an " +
                    "ambiguous submodule host allowlist (fail closed).");
            if (!hosts.Contains(normalized, StringComparer.Ordinal))
                hosts.Add(normalized);
        }
        return hosts;
    }

    /// <summary>
    /// Parses <c>SEXTANT_SERVICE_REPOSITORY_HOSTS</c> (comma-separated DNS host names or <c>*</c>; unset →
    /// <c>github.com</c>) and <c>SEXTANT_SERVICE_REPOSITORY_OWNERS</c> (comma-separated <c>host/owner</c> or
    /// <c>host/*</c>; unset → any owner) into the ensure-intake <see cref="Service.RepositoryUrlPolicy"/>.
    /// A malformed entry, an owner entry on a host that is not allow-listed, or a set variable with no
    /// entries THROWS: these lists gate outbound fetches, so a typo must fail startup loudly (fail closed).
    /// </summary>
    internal static RepositoryUrlPolicy ParseRepositoryUrlPolicy(string? hosts, string? owners)
    {
        if (hosts is null && owners is null)
            return RepositoryUrlPolicy.Default;
        string[] hostEntries = hosts is null ? [RepositoryUrlPolicy.DefaultHost] : SplitEntries(hosts, "REPOSITORY_HOSTS");
        var ownerEntries = owners is null ? null : SplitEntries(owners, "REPOSITORY_OWNERS");
        try
        {
            return new RepositoryUrlPolicy(hostEntries, ownerEntries);
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException(
                $"Environment variables {EnvPrefix}REPOSITORY_HOSTS/{EnvPrefix}REPOSITORY_OWNERS are invalid: " +
                $"{ex.Message} Refusing to start with an ambiguous repository URL policy (fail closed).", ex);
        }
    }

    private static string[] SplitEntries(string value, string name)
    {
        var entries = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length == 0)
            throw new InvalidOperationException(
                $"Environment variable {EnvPrefix}{name} is set but has no entries. Refusing to start with an " +
                "ambiguous repository URL policy (fail closed).");
        return entries;
    }

    /// <summary>
    /// Parses and validates a network host token (a bind address). Returns null when unset (the caller's
    /// loopback default then applies) and THROWS on a blank or syntactically malformed value rather than
    /// binding to an empty/ambiguous interface — a bad host token is a config error, not a silent no-op
    /// (fail closed, matching the boolean-toggle convention). Validation uses <see cref="Uri.CheckHostName"/>
    /// so garbage (e.g. an unclosed <c>[::1</c> or a value with whitespace) is rejected instead of being
    /// handed to Kestrel, which would silently WIDEN such a token to a bind on ALL interfaces. A recognized
    /// value (<c>localhost</c>, an IPv4/IPv6 literal — bracketed or not, or a hostname) is returned trimmed.
    /// </summary>
    private static string? EnvHost(string name)
    {
        var v = Env(name);
        if (v is null)
            return null;
        var trimmed = v.Trim();
        if (trimmed.Length == 0 || Uri.CheckHostName(trimmed) == UriHostNameType.Unknown)
            throw new InvalidOperationException(
                $"Environment variable {EnvPrefix + name} has an invalid host value '{v}'. Provide a host " +
                "token such as 'localhost', '127.0.0.1', '0.0.0.0', a specific IP, or a hostname. Refusing " +
                "to start with a malformed bind address that Kestrel would widen to all interfaces (fail closed).");
        return trimmed;
    }

    /// <summary>
    /// Parses a boolean env var, recognizing common true/false spellings case-insensitively. Returns null
    /// when unset (the caller's secure default then applies) and THROWS on any other nonempty value rather
    /// than silently returning false — a typo in a security-relevant toggle (e.g. SANDBOX_ENABLED=tru) must
    /// fail startup loudly, never quietly disable the control (fail closed; hardening review finding).
    /// </summary>
    private static bool? EnvBool(string name)
    {
        var v = Env(name);
        if (v is null)
            return null;
        return v.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => throw new InvalidOperationException(
                $"Environment variable {EnvPrefix + name} has an invalid boolean value '{v}'. Use one of " +
                "1/0, true/false, yes/no, on/off. Refusing to start with an ambiguous security-relevant " +
                "setting (fail closed).")
        };
    }
}

/// <summary>
/// How the service obtains the on-disk checkout an ensure request indexes.
/// </summary>
public enum ServiceCheckoutMode
{
    /// <summary>Only LOCATE an already-provisioned checkout on the persistent volume (default; no outbound git).</summary>
    Locate,

    /// <summary>On a locate miss, clone the repository at the requested commit into the checkout volume, then index it.</summary>
    Clone
}

/// <summary>
/// The four on-disk roots the service manages, with the hard invariant that the WORKER SCRATCH root is
/// SEPARATE from the persistent checkout/artifact/cache volumes (acceptance criterion: worker scratch
/// cleanup can never delete a published snapshot). <see cref="ServicePaths"/> enforces the separation.
/// </summary>
public sealed record ServiceVolumes
{
    /// <summary>Persistent repository checkouts (base-branch working trees the service indexes).</summary>
    public required string CheckoutRoot { get; init; }

    /// <summary>Persistent published artifacts (immutable snapshot outputs).</summary>
    public required string ArtifactRoot { get; init; }

    /// <summary>Persistent bounded local caches (federation pages, resolved metadata).</summary>
    public required string CacheRoot { get; init; }

    /// <summary>Ephemeral per-job worker scratch — SEPARATE from the persistent volumes and freely deletable.</summary>
    public required string ScratchRoot { get; init; }

    public static ServiceVolumes Rooted(
        string dataRoot,
        string? checkoutRoot = null,
        string? artifactRoot = null,
        string? cacheRoot = null,
        string? scratchRoot = null) => new()
        {
            CheckoutRoot = checkoutRoot ?? Path.Combine(dataRoot, "checkouts"),
            ArtifactRoot = artifactRoot ?? Path.Combine(dataRoot, "artifacts"),
            CacheRoot = cacheRoot ?? Path.Combine(dataRoot, "cache"),
            ScratchRoot = scratchRoot ?? Path.Combine(dataRoot, "scratch")
        };
}

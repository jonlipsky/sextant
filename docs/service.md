# The standalone Sextant index service (Phase 13)

The **Sextant index service** is a persistent, independently deployable **data plane** that hosts
committed-branch snapshots so a client only has to index its local diff, deduplicates shared submodules
once for everyone, and answers low-latency semantic queries over authenticated HTTP MCP. It is the server
the distributed-indexing initiative was built toward.

It lives in two projects that depend on the core libraries — **never the reverse**:

- **`Sextant.Service`** — the data-plane library: the `SnapshotService` control core, service contracts,
  on-disk volume management, caller identity, repository grants, and the service-only MCP tool
  `list_repositories`. It references `Sextant.Core`, `Sextant.Store`, `Sextant.Indexer`
  and `Sextant.Mcp`.
- **`Sextant.Service.Host`** — the ASP.NET Core composition root: the HTTP surface, auth middleware, and
  MCP transport. It references only `Sextant.Service` (and reaches `Sextant.Mcp` through it). The CLI's
  `sextant service` command references the host.

> **Core stays ProcessStack-agnostic.** `Sextant.Core`, `.Store`, `.Indexer`, `.Daemon`, and `.Mcp` never
> reference the service or ProcessStack, and the service itself uses only generic concepts (a delegate
> token, a signed caller assertion, a tenant, a grant). `ArchitectureBoundaryTests` asserts the dependency
> direction.

> **ProcessStack is a client, through an app.** The ProcessStack integration is the `sextant` ProcessStack
> app, which has moved to a separate private repository. Its chat and GitHub triggers drive the control
> plane, and its MCP surface `/v1/{tenant}/mcp/sextant` forwards the service's query tools with each
> caller's signed identity. The older ProcessStack-embedded `_sextant` gateway is being retired (removed
> from the platform once the app has replaced it).
> See [Production deployment checklist](#production-deployment-checklist-gateways)
> before exposing the service to more than one user.

> **The service is additive, never required.** The local stdio MCP path and standalone local indexing
> remain fully functional with **zero** service dependency (acceptance criterion 6).

## Running it

```bash
# Single-node development on loopback. DB + volumes default under the repo's .sextant/service.
# The service refuses to start without a control token (SX-6d), so set one. Read it from an owner-only
# file (see "Generating and installing secrets" below), never type it inline where shell history keeps it...
SEXTANT_SERVICE_CONTROL_TOKEN="$(cat <secrets-dir>/control-token)" sextant service
# ...or, for a loopback-only dev service, opt out explicitly. INSECURE: /control/* is open, and a loud warning is logged.
SEXTANT_SERVICE_INSECURE_OPEN_CONTROL_PLANE=true sextant service

# Scaled deployment: point volumes at durable storage and require tokens, again read from owner-only
# files. A production service loads them from its owner-only env file instead (see the production
# deployment checklist).
SEXTANT_SERVICE_DB_PATH=/data/sextant/catalog.db \
SEXTANT_SERVICE_DATA_ROOT=/data/sextant/volumes \
SEXTANT_SERVICE_CONTROL_TOKEN="$(cat <secrets-dir>/control-token)" \
SEXTANT_SERVICE_QUERY_TOKEN="$(cat <secrets-dir>/query-token)" \
sextant service
```

The `sextant service` CLI command is additive; every other CLI command (`index`, `query`, `serve` for the
local stdio MCP, `retention`, …) is unchanged and needs no service.

## Configuration (`ServiceOptions`)

All settings bind from `SEXTANT_SERVICE_*` environment variables, falling back to the repo `sextant.json`
for the database path and to `<db-dir>/service` for the volume root, so `sextant service` needs nothing but a
control token (or the explicit dev opt-out below) to start.

| Env var | Purpose | Default |
| --- | --- | --- |
| `SEXTANT_SERVICE_DB_PATH` | Durable catalog + semantic store (the Phase-9 snapshot catalog) | repo `sextant.json` `db_path` |
| `SEXTANT_SERVICE_DATA_ROOT` | Root for the persistent volumes | `<db-dir>/service` |
| `SEXTANT_SERVICE_CHECKOUT_ROOT` | Persistent base-branch checkouts | `<data-root>/checkouts` |
| `SEXTANT_SERVICE_ARTIFACT_ROOT` | Persistent published artifacts | `<data-root>/artifacts` |
| `SEXTANT_SERVICE_CACHE_ROOT` | Rebuildable local caches: federation pages, the per-repository NuGet package folders (`nuget-packages/`) and git object stores (`git-objects/`) of [issue #272](#package-and-git-caches-between-jobs-issue-272) | `<data-root>/cache` |
| `SEXTANT_SERVICE_SCRATCH_ROOT` | **Ephemeral** per-job worker scratch | `<data-root>/scratch` |
| `SEXTANT_SERVICE_CHECKOUT_MODE` | How a checkout is obtained: `locate` (index only an already-provisioned checkout) or `clone` (provision it by cloning the requested commit) | `locate` |
| `SEXTANT_SERVICE_CHECKOUT_TOKEN` | Access token for cloning a **private** `https` repo in `clone` mode (sent transiently as an env-scoped `Authorization` header to the repository's own host and same-host submodules only; public repos need none) | none |
| `SEXTANT_SERVICE_SUBMODULE_HOSTS` | In `clone` mode, comma-separated `host[:port]` list of **additional** hosts submodules may be fetched from — **anonymously** (the token is never sent to them). Invalid entries fail startup | none (same host only) |
| `SEXTANT_SERVICE_REPOSITORY_HOSTS` | Comma-separated DNS host names a `POST /control/ensure` repository URL may name (see [Repository URL policy](#repository-url-policy-svc-5)). `*` admits any host that passes the URL shape rules and logs a startup warning. A malformed entry **fails startup** | `github.com` |
| `SEXTANT_SERVICE_REPOSITORY_OWNERS` | Comma-separated `host/owner` (or `host/*`) allow-list for ensure and grant repository URLs; each host must also be allowed by `REPOSITORY_HOSTS`. A malformed entry **fails startup**. Optional for a single-user service, but **required in production whenever a tenant has members besides its owner** (see [Production deployment checklist](#production-deployment-checklist-gateways)) | none (any owner) |
| `SEXTANT_SERVICE_MAX_PROVISIONING_ATTEMPTS` | In `clone` mode, how many times a **transient** clone/provisioning failure is retried across re-ensures before the job settles to terminal `failed` (clamped to 1–100; deterministic failures are never retried). Also bounds the requeue of a checkout whose neutralized `global.json` SDK pin could not be restored (`sdk_pin_restore_failed`, #113), in any checkout mode | `5` |
| `SEXTANT_SERVICE_CONTROL_TOKEN` | Bearer token for `/control/*`. **Required:** the service refuses to start without it (SX-6d, #198). A whitespace-only value also fails startup | none (startup fails) |
| `SEXTANT_SERVICE_INSECURE_OPEN_CONTROL_PLANE` | **INSECURE, dev only.** Lets the service start with no control token, leaving the whole control plane (`/control/*`: ensure, retire, retention, backup, grants, audit) open to anyone who can reach the control port. The service prints and logs a loud `WARNING: INSECURE` line at startup while it is in effect. Ignored when a control token is set. A malformed value **fails startup** | `false` |
| `SEXTANT_SERVICE_QUERY_TOKEN` | Bearer token for `/mcp` + `/query/*` | none (anonymous read) |
| `SEXTANT_SERVICE_CONTRIBUTE_TOKEN` | Least-privilege token for `/control/contribute` only (issue #71); the control token remains a superset that also authorizes it | none (falls back to control token) |
| `SEXTANT_SERVICE_READ_POLICY` | Enforced query-plane read-authorization policy (Phase 17) | disabled (open read) |
| `SEXTANT_SERVICE_REQUIRE_REPOSITORY_SELECTION` | Require every `/mcp` read to name its repository, in the `repository` tool argument or the `X-Sextant-Repository` header; a read without one fails with `repository_required` (see [Repository selection](#repository-selection-on-mcp)). A malformed value fails startup | `false` (a read that names no repository reads the unselected default) |
| `SEXTANT_SERVICE_DELEGATE_TOKENS` | `;`-separated query-plane bearer tokens whose reads are decided per verified caller assertion (see [Caller assertions](#caller-assertions-svc-3)). Requires `CALLER_KEYS`; a token equal to the query, control, contribute or a read-policy token **fails startup** | none |
| `SEXTANT_SERVICE_CALLER_KEYS` | `;`-separated `kid=base64url-key@tenantId` HMAC keys that sign caller assertions. A key shorter than 32 bytes, a duplicate `kid`, or a malformed entry **fails startup** | none (caller assertions off) |
| `SEXTANT_SERVICE_CALLER_AUDIENCE` | The `aud` a caller assertion must carry. Required when `CALLER_KEYS` is set | none |
| `SEXTANT_SERVICE_CALLER_ISSUERS` | Optional comma-separated `iss` allow-list | none (any issuer) |
| `SEXTANT_SERVICE_CALLER_HEADER` | The request header that carries the caller assertion | `X-ProcessStack-Caller` |
| `SEXTANT_SERVICE_CALLER_IDPS` | Comma-separated identity providers whose users may act as `act=user` callers (`[a-z0-9-]{1,32}` each) | `processstack` |
| `SEXTANT_SERVICE_CALLER_APPS` | Optional comma-separated allow-list on the signed `app` claim (exact, case-sensitive match). ProcessStack fills `app` with the calling application's **id** (a ULID such as `01M389V5MBGQKSF18HC2EGC3FY`; see [Production deployment checklist](#production-deployment-checklist-gateways) for how to find it), not its slug or name, so list ids here. A slug makes every assertion-bearing call fail with `caller_not_allowed`, while health, discovery and connection tests still succeed | none (any app) |
| `SEXTANT_SERVICE_MAX_GRANTS_PER_PRINCIPAL` | Most repository grants one user caller may hold in a tenant (see [Repository grants](#repository-grants-and-visibility-svc-4)); creating one more is `409 grant_limit`. The tenant-wide `'*'` grants are not counted. A missing or non-positive value uses the default | `200` |
| `SEXTANT_SERVICE_MAX_GRANTS_PER_TENANT` | Most repository grant rows a tenant may hold, tenant-wide grants included; creating one more is `409 grant_limit` | `5000` |
| `SEXTANT_SERVICE_TENANT_GRANT_LEASE_HOURS` | Lease of a tenant-wide `'*'` grant, in whole hours: it authorizes reads only while its last `PUT /control/grants/tenant` (the app's reconcile re-PUTs it) is within this window (see [Repository grants](#repository-grants-and-visibility-svc-4)). `0` = never lapses; an invalid value **fails startup**. Keep it longer than the reconcile interval | `0` (disabled) |
| `SEXTANT_SERVICE_MAX_RESPONSE_CHARS` | Character budget of one `/mcp` tool result, measured on the text the caller receives. A paged tool cuts its page at the last row that fits and returns `meta.next_cursor` with `meta.page_truncated_by: "size"`; an unpaged one keeps the leading rows and says to narrow the query (see [mcp-tools.md](mcp-tools.md#response-size-budget)). At least `1000`; a missing or non-positive value uses the default. | `20000` |
| `SEXTANT_SERVICE_READ_CONCURRENCY` | Reserved concurrent `/mcp` read slots. Indexing never acquires these slots; `0` selects `max(4, cores / 2)` | `0` (automatic) |
| `SEXTANT_SERVICE_READ_ADMISSION_TIMEOUT_SECONDS` | Maximum wait for a read slot or SQLite reader connection. Expiry returns retryable `index_busy`; clamped to 1–120 seconds | `5` |
| `SEXTANT_SERVICE_BIND_ADDRESS` | Network interface the HTTP surface binds to | `localhost` |
| `SEXTANT_SERVICE_CONTROL_PORT` | HTTP port | `3011` |
| `SEXTANT_SERVICE_QUERY_PORT` | Optional dedicated query port (shares the control port when unset) | none (shared) |
| `SEXTANT_SERVICE_LEASE_TTL_SECONDS` | Single-writer lease TTL | `30` |
| `SEXTANT_SERVICE_CONTROL_WRITE_WAIT_SECONDS` | How long a `POST /control/ensure?wait=false` or `POST /control/branches/retire` waits before answering without the single writer (issue #158; see [Queued control writes](#queued-control-writes-issue-158)). For ensure, this includes durable queued-admission recording: if SQLite stays locked, it answers `503` instead of an unrecorded `202`. Keep it well under the client's timeout. A value above `25` is clamped to `25`; a missing, non-numeric or non-positive value uses the default | `5` |
| `SEXTANT_SERVICE_GRANT_WRITE_BUSY_TIMEOUT_SECONDS` | How long a grant write (`PUT`/`DELETE /control/grants/*`) waits for the catalog's SQLite write lock before answering `503 {"status":"unavailable"}` with `Retry-After: 5` (issue #342). Keep it well under the client's timeout. The wait is rounded up to whole seconds (the connection's command timeout). Whole seconds, `1`-`3600`; anything else fails startup | `10` |
| `SEXTANT_SERVICE_VACUUM_TARGET_HOLD_MS` | Target write-lock hold of one incremental-vacuum step; the page count adapts toward it (#344). Milliseconds, `10`-`60000` | `1000` |
| `SEXTANT_SERVICE_INDEX_BATCH_MAX_HOLD_MS` | Backstop for long write-only stretches: an index write-session batch commits at its next row once it has held the lock this long (besides the row threshold), then re-begins (#344). The batches themselves are released before every compile, extraction and channel wait, so this only bounds a single stretch of writes. Milliseconds, `0` disables, else `100`-`600000`. The service turns it on; the library default (local CLI/daemon) is off | `2000` |
| `SEXTANT_SERVICE_INDEX_YIELD_TO_WAITERS_MS` | When the index write session opens a transaction after an earlier commit and other in-process writers that wait for the lock (grant write, lease renewal, service raw write transactions) are queued, it holds off its `BEGIN IMMEDIATE` until none is left waiting, at most this long (#344). Retention is not a concurrent waiter: it runs under the write gate while no index runs. Milliseconds, `0` disables, else `10`-`60000`. The service turns it on; the library default (local CLI/daemon) is off | `500` |
| `SEXTANT_SERVICE_WRITE_LOCK_WARN_SECONDS` | A catalog write-lock hold, or a wait to acquire it, longer than this logs `warn: Write lock held for X s by '<owner>' (<detail>)` / `warn: '<owner>' waited X s to acquire the write lock` and counts in `write_lock` of `/control/metrics` (issue #342). Owners: `index-write-session` (one hold per batch, detail = repository/branch/commit), `grant-write`, `retention-batch`, `incremental-vacuum`, `writer-lease`, `snapshot-service:<operation>`, `wal-checkpoint`. Whole seconds, `1`-`3600` | `5` |
| `SEXTANT_SERVICE_MAINTENANCE_INTERVAL_MINUTES` | How often the service-owned maintenance loop ticks (issue #299; see [Maintenance loop](#maintenance-loop-idle-branch-retirement--scheduled-retention-issue-299)). `0` turns the loop off: no idle-branch retirement, no retired-head pruning and no scheduled retention. Clamped to `10080` (7 days); a non-numeric or negative value uses the default | `60` |
| `SEXTANT_SERVICE_FRESHNESS_CHECK_MINUTES` | How often the service reads the remote head of each tracked default branch (clone mode only) for `sextant_default_branch_lag_seconds`, the time since the indexed commit was first observed not to be the remote head (issue #355; see the [index freshness runbook](runbooks.md#runbook-index-freshness-lag)). `0` turns the observer off (no lag series). Clamped to `1440` | `5` |
| `SEXTANT_SERVICE_BRANCH_IDLE_RETIRE_DAYS` | Retire a NON-DEFAULT branch pointer that has not moved for more than this many days (issue #299). `0` disables the rule. Clamped to `3650`; a non-numeric or negative value uses the default | `7` |
| `SEXTANT_SERVICE_BRANCH_IDLE_RETIRE_MAX_PER_PASS` | The most idle branch pointers one tick retires (least recently moved first; the rest wait for the next tick). Clamped to `1000`; a non-numeric or non-positive value uses the default | `20` |
| `SEXTANT_SERVICE_BRANCH_UPSTREAM_CHECK_MINUTES` | Minimum minutes between upstream (`git ls-remote --heads`) checks of one repository; a non-default branch pointer absent upstream on two consecutive listings is retired (issue #338). `0` disables. Clamped to `10080`; a non-numeric or negative value uses the default | `60` |
| `SEXTANT_SERVICE_BRANCH_UPSTREAM_CHECK_MAX_REPOSITORIES_PER_TICK` | The most repositories one tick lists (least recently checked first). Clamped to `1000`; a non-numeric or non-positive value uses the default | `10` |
| `SEXTANT_SERVICE_BRANCH_UPSTREAM_HEAL_MAX_PER_TICK` | The most stale branch pointers (behind the remote head, confirmed on two listings) one tick starts an advance for. `0` turns the heal off; clamped to `1000`; a non-numeric value uses the default | `10` |
| `SEXTANT_SERVICE_REPOSITORY_RECLAIM_DAYS` | Reclaim the checkout, git object store and NuGet package folder of a repository with no branch pointer, no pending work and no activity for more than this many days (issue #291). `0` disables the rule. Clamped to `3650`; a non-numeric or negative value uses the default | `14` |
| `SEXTANT_SERVICE_REPOSITORY_RECLAIM_MAX_PER_PASS` | The most inactive repositories one tick reclaims (least active first). Clamped to `1000`; a non-numeric or non-positive value uses the default | `5` |
| `SEXTANT_SERVICE_RETENTION_SCHEDULE` | Run the bounded retention pass once a day from the maintenance loop (issue #299). A malformed boolean **fails startup** | `true` |
| `SEXTANT_SERVICE_RETENTION_SCHEDULE_HOUR_UTC` | The UTC hour (`0`–`23`) from which the day's scheduled retention runs: the first tick at or after it runs the pass, once per UTC day. Any other value uses the default | `3` |
| `SEXTANT_SERVICE_RETENTION_UNIT_MAX_SECONDS` | Additional cap on a project chunk. The two-second writer budget can interrupt it earlier and retry a smaller chunk (#504). `0` or less and invalid values use the default; larger values are capped at `600` | `60` |
| `SEXTANT_SERVICE_BRANCH_IDLE_PASS_SECONDS` | Time budget of one idle-branch retirement pass (issue #407): the pass waits for the writer at most this long, and retirements it did not apply stay queued for the next tick. Clamped to `3600`; a non-numeric or non-positive value uses the default | `120` |
| `SEXTANT_SERVICE_REFRESH_MAX_ATTEMPTS` | Maximum attempts per refresh admission. Must be a positive integer. | `10` |
| `SEXTANT_SERVICE_QUEUED_ENSURE_MAX_AGE_HOURS` | Age bound of a durable queued ensure (issue #406): a row admitted longer ago is dropped at startup replay. Clamped to `8760`; a non-numeric or non-positive value uses the default | `168` |
| `SEXTANT_SERVICE_RETENTION_INTERLEAVE_SECONDS` | Maximum seconds for retention after a default-branch production when a scheduled plan has snapshots left. Set to 0 to disable interleaving. Values above 3600 are capped, and invalid or negative values use the default. | `120` |
| `SEXTANT_SERVICE_RETENTION_PASS_SECONDS` | Work budget of the scheduled retention pass, and the ceiling for `?seconds=` on `POST /control/retention` (issue #303). The scheduled pass spends it only while it holds the writer (issue #333). Clamped to `3600`; a non-numeric or non-positive value uses the default | `600` |
| `SEXTANT_SERVICE_RETENTION_BURST_SECONDS` | How long the scheduled retention pass keeps the writer in one priority turn, running batches back to back (issue #333). A burst can add this duration plus one batch to the separate interleave slice. `0` releases after every batch. Clamped to `3600`; a non-numeric or negative value uses the default | `120` |
| `SEXTANT_SERVICE_RETENTION_CONTINUE_MINUTES` | Delay before the maintenance loop ticks again after a scheduled pass ended with work left and made progress. `0` waits for the next interval tick. Clamped to `1440` | `5` |
| `SEXTANT_SERVICE_MAINTENANCE_TICK_DEADLINE_SECONDS` | One deadline shared by every step of a maintenance tick; each step waits for the writer for what is left of it. Clamped to `86400`; a non-numeric or non-positive value uses the default | `900` |
| `SEXTANT_SERVICE_PEERS` | Comma-separated peer base URLs for federation | none |
| `SEXTANT_SERVICE_REMOTE_TIMEOUT_SECONDS` | Per-request remote-fetch timeout | `10` |
| `SEXTANT_SERVICE_CONTRIB_REQUIRE_AUTH` | Require contribution authorization (Phase 16) | `false` (dev-open) |
| `SEXTANT_SERVICE_CONTRIB_REQUIRE_GIT_VERIFY` | Require Git-content verification of uploads (Phase 16) | `false` |
| `SEXTANT_SERVICE_CONTRIB_MAX_ARTIFACT_BYTES` | Max accepted contribution artifact size (Phase 16) | policy default |
| `SEXTANT_SERVICE_SANDBOX_ENABLED` | Enforce the evaluation sandbox (Phase 17) | `true` |
| `SEXTANT_SERVICE_SANDBOX_TIME_BUDGET_SECONDS` | Wall-clock budget for one evaluation: restore, load and indexing. The worker plans its phases inside it and publishes a **partial** snapshot when the checkout does not fit; only a step that runs to the full budget is aborted (see [The time budget](#the-time-budget-publish-what-fits-abort-what-will-not-stop-issue-245)). Changing it lets a job an older budget aborted run again | `1800` (30 min) |
| `SEXTANT_SERVICE_SANDBOX_MEMORY_BUDGET_BYTES` | Watchdog memory ceiling (the service process's working set). At the ceiling the watchdog first gives unused memory back (a pause of a few seconds) and aborts the job only if the working set stays above 90% of it (issue #492). Set it below the container's memory limit, or the kernel OOM killer acts first | `8589934592` (8 GiB) |
| `SEXTANT_SERVICE_SANDBOX_ALLOW_NETWORK` | Allow network during evaluation (a best-effort posture, not a network block; it does not gate package restore, see [Package restore](#package-restore-before-the-load)) | `false` |
| `SEXTANT_SERVICE_SANDBOX_SCRUB_SECRETS` | Scrub secrets from the evaluation environment | `true` |
| `SEXTANT_SERVICE_SDK_PIN_OVERRIDE` | Temporarily neutralize a checkout `global.json` SDK pin that no installed SDK satisfies, so the checkout still indexes with an installed SDK (issue #113; see [SDK pins](#repository-globaljson-sdk-pins-issue-113)). `false` leaves such pins alone and the job fails / goes partial with a typed `sdk_resolution_failed` diagnostic. `false` is part of the snapshot identity, so flipping the toggle re-indexes a commit instead of reusing a result built under the other policy. An unparseable value **fails startup** | `true` |
| `SEXTANT_SERVICE_PACKAGE_RESTORE` | Restore the selected solutions' deduplicated project union before the load (see [Package restore](#package-restore-before-the-load)). `false` loads unrestored projects, which compile against their direct project references only, so calls into transitively referenced projects may not bind. `false` is part of the snapshot identity (`restore=off`). An unparseable value **fails startup** | `true` |
| `SEXTANT_SERVICE_RESTORE_STATIC_GRAPH` | Run each per-solution `dotnet restore` with `-p:RestoreUseStaticGraphEvaluation=true` and re-run a pass that fails as a whole once without it (see [Static-graph restore](#static-graph-restore-issue-272)). `false` = the previous arguments exactly. Not part of the snapshot identity | `true` |
| `SEXTANT_SERVICE_RESTORE_MAX_NODES` | Cap on MSBuild worker processes of every restore invocation (issue #325): passed as `-maxcpucount:N` to the per-solution `dotnet restore`, the union `dotnet msbuild` traversal and the per-project retry (`-nodeReuse:false` stays). Without a cap MSBuild starts one ~200-240 MB node per CPU, which adds GiBs during a large restore. Clamped to `64`; `0`, negative or non-numeric uses the default. Not part of the snapshot identity | `2` |
| `SEXTANT_SERVICE_PACKAGE_RESTORE_TIMEOUT_SECONDS` | Bound on one job's whole project-union restore step, clamped to 3600. Under the sandbox the step also stops at a fifth of the sandbox time budget, whichever is shorter. On expiry the restore process tree is killed and the load goes ahead with whatever was restored | `300` |
| `SEXTANT_SERVICE_PACKAGE_CACHE_MAX_MB` | Bound, in MiB, on all per-repository NuGet package folders together (see [Package and git caches between jobs](#package-and-git-caches-between-jobs-issue-272)). Over it, whole folders are evicted least recently used first. `0` disables the cache: each job restores into a cold folder in its scratch again. Anything but a non-negative whole number **fails startup** | `10240` |
| `SEXTANT_SERVICE_GIT_OBJECT_STORE` | In `clone` mode, fetch each new commit through a per-repository bare object store on the cache volume, so only objects the store lacks cross the network (see [Package and git caches between jobs](#package-and-git-caches-between-jobs-issue-272)). `false` fetches every commit from the remote afresh. An unparseable value **fails startup** | `true` |
| `SEXTANT_SERVICE_ANCESTRY_CACHE_MAX_MB` | Maximum size of one repository's persistent commit-ancestry graph in clone mode. An over-limit graph is rotated; that check returns `ancestry_unknown` and the next check rebuilds it. Must be a positive whole number of MiB; invalid values **fail startup** | `1024` |
| `SEXTANT_SERVICE_ANCESTRY_BUILD_TIMEOUT_SECONDS` | Independent deadline for background ancestry graph work, in seconds (1–3600). Invalid values **fail startup** | `900` |
| `SEXTANT_SERVICE_EXPEDITED_STREAK_LIMIT` | Maximum consecutive default-branch writer turns while a feature-branch turn waits, then one feature turn is granted. Range 1–1000; invalid values **fail startup** | `8` |
| `SEXTANT_SERVICE_REPOSITORY_QUEUE_PRIORITIES` | JSON object mapping repository URLs to integer priorities, for example `{"https://github.com/elevenworks/monorepo":10}`. Higher values go first among eligible default-branch repositories. Unlisted repositories have priority zero. | `{}` |
| `SEXTANT_SERVICE_REPOSITORY_INDEX_INTERVAL_MINUTES` | JSON object mapping repository URLs to the minimum whole minutes between two production starts of one branch, for example `{"https://github.com/elevenworks/TextEditor":90}` (issue #489; see [Minimum index interval](#minimum-index-interval-issue-489)). URLs are matched like `REPOSITORY_QUEUE_PRIORITIES`. `0` or an unlisted repository has no interval; a value above `1440` is clamped to `1440`, and the effective interval is never more than half of `QUEUED_ENSURE_MAX_AGE_HOURS`. An invalid entry, or an invalid value as a whole, is ignored with a startup warning and never stops the service | `{}` |
| `SEXTANT_SERVICE_BUILD_GENERATOR_PROJECTS` | Build a source generator that a project references as a PROJECT (`OutputItemType="Analyzer"`) from the loaded workspace and run it in the service process, so the code it generates binds (issue #352; see [Operator-visible limits](#operator-visible-limits) and the trust note in `docs/runbooks.md`). `false` builds nothing and leaves such a generator unresolved. An unparseable value **fails startup** | `true` |
| `SEXTANT_SERVICE_PACKAGE_SOURCE_CREDENTIALS` | **Secret.** Credentials for private package source hosts, `host[:port]=username:password` entries separated by `;` (the password may contain `:` but not `;`). The restore hands each one to NuGet only for an `https` request to exactly that host and port (443 when no port is given), through the service's own credential provider plugin; a repository's `nuget.config` cannot redirect it (see [Private package feeds](#private-package-feeds-issue-231)). Not part of the snapshot identity. A malformed value **fails startup** | unset |

Boolean toggles accept `1/0`, `true/false`, `yes/no`, `on/off` (case-insensitive); any other non-empty
value **fails startup** rather than silently disabling a security-relevant control (fail-closed). The
per-repository/profile `platform_routing` policy and the `retention` policy are read from the repo
`sextant.json` / `SEXTANT_*` config (see [configuration.md](configuration.md)).

`SEXTANT_SERVICE_BIND_ADDRESS` defaults to `localhost`, so out of the box the service listens on loopback
only — safe for single-node dev. A deployment reached from **other hosts or containers** (e.g. a container
on a Docker network) must set it to a routable interface such as `0.0.0.0`. Binding a routable address
widens exposure, so rely on network/firewall scoping plus the control/query tokens
(`SEXTANT_SERVICE_CONTROL_TOKEN` / `SEXTANT_SERVICE_QUERY_TOKEN`) to protect the surface. A blank or
syntactically malformed value is rejected at startup (fail-closed) rather than handed to Kestrel, which
would silently widen it to a bind on all interfaces. Note that Kestrel only pins a **specific** interface
for `localhost` or an IP literal; a non-IP **hostname** binds all interfaces, so use an IP literal (e.g.
`127.0.0.1`) when you need to restrict the service to one interface.

### Repository URL policy (SVC-5)

`POST /control/ensure` evaluates the request's `repository_remote_url` against a pure SSRF policy
(`RepositoryUrlPolicy`) **before any job row exists**, in both checkout modes. A refused URL returns
`400 {"status":"rejected","reason":"<code>"}` (the URL is never echoed), runs no worker, creates no job, and
writes one `ensure`/`denied` audit row whose `detail` is the reason code (the URL itself is never stored).
The 400 waits at most about two seconds for that row. While a running index holds the single writer, the row
is queued and lands once the writer frees up, so a refusal is never delayed behind a long index run.

| Rule | Refusal `reason` |
| --- | --- |
| The scheme is `https` (not `http`, `ssh`, `git`, scp-like `git@host:o/r`, or `file`) | `scheme_not_allowed` |
| No userinfo, query, fragment, or port other than `443`; no whitespace, control characters or `\`; at most 2048 characters | `url_component_not_allowed` |
| The host is a DNS name with at least two labels and no trailing dot. It is not an IP literal (IPv4, IPv6, or a numeric form such as `127.1`/`0x7f.1`) and not `localhost` or `*.localhost` | `host_not_allowed` |
| The host is on `SEXTANT_SERVICE_REPOSITORY_HOSTS` (default `github.com`; `*` = any host passing the shape rule) | `host_not_allowed` |
| The path is exactly `/{owner}/{repo}` with an optional `.git`. Each segment is 1–100 of `[A-Za-z0-9._-]`, does not start with `-`, and is not `.` or `..` | `path_not_allowed` |
| When `SEXTANT_SERVICE_REPOSITORY_OWNERS` is set, `host/owner` (or `host/*`) is on it. A host the list does not name admits no owner | `owner_not_allowed` |

The policy's canonical form, `https://{host}/{owner}/{repo}`, is folded with the same host-aware rule as the
catalog (so `github.com` owners match case-insensitively). It is a **policy key only**: the ensure keeps the
**submitted** URL spelling, because snapshot identity hashes it and rewriting it would re-index every
repository. The shape rules still apply under `*`, but a public DNS name can resolve to an internal address,
so prefer an explicit host list. Direct `SnapshotService` callers (the local CLI/daemon never construct one)
are not subject to the route policy.

> **Migration note.** The default admits only `github.com`. A deployment that ensures repositories on any
> other host must list them in `SEXTANT_SERVICE_REPOSITORY_HOSTS`, **including a `locate`-mode deployment**
> whose checkouts come from non-GitHub remotes. The policy applies in both modes, so without the setting
> those ensures are refused with `host_not_allowed`.

### Checkout provisioning — `locate` vs `clone`

`POST /control/ensure` indexes an on-disk checkout of the requested commit. `SEXTANT_SERVICE_CHECKOUT_MODE`
governs how that checkout is obtained:

- **`locate` (default)** — the node only **locates** a checkout that already exists on its persistent
  checkout volume (under `SEXTANT_SERVICE_CHECKOUT_ROOT`) and selects the solution(s) to index (see
  [Solution selection](#solution-selection--which-solutions-get-indexed) below). If no checkout or solution
  is present the job terminates `unsupported`. No outbound git is performed — behavior is byte-identical to a
  node with no provisioning at all. Use this when an external orchestrator provisions the checkout volume.
- **`clone`** — the node becomes **self-sufficient**: on a locate miss it clones the repository at the
  requested `commit_sha` into the checkout volume, then indexes it. The canonical checkout directory is a
  **durable cache**, so a subsequent ensure for the same repo **at the same commit** hits the locate
  fast-path with no re-clone. A cached checkout at a **different** commit is re-provisioned (the requested
  commit is fetched into a temp directory and atomically swapped in) so a snapshot is never published from
  the wrong revision. A clone lands in a temp directory under the checkout root and is published to the
  canonical directory via an atomic rename, so a partially-cloned tree is never observed as a valid
  checkout; a failed clone leaves no checkout and the job degrades cleanly (a **deterministic** failure to
  terminal `unsupported`/`failed`, a **transient** one to a bounded retry — see below) rather than indexing
  the wrong commit. Concurrent ensures for the same repository are serialized so they clone once.

#### Solution selection — which solution(s) get indexed

A monorepo commonly carries **many** solutions (MAUI/iOS/Android/Mac/Windows/Unity heads, vendored
externals). The worker chooses the set to index **explicitly and deterministically** — never the historical
"first-enumerated `.slnx`/`.sln`", which indexed one arbitrary solution and silently ignored the rest:

- **Configured (authoritative).** A `solutions` list in the checkout's **own** `sextant.json` (repo-relative
  paths) selects that exact set, **in listed order**. All configured solutions are indexed into **one**
  repository snapshot: their projects are unioned and **de-duplicated by project identity** (a project shared
  by several solution heads is indexed **once**, never per solution). A listed entry that is missing, is not
  a `.sln`/`.slnx`, or escapes the checkout is recorded **skipped-with-reason** (it is never silently
  dropped) and makes the snapshot **partial**.
- **Default (no config) — the union of every solution (issue #124).** All solutions under the checkout are
  discovered (build-output/VCS dirs excluded) and **every** one is selected. They are loaded through the
  same multi-solution union path as a configured list, into **one** snapshot, with the same per-identity
  de-duplication: a project declared by N solutions is evaluated and indexed **once per target framework**
  (identity = remote + repo-relative path + TFM). The loader opens one project at a time and the Phase-6
  extraction pipeline keeps one compilation live at a time, so memory stays bounded. The order is
  deterministic and independent of file-system enumeration order: shallowest first, then solutions with a
  Linux-loadable marker in the name (e.g. a `*-no-macos.slnx`-style root), then neutral names, then
  **platform heads last** (iOS/Android/Mac/Windows/WPF/Unity/…), then `.slnx` before `.sln`, then ordinal
  `/`-separated repo-relative path. **Platform-head solutions are included**, not ranked out: their
  loadable projects (shared libraries, and anything that evaluates on this worker) are indexed, and each
  project that cannot load here is recorded **skipped-with-reason** (`project_skipped`, per-project fault
  isolation from #90) and makes the snapshot **partial**. A partly-unloadable union never fails the
  snapshot; only a union in which **no** project loads at all fails the job, so an empty snapshot is never
  published. A checkout whose
  discovered solutions all load is **complete**. With a single discovered solution this is just that
  solution, loaded as before. With several, the union loads in **one pass** (issue #268): the worker
  generates a solution listing the union's projects in job scratch (never in the checkout), next to a copy
  of the `global.json` the selected solutions' common directory resolves, opens it once (one MSBuild
  BuildHost evaluates every project, instead of one BuildHost per project), and deletes it. A project goes
  in the one pass only when it resolves its SDK there as it would opened alone: MSBuild resolves the .NET SDK and `msbuild-sdks` from the `global.json` nearest the solution in a
  solution load, and nearest the project when it is opened on its own (#113). A project is held back, to
  be opened individually into the same workspace afterwards, when its evaluation reads `$(SolutionDir)` or a
  related property (a solution sets them, a single open does not), when it imports a file that cannot be
  resolved statically, when its own nearest `global.json` is another file that resolves another SDK, sets
  other `sdk` settings, or pins differently an `msbuild-sdks` entry it names, or when it references a
  held-back project. Nothing loads in one pass when that `global.json` uses location-dependent settings
  (such as `sdk.paths`). If the solution cannot be written, the one-pass open aborts (#90), it still pulls
  in a held-back project, or it is still running when half the time left to the load deadline has passed,
  the whole union is opened project by project as before, with the remaining time (no solution sets
  `$(SolutionDir)` on that path either: a project that imports `$(SolutionDir)…` with no fallback may be
  skipped-with-reason).
  - The per-project load this replaces evaluated a project another opened project referenced in that
    project's BuildHost, under the referencer's `global.json`, so its result depended on the open order.
    The one pass evaluates every project under its own rule, as above, and can differ from that, for a
    reference whose own `global.json` differs from its referencer's.
  - The one pass reads NuGet settings for `msbuild-sdks` from job scratch, not the checkout's
    `NuGet.config`; the package restore that runs first normally fetched them already.
  - The build files NuGet packages contribute are not read when a project is judged, so a package that
    reads `$(SolutionDir)` or names a pinned `msbuild-sdks` entry is not detected.

  Each selected solution still
    gets its own `solution → project` mapping (the `solution:` query scope): the projects that solution
    declares plus everything they reference, as the single-solution path maps. A `solution:` scope over a
    selected solution none of whose projects loaded returns nothing rather than the whole repository.
    Nothing is "discovered but
  not selected" any more. Before #124 the default
  picked **one** solution and reported the rest as `solution_not_selected`; that kept a monorepo with no
  root solution (issue #119) mostly unindexed.

Because selection is a pure function of the committed checkout tree + committed `sextant.json` (both pinned
by the commit), it is **stable across runs** for a given commit. The selection policy itself is not part of
the snapshot identity, so changing it bumps `IndexConfigurationHash.AnalyzerVersion` (`"3"` for #124): a
narrow pre-#124 snapshot of the same commit is never reused as the union snapshot. The recorded
`coverage.selection_source` is `configured`, `default_union`, or `none` (rows written before #124 may still
say `default_root`).

To narrow the scope (for example, to skip platform heads that cannot load on this worker and avoid the
`partial` verdict they cause), list the wanted solutions in `solutions`.

**Coverage reporting (partial never reported as complete, issue #119).** Before indexing, the worker computes
a durable **coverage** record for the checkout from the selection, the multi-solution load, and a pure
file-system inventory (project files on disk, excluding `obj`/`bin`/`.git`; submodules declared by
`.gitmodules`, recursing through populated ones). The snapshot is **`partial`** when any of these hold:

| Gap | Diagnostic `code` |
| --- | --- |
| a discovered solution was not selected (defensive; the no-config default selects all of them since #124) | `solution_not_selected` |
| a configured solution is missing/invalid/outside the checkout | `solution_skipped` |
| a declared project could not load on this worker (e.g. an iOS/Android/Mac/WPF head on Linux, #90) | `project_skipped` (`sdk_resolution_failed` when its `global.json` pins an SDK this worker lacks and the pin was not overridden, #113) |
| a selected solution could not be fully read, or no project loaded at all | `solution_no_projects` / `no_projects_loaded` |
| a project/TFM evaluation failed but still exposed documents (#130/#150) | `project_evaluation_degraded` (includes the first error codes and sanitized failure messages) |
| a load failure could not be attributed safely | `project_evaluation_unattributed` (includes the first error codes and sanitized failure messages) |
| a declared submodule is not populated (no `.git` at its path) | `submodule_unpopulated` |
| code in a loaded project did not bind (see [Binding health](#binding-health)) | (coverage `binding`) |
| part of the tree could not be inspected (unreadable dir, `.gitmodules` entry escaping the checkout) | `coverage_scan_incomplete` |

A project file on disk that no selected solution declares and no loaded project references
(`project_file_unreferenced`, `info`) does **not** make the snapshot partial; it is listed in
`coverage.notes` instead ("N project file(s) outside every selected solution were not indexed: …", naming up
to 10). Under the no-config default every discovered solution is indexed (#124) and every project a solution
reaches through a `ProjectReference` is loaded, so such a file is outside every build of the repository (a
sample, a template, a scratch project): only the code inside it is missing, and the note says exactly which
files. Before this change ten stray samples made every answer for a 188-project repository carry the generic
"some projects or submodules were not indexed" warning, which agents read as "do not trust these results"
and fell back to grep. Under an explicit `solutions` list the same files were already `info`. A **provider**
(submodule) snapshot still goes partial for a stray project in its subtree (#162): the parent's selection
does not scope another repository. Per-item diagnostics are capped at 200 per code
with a summary row; the coverage counts are never capped. Diagnostic paths are checkout-relative.

**Project exclusions (issue #351).** Some project versions are not gaps: this worker cannot build them, and
that is proven, not assumed. They are listed in `coverage.exclusions` (`project`, `target_framework`,
`reason`, `detail`; the serialized list holds the first 50, the count `coverage.project_versions_excluded`
is exact) and a `complete` snapshot may carry them. `complete` therefore means "every project version this
worker can build is indexed", and `ProjectsSkipped`/`ProjectsPartiallyLoaded`/`ProjectsDegraded` count only
gaps. A version is excluded only with evidence; anything else stays a gap:

- `platform_unavailable`: the target framework has an OS suffix (`-ios`, `-android`, `-windows`, ...) **and**
  its failure text is a missing workload (`NETSDK1147/1139/1178`, "isn't supported on this platform",
  "Platform version is not present", also for a `-macos` version blocked by a sibling's platform failure),
  "There is no application host available for the specified RuntimeIdentifier" (Apple/Android), or, for
  `-windows` only, `WindowsAppSDKSelfContained requires a supported Windows architecture`, `XamlCompiler
  output file` or a Windows-only tool (`mt.exe`); a platform-pack binding is evidence too. `detail` is
  `<platform>; workload_missing|no_application_host|windows_tooling|platform_pack_binding`. A plain `net10.0`
  version with the same text, or an SDK-pin failure (`sdk_resolution_failed`), stays a gap.
- `project_file_missing`: a path inside the checkout (not in an unpopulated submodule) that provably is not
  on disk, also not as a case-only variant (bounded directory read).
- `legacy_project_format`: a project with no `Sdk` (at most 1 MiB, parsed without DTDs) whose failure says an
  imported project was not found, or "Project does not contain 'Compile' target" with an `Import` of a
  `$(...)` path.

Binding health excludes a degraded version only when that exact (project, target framework) version is
excluded. A restore failure of a project (`NU1012`/`NETSDK1084` for a platform exclusion, `MSB3202` for a
missing file) is excluded only when **every** version of the project is excluded, and only when every failed
solution reported a project error; otherwise the restore stays a gap. `get_index_status` and the grants
status carry `excluded_project_versions` (the exact count) next to the verdict.

**Evaluation accounting (#130/#132/#150).** A readable empty `.sln` or `.slnx` contributes zero projects
without a coverage gap; a parse/read failure discards all declarations and increments `solutions_unreadable`.
Per-TFM failures are never erased by a healthy sibling or by surviving documents. A typed workspace
diagnostic belongs only to its owning variant; a path-only failure conservatively degrades every surviving
variant of that file. Missing unconditional literal TFM declarations are gaps even without a retained stub.
Conditional/imported properties are not re-evaluated by a second MSBuild evaluator; when a failure's TFM
cannot be established, it stays unknown, and unattributed failures make the verdict partial rather than healthy.

Project counts remain **distinct files**, not TFM counts: `projects_loaded` includes usable documents
from degraded evaluations, `projects_skipped` counts files with a failed/missing variant, and
`projects_partially_loaded` records their overlap (so the query warning does not double-count its denominator).
`projects_degraded` counts files with failed evaluations that exposed documents. `evaluation_gaps` lists
up to 200 project/TFM gaps, with `has_documents` and safe diagnostic codes, never raw MSBuild text.
Parent and provider coverage use these same facts. `AnalyzerVersion` is now **6**, so future ensures use
a new identity rather than reusing an immutable inaccurate verdict; this change neither migrates nor
rewrites existing coverage, and performs no deployment or reindex itself.

The coverage record is persisted in `snapshot_coverage` (migration `022`) **in the same transaction that
publishes the snapshot**, and the job verdict is derived from it: a partial snapshot is still **published
and served** (its `snapshots.status` is `complete`, i.e. servable), but the job is `partial`, its `reason`
says why, and every surface carries the `coverage` block:

- `POST /control/ensure` and `GET /control/status/{jobId}` — `status: "partial"`, `reason`, `coverage`.
- `GET /control/resolve` — the snapshot row plus an additive `coverage` object. The row's own `status`
  stays `complete` (servable); read `coverage.verdict` for completeness.
- `GET /query/snapshots/{identityHash}/symbols` — `complete` is `true` only when the snapshot is published
  **and** not coverage-partial; the new `published` flag says whether this node publishes the snapshot;
  `coverage` carries the record. **Wire change:** before #119 `complete` meant "this node knows the
  snapshot" (it was `true` even for a pending or superseded identity with no rows). Current clients follow
  a resumed multi-peer cursor on `published` (falling back to `complete` for a peer that predates it, as
  before), but treat an empty FIRST page as "not published" unless `published` is `true` — so an older
  peer's empty page is never served as an empty complete base and never masks a later peer that does
  publish it. A pre-#119 client paging a current server could only misread an empty partial page, and in
  practice it cannot address one: identity hashes fold in the schema version, so an old (schema ≤ 21)
  client only computes hashes of pre-022 snapshots, which carry no coverage row and keep `complete` =
  published. Still, upgrade peers and their clients together. Empty "not published" pages are never
  cached by `RemoteHttpBaseSnapshotSource` (that state is mutable), so a base published after a probe
  is seen on the next fetch. Multi-peer source affinity (binding a resumed cursor, or an overlay's
  recorded base coverage, to the peer that produced it) is tracked in #122.
- MCP `meta.snapshot.completeness` is `partial` and `meta.snapshot.coverage` is set (on the service's
  `/mcp` the lean `meta.snapshot.coverage` is the string `partial`, plus a short count-based `warning`; the
  full block is in `/control/resolve` and in a local server's `get_index_status` `index.snapshot`); `get_index_status`
  reports `index.coverage` (an overlay reports its committed base's coverage; a baseless remote-base
  overlay records the peer's probed base coverage on its own row at publish, so a local hit that never
  contacts the peer still reports a partial remote base as partial).

A snapshot with **no** coverage row (a local CLI/daemon index, a local-base overlay's own row, a remote-base
overlay over a pre-#119 peer, or a snapshot published before migration `022`) has coverage *not recorded*: its
surfaces omit `coverage` and keep their previous
completeness. Re-selecting an already-published snapshot never backfills coverage. Because migration `022`
bumps the schema version (folded into the snapshot identity), every repository is re-indexed — and gets a
coverage row — on its next ensure. The Phase-10 `snapshots.fallback_reason` column is **not** used for
coverage; the reason lives on the job and in the coverage record.

**Provider snapshots carry their own coverage (issue #162).** A Phase-12 provider snapshot (a populated,
clean submodule published at its pinned commit) is published in the same transaction as its consumer, and it
now gets its own `snapshot_coverage` row in that transaction. A later direct ensure that reuses the provider
identity therefore reports the provider's real verdict on ensure/status/resolve and in MCP
`meta.snapshot.coverage`, instead of reporting "complete" by omission. The record is computed over the
provider's **subtree** (`SnapshotCoverageBuilder.BuildProviders`), not over the whole checkout:

- counts are limited to the subtree: the projects the parent's selection declared, loaded, and skipped
  under the submodule path, the project files on disk there, the solution files there, and the submodules
  nested inside it;
- **partial** when any provider project was skipped; when a provider project on disk was neither declared
  nor loaded (always a gap, even under a configured parent `solutions` scope, because the parent's scope does
  not scope another repository); when the provider has its own solution files and **none** of them was
  selected (the provider was built only from the projects the parent's selection reaches, so its
  solution-scoped view is missing) or only some of them were; when a provider solution could not be fully read
  (a readable empty solution is not a gap); when evaluation failed, with or without surviving documents;
  when a nested submodule is unpopulated; or when any part of the checkout could not be scanned;
- a provider with no solution files, whose on-disk projects all loaded, is `complete`;
- `selection_source` is the parent's source when one of the provider's own solutions was selected, and
  `parent_selection` otherwise. SDK-pin overrides are kept only when the `global.json` governs the provider
  (inside it, rewritten provider-relative, or an ancestor, shown as `<indexing checkout>/global.json`);
- reasons name provider-relative paths only, so the parent's layout never leaks to a reader of the provider.

The row is **record-if-absent**. A #53 growth republish of an already-published provider keeps its
first-publish verdict. That verdict can only be conservative: `complete` means every on-disk project loaded.
A provider that is rebuilt after a failure, or is re-staged from a non-complete state, has its stale row
deleted first, so re-recording never trips the "recorded twice" guard. A provider reused as already complete
keeps whatever row it has and is never backfilled. So a provider published before #162 still has coverage
*not recorded*, until its identity changes, for example through a schema or `AnalyzerVersion` bump. If the
worker computed no coverage for a provider's submodule path, the provider is recorded `partial` with reason
"coverage was not computed". Provider coverage is not part of `SnapshotIdentity`, so Phase-12 dedup is
unchanged.

Routing platform heads to a native Windows/macOS worker is a separate concern (issue #89); here they are
recorded skipped-with-reason.

#### Package restore before the load

For multiple selected solutions, the worker writes a generated MSBuild traversal into job scratch and restores the
deduplicated project union in one bounded process. Each project is scheduled once with the `SolutionDir`,
`SolutionName`, `SolutionPath`, `SolutionFileName`, `SolutionExt`, `Configuration` and `Platform` globals from
the last selected solution that declares it, matching which solution previously wrote its final assets file.
The direct references are disabled for recursive restore because their declared union entries are scheduled
explicitly. A solution with custom configurations, a project graph that cannot be statically closed, or an
unparseable solution falls back to the original per-solution restore; no declared project is silently skipped.
A single selected solution keeps the direct solution restore path. The worker runs
`dotnet msbuild <generated traversal> -target:RestoreUnion` under one deadline
(`SEXTANT_SERVICE_PACKAGE_RESTORE_TIMEOUT_SECONDS`, default 300 s, and never more than a fifth of the
sandbox time budget, see [The time budget](#the-time-budget-publish-what-fits-abort-what-will-not-stop-issue-245)),
inside the evaluation sandbox and while
an unsatisfiable `global.json` SDK pin is still neutralized, then loads the solutions. **Why:** without a
restore there is no `obj/project.assets.json`, so the design-time build gets no package compile assets and the
SDK never adds the **transitive** project references the assets file lists. Each project then compiles against
its direct `ProjectReference`s only, every type it reaches through another project is unresolved, and every
call whose signature mentions one fails to bind. Before this change the worker never restored: on a
188-project repository a project with 3 direct references compiled with 2,219 errors (8 references and 0
errors once restored), and `find_references` silently missed most call sites of methods with an optional
parameter of such a type.

A restore never fails the job. `--ignore-failed-sources` lets an unreachable or credential-gated feed (for
example a private feed authenticated by an environment variable the worker does not have) leave the other
packages restored; NuGet then reports the source as the per-project **warning** `NU1801` (not the error
`NU1301`), and the parser records that warning as "a package source was unreachable", even when its message
contains the word "error". `DesignTimeBuild=true` keeps a missing optional workload from failing the restore,
like the load. The restore also applies the load's global properties (`EvaluationGlobalProperties`, see
[docs/indexing.md](indexing.md#workspace-loading)), decided once over the selected solutions' declared projects: when a
static scan finds a Windows target (`net*-windows*`, `UseWPF`/`UseWinUI`/`UseWindowsForms`), `EnableWindowsTargeting=true`
(issue #293, `AnalyzerVersion` 9) lets the WPF/WinUI projects restore their Windows reference packs on the Linux worker,
through the same feeds, sandbox and per-job package cache as any other package, where they failed with `NETSDK1100` and
loaded degraded. A selection without one restores exactly as before (the property would make every project download
`Microsoft.WindowsDesktop.App.Ref`, which a private-only feed does not serve). The worker image pre-installs
`Microsoft.WindowsDesktop.App.Ref` into `dotnet/packs`, so Windows repositories do not download it per job. It also
installs the `macos` workload, so `net*-macos` projects restore and bind too; iOS and Mac Catalyst workloads are not
installable on Linux. For versionless iOS/Mac Catalyst/tvOS TFMs whose workload is missing, the restore and workspace
load now import TFM-conditional properties that supply the manifest-derived `TargetPlatformVersion` and disable app-host
resolution (issue #438, `AnalyzerVersion` 13). The restore therefore resolves their `PackageReference`s using the same
feeds, sandbox and per-job package cache as other projects. Projects are bound against their platform reference pack
(issue #295: pack from the SDK workload manifests, found in `dotnet/packs`, the package folder or a nuget.org-only
download), whether the properties allow them to load or they remain degraded. The `platform_reference_pack` diagnostic
does not also report the project as excluded. A clean restore means the reference-pack binding alone is not partial;
incomplete package restore remains a coverage gap. Versionless .NET 10 Android projects use API 36 and
bind against `Microsoft.Android.Ref.36` when the Android workload is missing (issue #467).
See [docs/indexing.md](indexing.md#workspace-loading). Local CLI/daemon users on Linux can run
`dotnet workload install macos` for `net*-macos` projects; the Apple reference-pack fallback remains opt-in there.
Version 9 covered #293 and version 11 covers #295. What restore could not do is recorded: per-project
`package_restore_incomplete` warnings (codes and
package ids only, never a raw message, which can name a source URL), `coverage.notes` lines such as "Package
restore could not find 2 package(s) (Acme.Auth, Acme.Auth.UI) for 1 project(s); code that uses them may not
bind.", and each affected project's `coverage.binding.projects[].load_issue`. Any incomplete restore now makes
the snapshot `partial` with an explicit package-restore coverage reason, even if binding-health thresholds are
not reached. A restore that exits non-zero without a recognizable error line still leaves a note and the same
partial verdict. The process tree is killed on expiry or cancellation, stdin is closed, and
stdout/stderr are drained concurrently with a bounded wait, so a leaked MSBuild node cannot hang the job.

A restore warning cannot fail the restore (issue #296, `AnalyzerVersion` 10): the restore, and only the restore, passes
`TreatWarningsAsErrors=false` and an empty `WarningsAsErrors`, so a repository that promotes warnings to errors (for
example through a superproject's `Directory.Build.props`) does not turn `NU1505` (duplicate `PackageDownload`) into a
failure. And one project's restore-graph error does not leave the rest of a solution unrestored: when a per-solution
`dotnet restore` exits non-zero (not on a timeout or cancellation), the worker retries that solution's projects one by
one through the same per-project MSBuild traversal, so every restorable project gets its `project.assets.json` and only
the projects that still fail are reported (`package_restore_incomplete`). The retry applies only to the per-solution restore path (the multi-solution union already restores each project in isolation) and only when the failure left a project without `obj/project.assets.json`. The retry is logged and leaves a
`coverage.notes` line; it runs within the restore step's remaining time.

The per-solution fallback restores the solutions in input order (nothing is reordered) and skips a
later solution only when every project it declares was already restored cleanly in this job (its
`obj/project.assets.json` exists) by a solution in the same directory (same `global.json`, NuGet.config and
`Directory.Solution.*` chain; a solution in a sibling directory never counts), unless one of those projects is solution-sensitive: it reads `$(SolutionDir)` and
related properties, or resolves another SDK or `msbuild-sdks` pin through a different `global.json` (the same
detection as the union load, `SolutionSensitivity`) or two solutions map it to a different project Configuration|Platform for
their default solution configuration (read from the `.sln` `ProjectConfigurationPlatforms` section or the `.slnx` `<Configurations>`/
`<BuildType>`/`<Platform>` elements; unreadable or uncertain counts as different). Such a solution restores as before. The skip is output-neutral for the skipped solution
(its assets files would be rewritten with the same content), and it is exactly output-neutral: a solution is skipped only when the
most recent attempt at every one of its declared projects (any outcome, any directory) was by a solution of its own directory, so
skipping never changes which solution restored a project last. Solutions restore in the input order (the selector's stable
ordinal order); nothing is reordered, so the change needs no `AnalyzerVersion` bump (issue #290).
Skipped solutions are logged and recorded as `timings.restore.solutions_skipped_redundant` / `skipped_solution_names`.

**Partial skip.** When a solution has some uncovered projects (a superset restored after its subset) but fewer than half of its
declared projects are uncovered, the runner restores only those projects through the per-project traversal (same global properties,
package cache and credentials; recursive like a solution restore) and not the solution itself. It does so only when no project of the
solution is solution-sensitive and the solution maps every project to its own default configuration (`Debug|Any CPU`), so the
standalone restore writes exactly what the whole-solution restore would have, also for the covered projects it recurses into; an
unreadable mapping, a sensitive project, a `Directory.Solution.props` or `Directory.Solution.targets` in the solution's directory or any ancestor up to the checkout root (the traversal never evaluates the solution metaproject that imports them; the log line says the partial skip was declined), half or more uncovered, or a traversal that cannot be staged restores the whole solution.
Failures of the uncovered projects are reported as for any traversal (`package_restore_incomplete`, once). Recorded as
`timings.restore.solutions_partially_skipped` / `projects_restored_partially` / `partially_skipped_solution_names` and in the log line.

Limitation: a project counts as covered only when its `obj/project.assets.json` exists after a clean restore (or a retry sentinel records it). A project with a custom `ArtifactsPath` / `BaseIntermediateOutputPath` outside `obj/` has no such file on the success path, so it is covered only through sentinels in a per-project retry; otherwise it is treated as uncovered and restored again. A clean restore counts as covered even when NU1801 (unreachable source) warnings were emitted; that equals restoring again only while the source stays unreachable.

A restore problem is **not automatically retried**: the job publishes partial with the notes and reason above, and a later ordinary ensure of the same
commit attaches to that snapshot. Retrying would rarely help, because a timed-out restore would time out again, and a credential-gated feed never becomes
reachable. The restore coverage reason and binding-health verdict below tell an agent that results may be missing; the next commit
re-indexes. After improving restore conditions, an operator can request a new immutable
[rebuild generation](#rebuilding-a-published-commit-issues-235251).

**Network and credentials.** Restore contacts nuget.org and every package source the repository's
`nuget.config` names, from the worker host. `SEXTANT_SERVICE_SANDBOX_ALLOW_NETWORK` does **not** gate it: that
setting is a best-effort offline posture for evaluation (telemetry and first-run variables) and never blocked
the network, and the repository's design-time targets can already reach it during the load (only
out-of-process worker isolation, #76, contains them). Set `SEXTANT_SERVICE_PACKAGE_RESTORE=false` on a host that
must not make outbound requests on behalf of indexed repositories. The restore inherits the sandbox's scrubbed
environment, and never any `SEXTANT_*` variable, so a `%VAR%` in a repository's `nuget.config` cannot send the
service's own tokens to a source it names. Do not give the service account a user-level `NuGet.Config` with
`packageSourceCredentials`: a repository's `nuget.config` can declare a source with the same key and another
URL, and NuGet would send those credentials to it. Use `SEXTANT_SERVICE_PACKAGE_SOURCE_CREDENTIALS` instead
(below).

#### Package and git caches between jobs (issue #272)

Two caches on the cache volume (`SEXTANT_SERVICE_CACHE_ROOT`) make a later commit of the same repository cheap to
check out and restore. Both are rebuildable: deleting either directory (with the service stopped) only costs the
next job of each repository its head start. Neither is backed up, and neither changes what a snapshot contains.
The maintenance loop also reclaims a repository's package folder, object store and persistent checkout once the
repository has been inactive for `SEXTANT_SERVICE_REPOSITORY_RECLAIM_DAYS` (see the maintenance section); its next
ensure starts cold.

The separate per-repository `ancestry.git` graph caches commit-only history used to verify default-pointer repairs.
It retains one ref, `refs/sextant/ancestry-head`, advances that ref as remote heads are fetched, and runs bounded
`git gc --auto` maintenance after fetches. Unreachable history from force-pushed commits is pruned as the graph is
maintained. `SEXTANT_SERVICE_ANCESTRY_CACHE_MAX_MB` (default 1024 MiB) bounds each graph; if it grows beyond the cap,
the cache is rotated and that ancestry check safely returns `ancestry_unknown` rather than rebuilding during the
same check. A subsequent check rebuilds the graph from the remote. Ancestry work runs off the writer with an
independent `SEXTANT_SERVICE_ANCESTRY_BUILD_TIMEOUT_SECONDS` deadline (default 900); a repair returns
`ancestry_unknown` while it runs, and a later check uses the completed result. Builds and rewrites publish only a
finished graph. A fast-forward updates the ref; an older historical target keeps the newer ref. A divergent head
rebuilds the graph. The rebuild uses the same scrubbed credentials as ordinary ancestry fetches.

**NuGet package folders, one per repository** (`nuget-packages/<repository>/`, the same
`<name>-<url hash>` directory name as the repository's checkout). The sandbox points the evaluation's
`NUGET_PACKAGES` at the requesting repository's folder instead of a cold one in job scratch, so the restore finds
every package it already restored for an earlier commit and downloads only new ones. **Why per repository, never
one global folder:** a repository's own `nuget.config` decides which feed serves a package id, and NuGet trusts a
package folder by id and version alone. With one shared folder, a repository whose feed published
`Acme.Core 1.0.0` with other contents would plant it for every other repository that restores `Acme.Core 1.0.0`
(`PackageCacheTests` restores two repositories whose feeds publish the same id and version with different
contents, and checks each gets its own, and that a shared folder would have been poisoned). Two spellings of one
remote share a folder, exactly as they share a checkout. The sandbox refuses (fail closed) to point
`NUGET_PACKAGES` at anything but one repository's folder under `nuget-packages/`.
NuGet's `.nupkg.metadata` in that persistent folder records each package's source URL, so a `nuget.config` source URL must
never embed credentials (use `SEXTANT_SERVICE_PACKAGE_SOURCE_CREDENTIALS` instead).

- **Bounded.** After each job the folder it used is measured and recorded next to it
  (`<repository>.usage`, written only by the service). While all folders together exceed
  `SEXTANT_SERVICE_PACKAGE_CACHE_MAX_MB` (default 10 GiB), the least recently used folder is evicted **whole**:
  other repositories first, the folder the job used last (a repository whose packages alone exceed the bound
  therefore restores cold every time; the log says so — raise the bound). An evicted folder is renamed aside before
  it is deleted, so NuGet never sees a half-deleted package as installed; an eviction a crash interrupted is swept
  at startup. Size the bound to at least the largest repository's packages (about 2.7 GB for ProcessStack).
- **Only restore writes packages.** The in-process load reads the folder through the assets files; it does not
  restore. Like the rest of the sandbox this is defense in depth: repository code running in the service account
  could write to its folder (or anywhere the account can reach, #76) — but only its own repository resolves from
  that folder. A repository that bloats its folder can make others' folders be evicted (a cold restore, never a
  wrong package).
- **Credentials.** A folder holds extracted packages only; the per-restore feed credentials file and the plugin
  claims cache stay in job scratch and are deleted with it (issue #231). A package restored from a credentialed
  feed stays usable to its own repository after the credential is removed.
- **What it saves.** The download, not the evaluation: NuGet still evaluates every project of every restored
  solution, even when nothing changed. Measured on ProcessStack (130 projects, `ProcessStack.slnx` +
  `no-macos.slnx`, restored per solution because both declare platforms) on a loaded 14-core host, fresh checkout
  each time: 72 s with an empty package folder and HTTP cache, 48-52 s from a warm package folder. A job's `timings.restore` (`GET /control/status`) records the restore `mode` (`solution`,
  `union`, `per_solution`, `off`), the `fallback_reason` when several solutions could not be restored as one
  union, and whether the `package_folder` was `persistent` or `scratch`. `mode` can also be `reused` (see below).

#### Restore state reuse (issue #272)

When a repository's restore inputs are unchanged since its last clean restore, the next job replays that restore's
output (`project.assets.json`, `project.nuget.cache`, `*.nuget.g.props/.targets`, taken from each project's real
restore output path, e.g. a `BaseIntermediateOutputPath` set in `Directory.Build.props`) instead of running
`dotnet restore`. The rule is: when in doubt, restore in full; a replay never produces different index results.
The fingerprint covers every restore input in the checkout (project files, `Directory.Build.*`,
`Directory.Packages.props`, `global.json`, `NuGet.Config`, `packages.lock.json`, ... found anywhere, including under
`bin/`, `obj/` and `node_modules/`), the `NuGet.Config` and `Directory.*` files in every parent directory of the
checkout, the user and machine-wide NuGet config, the restore argument lists, the `NUGET_*`/`DOTNET_*`/`MSBuild*`
environment (names and value hashes, never logged), the installed SDKs and workload manifests, the indexer analyzer
version and `PackageRestoreRunner.RunnerPolicy` (bump it whenever the restore arguments or traversal logic change).

A job restores in full, and never saves, when: a `packages.config`, `*.nuspec` or `paket.*` input exists
(`legacy_restore`); a restore input is a symlink pointing outside the checkout (`symlink_outside`); a package
reference uses a floating version (`floating_versions`); the checkout already holds restore output
(`checkout_not_clean`/`stale_outputs`); or a package named in an assets file (`libraries` of type package,
`downloadDependencies`, `packageFolders`) or in a `project.nuget.cache` is missing from the package folder
(`packages_missing`). A state is saved only after a clean restore in which every declared project produced both an
assets file and a `project.nuget.cache` (`save_skipped=incomplete` otherwise). Replay writes each file through a
temp file and a rename; on any failure it removes what it wrote and restores in full (`replay_failed`).
`timings.restore.reuse` records the decision, reason and fingerprint prefix; `passes[].up_to_date_approx` is an
**approximate** per-pass count of projects NuGet left untouched (estimated from assets timestamps at the default
`obj/` location; telemetry only).

Known limit: a package republished under an unchanged id and version (same-version overwrite on a feed) is not
detected; the fingerprint contains no feed content. A restore of the same inputs would normally read the cached
package from the package folder as well.

#### Static-graph restore (issue #272)

Each per-solution `dotnet restore` (the single-solution path, the multi-solution per-solution fallback) adds
`-p:RestoreUseStaticGraphEvaluation=true` unless `SEXTANT_SERVICE_RESTORE_STATIC_GRAPH=false`. On ProcessStack a warm
single `no-macos.slnx` restore took 12.0 s instead of 18.4 s, and a full job's restore (4 solutions, per-solution path)
41.7/43.4 s instead of 47.8/51.8 s, with identical rows; the written assets differed only in the string form of three
projects' `project.restore.outputPath`. **Fallback:** a static-graph pass that fails as a whole (failed, with no project named in its output; a timeout or
cancellation is never re-run) is re-run once without the property under the same deadline (one log line), and the re-run's
result is the one reported; if the deadline is spent before it can run, the solution is accounted for like a timed-out one.
A pass that names failing projects is not re-run: a project it left without assets already gets the #296 per-project retry,
which never uses static graph (a solution with permanent per-project errors, like MixAndMatch.sln, would otherwise fall back on
every job and lose the gain). **Residual limitation:** a project that already has a (stale) assets file and fails only under
static graph is reported failed rather than re-restored; `SEXTANT_SERVICE_RESTORE_STATIC_GRAPH=false` turns static graph off. A solution that fell back
(full path + last-write time) is remembered for the life of the process and restored without static graph directly the next
time. On ProcessStack, `MixAndMatch.Xamarin.sln` fails as a whole under static graph ("package restore of 'MixAndMatch.Xamarin.sln'
failed as a whole with static-graph evaluation; re-running it once without."), so it falls back once per job; within one service
process the memo makes later jobs restore that solution without static graph directly. The generated MSBuild traversals (the multi-solution union, the per-project retry
and the partial skip) are unchanged: a `Restore` run through the MSBuild task honours the property but starts one
NuGet static-graph process per project, so it would not batch the graph. `timings.restore` gains `static_graph`
(true when any pass used it) and `static_graph_fallbacks`. **Known limitation:** static-graph evaluation runs no
targets, so a repository whose targets inject `PackageReference` or `ProjectReference` items may restore differently
(and without a whole-pass failure to trigger the fallback); turn the switch off for such a service.

**Git object stores, one per repository** (`git-objects/<repository>/repository.git`, and
`git-objects/<repository>/submodules/<submodule>.git` for each submodule, keyed by the submodule's clean URL under
its superproject's directory), in `clone` mode with `SEXTANT_SERVICE_GIT_OBJECT_STORE=true` (the default). A new
commit is first fetched into the repository's bare store (`fetch --depth 1 <url> <sha>`, the same full-fetch
fallback as before) whose one ref, `refs/sextant/head`, holds the commit fetched last, so git offers it to the
server as a `have` and only objects the store lacks cross the network; the staged checkout then copies the commit
from the store with a local depth-1 fetch, and checkout, verification, submodule provisioning, the scrub and the
atomic publish are unchanged. The published checkout never refers to the store (no alternates). Each fetch logs
what it transferred (`Object store for '<url>': fetched N new object(s) (K KiB) for <sha>`); on a commit that adds
one file that is 3 objects, and an unchanged submodule transfers nothing.

- **Credentials.** The store is fetched by URL with exactly the environment the direct fetch used: the token, when
  sent, only as the env-scoped host header with redirects off. No remote, URL or token is written into its config.
  After each fetch its `FETCH_HEAD` is deleted and, with a token configured, every non-object file is scanned for
  it in raw, base64 and Basic form; a hit discards the store (fail closed). The copy into the checkout carries no
  token and allows only the `file` transport. Because a store persists between jobs, its config is rewritten to the
  service's own minimal bare config and any `objects/info/alternates`, `http-alternates`, `commondir` or `gitdir`
  file is deleted before every use, so nothing planted in it (a proxy, an ssh command, TLS settings, an include,
  another repository's objects) reaches the next fetch. Hooks (`core.hooksPath=/dev/null`) and fsmonitor are
  disabled for every store command, and git's automatic maintenance never runs (or detaches) during a fetch.
- **Self-healing.** A failed store step discards the store (renamed aside, then deleted) and fetches the commit
  directly, so a store problem never fails a job by itself. A remote timeout or an unambiguous remote refusal
  (repository not found, authentication failed) keeps the store and is classified exactly as before, without a
  second fetch. The package folder is optional the same way: one that cannot be prepared (a full or read-only
  cache volume) is logged and the job restores into its scratch.
- **Bounded.** After each fetch the store runs `git gc --auto` in the foreground with immediate pruning and at most
  10 incremental packs, so it holds about one shallow commit's objects plus the deltas of the last few fetches —
  comparable to the checkout's own `.git`. Stores are not evicted by size; like checkouts, a repository's store
  stays until it is deleted.

#### Private package feeds (issue #231)

A private feed that a repository's `nuget.config` authenticates from an environment variable (for example
`<add key="ClearTextPassword" value="%GH_PACKAGES_TOKEN%" />`) is unreachable to the restore: the variable is
scrubbed or never set, the source answers 401, and its packages go missing. Set
`SEXTANT_SERVICE_PACKAGE_SOURCE_CREDENTIALS` to give the restore a credential for that source's **host** (an
explicit `:443` is the same as no port, and a host and port may be listed once):

```text
SEXTANT_SERVICE_PACKAGE_SOURCE_CREDENTIALS=nuget.pkg.github.com=x:<token with read:packages>
```

How the credential reaches NuGet, and only NuGet's request to that host:

- **A credential provider plugin, keyed by the source's host.** For each restore the worker writes the
  credentials to an owner-only file in the job's scratch directory and starts the restore with
  `NUGET_PLUGIN_PATHS` set to the service's own entry assembly (`dotnet Sextant.Cli.dll -Plugin`, which speaks
  NuGet's plugin protocol directly, so the service ships no NuGet assemblies). When a source answers 401, NuGet
  (after the repository's own credential failed) asks the plugin with that package source's URL, and the plugin
  answers only for `https`, exactly the configured host and port, and no userinfo. NuGet then uses the credential
  for that source's requests. A repository that points its source key at another host gets nothing.
- **Reported when it cannot be provided.** If the credentials file cannot be written, the restore runs without it
  and the outcome says so in `coverage.notes`, making the snapshot partial, like any other restore gap.
- **Never in an environment variable or argument.** The restore child gets the plugin path and the file path
  (`RESTORE_FEED_CREDENTIALS_FILE`), never the credential, and still never inherits a `SEXTANT_*` variable. The
  setting itself is scrubbed from the service's environment during the in-process evaluation like every other
  secret-named variable. The file and its directory are deleted when the restore ends, and the plugin's claims
  cache (`NUGET_PLUGINS_CACHE_PATH`) lives in that directory, so a host added later is asked about at once.
- **Never logged.** The plugin writes only protocol messages, the startup line lists hosts only, and the coverage
  keeps codes and package ids as before.
- **Not an isolation boundary against repository code.** Restore runs the repository's MSBuild files in the same
  account (#76), so code that knows where to look can read the credentials file while its restore runs. Give the
  service a credential that can only read packages, and index only repositories you trust with it.

The credentials are not part of the snapshot identity, so configuring them re-indexes nothing by itself: a commit
already published partial because its feed was unreachable keeps that snapshot until it is
[rebuilt](#rebuilding-a-published-commit-issues-235251) or a later commit is indexed.

Cost: 15-60 s per job for a large repository with a warm NuGet cache. The sandbox points `NUGET_PACKAGES` at the
repository's own package folder, kept between its jobs (see
[Package and git caches between jobs](#package-and-git-caches-between-jobs-issue-272)), so only a repository's
first job (or its first after an eviction) downloads every package (about 2.6 GB for a 188-project repository).
Before the union traversal (issue #246), a repository with many
overlapping solutions paid for a separate `dotnet restore` per solution: on a 61-solution, 468-project
repository the step used its whole 300 s and reached only 19 solutions. The regression test now exercises two
overlapping solutions, verifies one traversal schedules three distinct projects (including the shared project
only once), and checks the solution globals on each restored project; this synthetic test is not a wall-clock
benchmark of that large repository. The restore writes `obj/` files (`project.assets.json`,
`*.nuget.g.props`) into the checkout, which `EvaluationFingerprint` hashes; a different commit is a fresh clone,
so they never carry over to another commit. The toggle is part of the snapshot identity: `restore=off` is folded
only when `SEXTANT_SERVICE_PACKAGE_RESTORE=false`, so the default leaves identities unchanged and flipping it
re-indexes. The worker also closes each loaded project's transitive project-reference graph in the workspace
(`TransitiveProjectReferences`), which covers a project restore could not restore at all. A project that keeps a
reference to a project the workspace did not load (a platform head skipped on Linux) still gets the closure: the
references are replaced as a whole with `WithProjectReferences`, because Roslyn's `AddProjectReferences`
re-validates the existing references and throws on the dangling one (before issue #245 the worker then logged
`Could not add transitive project references to 'X': Unexpected null - file SolutionState.cs line 363` and left
the project with its direct references only).

#### Binding health

The extractor counts, per indexed project version, the identifier names it examined, the names that bound to
no symbol, and the invocations that did not bind to one method. A compile-clean project leaves no name
unbound, so these are symptoms of a missing reference or package. A project is **degraded** when at least 25
names, and at least 0.5% of the names it uses, did not bind (`BindingHealthBuilder`); a few stray errors
(generated code, a test fixture that deliberately does not compile) are tolerated. Every degraded project makes
the snapshot **partial**, with a reason naming up to 5 of them ("Code in N project(s) did not fully compile on
the indexer, so references and calls inside them may be missing (src/App/App.csproj: 412 unbound name(s); …).
Calls that failed to bind are kept as candidate matches."). The counts are recorded in `coverage.binding`
(totals, `projects_degraded`, and up to 25 projects with problems, each with `names_examined`,
`unbound_names`, `unbound_invocations`, `candidate_occurrences`, `degraded` and the restore `load_issue`) in
the publish transaction, so `get_index_status` `index.coverage` shows them. Binding health is recorded for
the repository's own snapshot; provider snapshots and local CLI/daemon indexes record none.

**Candidate matches.** When a name or call does not bind but the compiler offers candidates (overload
resolution failed because an argument or optional parameter type is unresolved, or the call is ambiguous), the
reference and the call edge are still stored, against every candidate, with the occurrence flag bit 2
(`0b100`, `ReferenceStore.CandidateFlag`). Roslyn's own Find References reports these as candidate locations.
An exact edge to the same target at the same site wins over a candidate. `find_references` and
`get_call_hierarchy` mark such results `"candidate": true`; an exact result carries no `candidate` field.

#### Submodules — recursive, pinned, credential-scoped (#125)

In `clone` mode the provisioner initializes every submodule **recursively at the commit the parent pins**
(the gitlink), so monorepo projects that live in — or `ProjectReference` into — a submodule are indexed, and
the Phase-12 submodule dedup fires (each populated, clean submodule becomes a **provider snapshot** at its
pinned commit, with a `snapshot_dependencies` edge and cross-repository usage edges from the consumer).

It does **not** run `git submodule update`. It reads `.gitmodules` from the committed tree
(`git config --blob HEAD:.gitmodules`, honouring only each entry's `path` and `url` — `update`, `branch`,
`shallow`, and any other key are ignored), reads the gitlink from `git ls-tree`, and for each submodule runs
the same hardened sequence as the top level: `init` → `remote add origin --end-of-options <clean-url>` →
`fetch --depth 1 --no-tags --end-of-options origin <gitlink>` (a full fetch as fallback when the pin is not
advertised shallowly) → `checkout --detach` → verify `HEAD` equals the gitlink. The child's git dir is then
absorbed into the parent (`.git/modules/<name>`) — after which every populated submodule is re-verified (its
gitdir link must still resolve to its pinned `HEAD`; otherwise the staged provisioning is discarded and
retried) — and nesting recurses (bounded to depth 8 and 256
submodules). Submodule names/paths are validated (no `..`, no absolute or `.git` segments, no escape from the
parent). (Clone mode as a whole requires git ≥ 2.31 — see the credentials paragraph below.)

**URL policy (per `.gitmodules` entry).**

| `url` shape | Handling |
| --- | --- |
| absolute `https://host/…` | fetched when `host` is the repository's host (with the token) or an allowlisted submodule host (anonymously); otherwise refused. Username-only userinfo such as `https://user@github.com/…` is stripped |
| relative `../X.git`, `./X` | resolved against the parent's **clean** origin URL (never climbing above the host), then treated as above |
| `git@host:org/repo.git`, `ssh://[user@]host[:port]/…` | rewritten to `https://<repository-host>/org/repo.git` **only** when `host` is the repository's host; otherwise refused |
| a URL carrying a **password** (`https://user:secret@…`) | refused — credentials come only from the service token |
| `http://`, `git://`, `file://`, `ext::`/helper transports, local paths, a leading `-`, whitespace/control/backslash characters, a query/fragment, dot segments, a URL over 2048 chars | refused |

**Who gets the token.** The token is sent **only** to a submodule on the **top-level repository's own https
host** (the same env-scoped header as the top level). `SEXTANT_SERVICE_SUBMODULE_HOSTS` (comma-separated
`host[:port]` list) additionally allows submodules on other hosts, fetched **anonymously** (the token is never
sent to them). Any other host is refused. When the top-level remote is not `https` (ssh/scp) no host is
authenticated, so only allowlisted-host https submodules are fetched. A token-carrying fetch never follows
a redirect (see the security note below).

**An unfetchable submodule never fails the checkout.** A refused URL, an auth/404/unreachable fetch, a pinned
commit that is not on the remote, an invalid entry, a `.gitmodules` entry with no gitlink, or exceeding the
depth/count bounds leaves that submodule **unpopulated** — its directory is reset to **empty** (a checkout
that failed halfway leaves no partial work-tree files, which could otherwise be loaded into the parent
snapshot; if the directory cannot be emptied the provisioning is discarded and retried) — and records a
token-redacted outcome. Coverage then
reports the snapshot `partial` with a `submodule_unpopulated` diagnostic per submodule whose message and the
job `reason` say why, e.g. `libs/X (url refused: host 'example.com' is not the repository host …)`,
`libs/Y (fetch failed: …)`, `libs/Z (pinned commit not found: …)`, `libs/W (no gitlink: …)`. A
**transient** submodule failure (timeout, connection refused/reset, DNS, 5xx) follows the transient
classification below — the whole staged provisioning is discarded and retried — **except on the job's final
allowed attempt** (`SEXTANT_SERVICE_MAX_PROVISIONING_ATTEMPTS`): there it too is left unpopulated
(`fetch failed: transient failure persisted through the final provisioning attempt: …`), so one persistently
unreachable submodule host degrades the snapshot to `partial` instead of making the whole repository
un-indexable. In tests only, `AllowFileTransportForTesting` permits `file://`
submodule fixtures; production never allows a `file://` submodule from an untrusted `.gitmodules`.

**Checkout layout marker + cached-checkout upgrade.** A provisioned checkout records
`.git/sextant-checkout.json` (layout `2`, with each submodule's outcome). A cached checkout that carries the
marker is reused as-is (its recorded outcomes feed coverage again). A cached checkout from **before** this
change (no marker) that has a declared-but-unpopulated submodule is **re-provisioned into a fresh temp
directory and atomically swapped in** — the same stage-then-rename publish as a commit change, so a reader
never observes a half-upgraded tree (and ensures for one repository are serialized). If the upgrade fails
deterministically the cached tree keeps being served (honestly partial); a transient failure is retried, and
on the final allowed attempt the cached tree is served too. A
pre-change checkout with no submodules is reused untouched. Separately, `AnalyzerVersion` is bumped to `4`,
so a pre-change snapshot indexed without submodules at the same commit is never reused.

#### Repository `global.json` SDK pins (issue #113)

Roslyn's MSBuild BuildHost picks its .NET SDK through hostfxr, which honors the checkout's `global.json`.
If a repository pins an SDK band the worker does not have **and** forbids roll-forward (e.g.
`{"sdk": {"version": "10.0.300", "rollForward": "disable"}}` on an image that only ships 10.0.401), the
load dies before any project evaluates (`hostfxr_resolve_sdk2 … A compatible .NET SDK was not found`),
even though the code builds fine with the installed SDK. No environment variable or MSBuildLocator/
MSBuildWorkspace option makes hostfxr ignore a `global.json`, and copying the checkout to scratch would
cost a full copy per job and break checkout-relative paths. So the service handles it like this:

1. **Detect.** Before loading, the worker asks hostfxr (the same resolver the BuildHost uses) whether the
   nearest `global.json` for each selected solution's directory and each declared project's directory
   resolves. Under the no-config default every discovered solution is selected (#124), so this covers
   every project the union load opens. A project reached only through a `ProjectReference` from outside
   every selected solution is not probed, so its pin is never overridden: it loads, or fails, exactly as
   before #113. Under the no-config default such a project file is in no selected solution, which already
   makes coverage `partial`. A pin that resolves is **never
   touched**, so repositories that work today behave exactly as before. For example, `10.0.100` with
   `latestFeature` rolls forward to 10.0.401 and is left alone.
2. **Neutralize, only for the load.** With `SEXTANT_SERVICE_SDK_PIN_OVERRIDE` on (the default), each
   failing pin inside the checkout has its `sdk` section removed **in place**. Other sections such as
   `msbuild-sdks` are kept. hostfxr then resolves the newest installed SDK, which is re-probed and
   recorded. The committed bytes, last-write time and unix mode are **restored in a `finally` immediately
   after the MSBuild load**, before the coverage scan, the `EvaluationFingerprint`, or any indexing reads
   the checkout. The persistent, reused checkout therefore never diverges from its commit (`git status`
   stays clean). The symlink/junction check is repeated right before the restore writes, so a directory
   swapped for a link during the load is refused (the restore fails closed, as below). This is defense in
   depth, not a security boundary: evaluated repository code already holds the worker's filesystem
   authority (see the evaluation sandbox; OS-hard isolation is #76).
3. **Crash-safe.** Before any file is modified, the original bytes and the checkout's `HEAD` commit are
   journaled atomically (fsynced, with the rename and a newly created journal directory flushed on Unix) to
   `<checkout-root>/.sextant-sdk-pin/<checkout>-<hash>.json`, outside every working tree. For a pin inside a
   populated submodule (issue #171) the entry also records the submodule's work tree, the commit it was
   checked out at and the git directory its `.git` resolved to, and the journal is written as version `2`: a
   binary from before #171 cannot read it, so
   it fails closed instead of replaying it without the submodule check (a journal with no submodule entry
   stays version `1`). Nothing is ever written under `.git` or `.git/modules`. Each rewrite goes
   through a uniquely named sibling temp file created exclusively, so no repository file (whatever its
   name) is ever overwritten or deleted. A restored file (including its mode and mtime) is flushed before
   its journal is deleted, and the deletion is flushed too. Every job replays leftover journals **before** a
   cached checkout is resolved or reused:
   - a file that still holds exactly the neutralized content is restored; one that already holds the
     committed content is left alone;
   - a file that is **missing or holds foreign content** fails closed while the checkout is still at the
     journaled commit: the journal is kept and the checkout is not indexed. Repair it by restoring the
     committed `global.json` (e.g. `git checkout -- global.json`) or by deleting the checkout so it is
     re-cloned; the journal then retires itself;
   - once the checkout has **moved to another commit** (the cloning provider re-provisions a mismatched
     checkout as a whole fresh tree) or is gone, the journal is retired **without writing or deleting
     anything** in the checkout — even a file whose bytes happen to equal the neutralized form, or one at
     the journaled temp-file path, belongs to the new commit. If the
     journaled commit can no longer be confirmed (the checkout's `HEAD` is unreadable), it fails closed;
   - a submodule entry is restored only while that submodule is **still at its journaled commit**, is still
     the innermost submodule containing the file, and still resolves to the same git directory. A
     submodule that has moved to another commit, or is no longer populated and its `global.json` is gone,
     holds nothing of the neutralized tree: its entry is retired without writing anything, and the
     checkout's other entries are still restored. A submodule whose commit cannot be confirmed (its `HEAD` is
     unreadable, its `.git` now points at another git directory or outside the checkout's own git
     metadata, or its `.git` is gone while the `global.json` remains) fails closed like the checkout's own
     unreadable `HEAD`: nothing is written, the journal is kept and the checkout is not indexed. So does a
     checkout-owned entry whose `global.json` now lies inside a populated submodule;
   - a journal is replayed only when it is well formed and confined: it must be the journal of the checkout
     it names, that checkout must be on the checkout volume (the journal directory's parent), and it must
     list at least one entry, each a distinct `global.json` inside it (never under `.git`) whose journaled
     bytes match their checksum and whose recorded commit, timestamp and mode are valid. A submodule entry
     must name an absolute work tree inside the checkout that contains its `global.json`, a commit id, and
     an absolute git directory inside the checkout's git metadata; a version-`2` journal must carry at least
     one submodule entry, and only a version-`2` journal may. Before a checkout that is still at
     the journaled commit is restored, neither the `global.json`, nor the checkout directory, nor any
     directory between them and the checkout volume may be a symlink/junction (checked for every entry
     before any is written). A moved checkout's links belong to the new commit and never block retiring its
     journal. Anything else is logged and left for inspection, and one bad journal never stops the others
     from being replayed;
   - if the journal directory cannot be read (e.g. after a restart under another UID), the service cannot
     rule out a leftover journal, so the checkout is not indexed — an access failure is never read as "no
     journal".

   If a restore fails during a job (even a cancelled one), or a leftover journal cannot be replayed, the
   checkout is not indexed, the journal is kept, and the job is **requeued** (until the next start settles it as
   cancelled, see [Job lifecycle (#327)](#job-lifecycle-queued-means-admitted-in-this-run-issue-327)) with an `sdk_pin_restore_failed`
   diagnostic rather than recorded as a terminal failure. The checkout's state is the problem, not the commit,
   so it must not poison the identity: once the checkout is repaired, the next ensure retries. There is no
   background retry: the next attempt runs when the orchestrator **re-calls `POST /control/ensure`** for the
   same commit (`/control/status/{jobId}` shows the `queued` job and its diagnostic in the meantime). Like a
   transient clone failure, this is bounded by `SEXTANT_SERVICE_MAX_PROVISIONING_ATTEMPTS`. Once the attempts
   are used up the job settles to `failed`, still carrying `sdk_pin_restore_failed` next to
   `provisioning_attempts_exhausted`.
4. **Refusals.** Each failing pin is judged **on its own** (issue #171): a refused pin is reported with its
   own reason and never keeps another pin from being overridden, so a root pin is still overridden when a
   pin in a submodule is refused (that pin's projects then fail per project, below). A pin is left alone
   and reported as not overridden, with the reason, when:
   - the override is disabled;
   - hostfxr failed for a reason **other than a missing SDK version**. Only its "A compatible .NET SDK was
     not found" wording is overridden; the bare `0x8000809B` status is not enough, because hostfxr returns it
     for every resolution failure;
   - the pinned version is not a well-formed SDK version (`major.minor.patch` with a feature band of at
     least 100, e.g. `10.0.300`). hostfxr words a malformed `1.2.0` pin exactly like an absent band, so this
     keeps the override to pins that name a real SDK band;
   - the `global.json` lies outside the checkout, inside git metadata (`.git`, including an absorbed
     submodule's `.git/modules/…`), or is reached through a symlink/junction (including a symlinked checkout
     directory);
   - it cannot be read or parsed, it has no `sdk` section, or its `sdk` section pins no version;
   - the checkout's git `HEAD` commit cannot be read (e.g. a non-git directory placed by an external
     provisioner in `locate` mode). The journaled commit, not the file content, is what lets recovery tell
     the neutralized tree apart from a re-provisioned one that happens to hold the same bytes;
   - git cannot confirm the `global.json` is exactly its **committed** content. `HEAD` must resolve to that
     commit, and the file must be tracked, carry no assume-unchanged/skip-worktree flag, and have no staged
     or unstaged change. The exact bytes to be journaled must also equal, byte for byte, the commit's blob
     as stored or git's checkout rendering of it (eol/`ident`/`working-tree-encoding` conversion). A path
     that goes through a `filter` driver (e.g. LFS) must match the stored blob, because a driver's smudge
     output is the program's, not the blob's. The rendered alternative needs git 2.11 or later
     (`cat-file --filters`); an older git fails closed. This matters because `git status`
     can call an edit clean from cached stat data alone, and clean conversions such as `ident` are
     many-to-one, so hashing the bytes would not be proof. The rule covers an untracked or locally edited
     `global.json` in a `locate`-mode checkout. The journal therefore only ever holds the commit's content, and a
     same-commit recovery can only put the committed file back. git runs with inherited `GIT_*` variables
     dropped, replace refs ignored, repository discovery stopped at the checkout, literal pathspecs,
     `core.fsmonitor` off and optional locks off (it never rewrites `.git/index` or writes objects). If git
     is missing, times out, or refuses the checkout (e.g. its `safe.directory` ownership check), the pin is
     refused;
   - the pin is inside a populated submodule (a directory with its own `.git`, e.g. from #125's recursive
     checkout) and that submodule is not provably the one the checkout's commit pins. A submodule's file
     belongs to the **submodule's** repository (from the superproject it is simply untracked), so it is
     verified there, as above, at the submodule's own `HEAD` — but only after every enclosing submodule,
     outermost first, is shown by `git ls-tree` of its parent's verified commit to be a gitlink (mode
     `160000`) pinned to exactly that `HEAD`. Each submodule's git metadata must be the checkout's own —
     an embedded `.git` directory or an absorbed git dir under a `.git` directory inside the checkout
     (`.git/modules/…`), reached through no symlink/junction — so its `HEAD` describes that work tree and no
     other repository. A submodule checked out away from its gitlink, one whose `HEAD` cannot be read, one
     whose `.git` points elsewhere (another checkout, outside the checkout) or is a symlink, or a nested
     repository the commit does not record as a submodule is refused (e.g.
     `the submodule 'libs/sub' is checked out at <sha>, not the commit <gitlink> that <commit> pins for it`);
   - the journal cannot be written, or is laid out so recovery could never replay it: inside the checkout,
     or in a directory whose parent does not contain the checkout (the service always uses
     `<checkout-root>/.sextant-sdk-pin`);
   - neutralizing it still leaves no resolvable SDK (for example, a parent pin outside the checkout also
     fails). In that case it is restored at once.

Outcomes and diagnostics. All paths are checkout-relative, and every diagnostic names the repo-relative
`global.json`, the requested version and `rollForward`, and the installed SDK(s):

| Situation | Job status | Diagnostic `code` |
| --- | --- | --- |
| pin overridden, checkout loaded | `complete` (unless another coverage gap applies) | `sdk_pin_overridden` (warning; also the substituted SDK) |
| pin not overridden and the **whole** load failed SDK resolution | `failed` with a typed reason (requested vs installed, pin path, why not overridden) — never a bare exception message. This also applies when the load fails with an error that names no hostfxr function (e.g. every project came back empty) while a pin it depends on is known not to resolve; the reason then carries the load error too | `sdk_resolution_failed` (error) |
| pin not overridden, but only **some** solutions/projects are governed by it (#90-style isolation, e.g. a `tools/global.json` in one of several solutions, or a refused pin inside one submodule while the root pin is overridden) | `partial`; the reason names the pin | `sdk_resolution_failed` (warning) for the pin and for each project it kept from loading |
| a neutralized pin could not be restored (or a leftover journal could not be replayed, or its presence ruled out) | `queued` (requeued; HTTP 202 — re-call ensure to retry, before the next start settles it as cancelled; see [Job lifecycle (#327)](#job-lifecycle-queued-means-admitted-in-this-run-issue-327)), nothing indexed; `failed` once `SEXTANT_SERVICE_MAX_PROVISIONING_ATTEMPTS` is exhausted | `sdk_pin_restore_failed` (error) |

An overridden snapshot is **complete**, because the override restored full coverage, but it is never
silent:

- `GET /control/status/{jobId}` lists the `sdk_pin_overridden` diagnostic.
- The snapshot's durable `coverage` block (in ensure/status/resolve, query pages, local MCP
  `meta.snapshot.coverage`, and a local server's `get_index_status` `index.snapshot.coverage`) carries
  `sdk_pin_overrides: [{ global_json_path, requested_version, roll_forward, resolved_sdk_version, installed_sdks }]`.
- The ensure audit row's `detail` gains a suffix, e.g. `job_42;sdk_pin_overridden`. The suffixes are
  `;sdk_resolution_failed` and `;sdk_pin_restore_failed` for the other two outcomes.

**Identity and fingerprints stay deterministic.** The snapshot identity is computed from the request and
the service configuration before the worker runs, and does not read `global.json`.
`EvaluationFingerprint.Compute` does hash `global.json`, but it runs at index time, after the restore. It
therefore records the **committed** checkout's value, the same value a worker that has the pinned SDK would
record. The override needs no `AnalyzerVersion` bump.

**The override policy is part of the snapshot identity.** The toggle decides what a node publishes for a
pinned commit: `complete` with the substituted SDK, or `partial`/`failed` with the override off. An
already-published snapshot is never rebuilt, and a terminal `failed` job is reused as recorded. If the policy
were not in the identity, a commit ensured with the override off would therefore be silently reused after the
operator turned it on, and the other way round. So a node with `SEXTANT_SERVICE_SDK_PIN_OVERRIDE=false` folds
`sdkpin=strict` into every identity it computes and publishes, for the repository snapshot and its submodule
provider snapshots. Both the ensure request identity (`ServiceOptions.SdkPinIdentityComponent`) and the
worker's published identity (`SdkPinGuard.IdentityComponent`) derive it from that one toggle. A mismatch
still fails closed, as any worker/config identity mismatch does. Details:

- **Flipping the toggle (and restarting) re-indexes.** The next ensure of a commit gets a new identity and
  rebuilds it under the new policy. Flipping it back re-attaches to the earlier policy's snapshot or job
  without a rebuild.
- **The default policy (override on) folds nothing.** Its identities stay byte-identical to before #113, so
  enabling this costs no rebuild. The local CLI/daemon path, which never overrides a pin, is unchanged too, as
  are contribution identities and the remote-base addressing a local client uses (#108). That addressing
  assumes the peer's default policy, so an override-off peer's bases are not addressable. The client then
  falls back to a full local build.
- **The worker's installed SDK bands are not in the identity.** Neither is the clone credential. A commit
  that already failed SDK resolution on a node is not retried just because a new SDK band was installed there.
  Pushing a new commit, or an `AnalyzerVersion` bump, produces a new identity that is evaluated afresh.
- **Pre-#113 identities.** A job that failed on a worker from before this feature has the default (unfolded)
  identity. It is only re-evaluated because the same deploy also bumps `AnalyzerVersion`, to `4` for #125.
  Retrying failed identities after an environment change is tracked in #153.

**Operator options.** Install the pinned SDK band in the worker image, which makes the pin resolve so the
override never engages. Alternatively, have the repository relax `rollForward` (e.g. `latestFeature`). Set
`SEXTANT_SERVICE_SDK_PIN_OVERRIDE=false` to prefer an honest `failed`/`partial` over a substituted SDK. The
local CLI/daemon path is unaffected: it evaluates with the developer's own SDK and never rewrites
`global.json`.

#### Transient vs deterministic provisioning failures

Cloning is a **network** operation, so some failures are expected to recover on their own (a DNS blip, a
fetch timeout, a connection reset, a remote 5xx, a partially-received pack). Others are permanent for the
requested identity (the repository or commit genuinely does not exist, authentication is refused, or the
tree is not a git repository and carries no solution). The service classifies them so it never permanently
poisons a recoverable commit while still caching genuinely-hopeless ones:

- **Transient** — the failing ensure does **not** record a suppressing terminal result. The identity is
  requeued (until the next start settles it as cancelled, see [Job lifecycle (#327)](#job-lifecycle-queued-means-admitted-in-this-run-issue-327)), so the orchestrator's natural retry (re-calling `ensure` for the same commit) re-runs the
  worker. This is bounded by `SEXTANT_SERVICE_MAX_PROVISIONING_ATTEMPTS` (default `5`); once exhausted the
  job settles to terminal `failed`. Such an ensure returns **HTTP 202 Accepted** with a non-terminal
  (`queued`) status. `/control/status/{jobId}` shows the queued job and its diagnostics, but nothing
  re-runs it in the background: the next attempt happens when `ensure` is called again.
- **Deterministic** — the job records a terminal `unsupported`/`failed` as before, and every later ensure
  for that identity attaches the cached result **without** re-running the worker (so a hopeless request is
  not re-attempted on every delivery). This is byte-identical to the pre-existing behavior.

An unrecognized git error is treated as **transient** on purpose: a needless bounded retry is cheaper than
permanently poisoning a commit that would have recovered. The attempt counter is **job-wide** (it also
counts cancellation re-attempts and snapshot regenerations for the same identity), so it is a safety ceiling,
not an exact transient-retry budget.

A job the evaluation sandbox **aborted** (time or memory budget) is terminal `failed` and reused like a
deterministic failure, with one exception: once the node's budget policy differs from the one that aborted it,
the next ensure runs it again on the same job. See [Retrying an aborted job](#retrying-an-aborted-job).

> **Credential-rotation caveat.** `SEXTANT_SERVICE_CHECKOUT_TOKEN` is **not** part of the snapshot identity
> hash, so an `authentication failed` outcome is classified **deterministic** and cached terminal. Rotating
> the token alone will **not** revive that cached job — the token is not in the identity, so the ensure
> re-attaches the terminal result. Advance the branch to a new commit (new identity) to retry with the new
> token. (Folding the token into the identity is deliberately avoided so a token rotation does not
> needlessly fork the snapshot lineage.)

Set `SEXTANT_SERVICE_CHECKOUT_TOKEN` to clone a **private** `https` repository. The token reaches git **only
through the child process's environment**: `GIT_CONFIG_COUNT` / `GIT_CONFIG_KEY_n` / `GIT_CONFIG_VALUE_n`
carry an `http.https://<repository-host>/.extraheader` entry (`AUTHORIZATION: basic` over
`x-access-token:<token>`, preceded by an empty entry that resets any inherited header), **scoped to the
repository's own host** (scheme + host + port). It is therefore never on git's argv, never written to any git
config file (`.git/config`, `.git/modules/**/config`), never in a fetch record, and is redacted — raw and
base64 forms — from every log line and exception. Every service git invocation also resets credential
helpers and askpass (`credential.helper=` / `core.askPass=` through the same channel) and disables implicit
submodule recursion, so a host-level credential helper can neither supply nor **store** a credential for a
service fetch. **Behavior change (#125):** before this, a host credential helper could silently authenticate
a clone; now only `SEXTANT_SERVICE_CHECKOUT_TOKEN` does. Git (and anything it launches — transports,
filters, hooks) never inherits the service's own `SEXTANT_*` variables (including the raw token and the
control/query tokens) or any other variable whose value contains the token. Clone mode requires git ≥ 2.31 — even without a token, since the helper/askpass reset travels the same way (it is
probed once; an older git fails the provisioning closed rather than fetching without its hardening). Public
repositories (and non-`https` remotes) need no token. The header can only be scoped to a plain DNS host name,
so for an `https` remote whose host is not one (an `_`, a trailing `.`, an IPv6 literal) the token is **not
sent** and a warning says so (the fetch proceeds anonymously). A credential embedded directly in the
`repository_remote_url` (any userinfo) is **refused** — supply credentials only via the token.

**Scrub + verify before publish (fail closed).** After the tree (and its submodules) is provisioned, every
git dir in the staged checkout — the top-level `.git`, every absorbed `.git/modules/**` dir, and any embedded
submodule `.git` or gitfile (discovered by walking the work tree, not from recorded paths) — has its
`FETCH_HEAD` removed, and every remaining non-object file (config, refs, logs,
packed-refs, hooks, markers, …) is scanned for the raw, base64 and basic-credential forms of the token. A hit
**fails the provisioning closed**: the staged tree is discarded and nothing is published.

> **Security note.** `clone` mode performs **outbound git fetches** to the repositories it is asked to
> ensure and stores their checkouts on the persistent volume as a cache. The commit id is validated as a
> git object id (never an arbitrary ref/option) and the checked-out `HEAD` is verified against the request
> before indexing; git helper transports are blocked (`GIT_ALLOW_PROTOCOL`; submodules are further limited
> to `https`) and prompting is disabled. The token lives only in the git child's **environment** (not
> persisted, not logged, not on argv), so it is visible only to a process that can already read the service
> process's environment — treat the service host as trusted. **Redirects are disabled for every fetch that
> carries the token** (`http.followRedirects=false`, set both globally and for the exact fetch URL, so an inherited
> URL-scoped `followRedirects=true` cannot win git's most-specific-URL match): git copies `http.extraheader` onto every request,
> including the requests it rebases onto a redirect target after following one, so a redirect on the
> repository host (a path an untrusted `.gitmodules` can choose) would otherwise hand the token to another
> host. An authenticated repository or same-host submodule reachable only through a redirect (e.g. a renamed
> repository) therefore fails **deterministically** (`The requested URL returned error: 301`) — update the
> URL. Anonymous fetches keep git's default redirect policy. Host-level git configuration (system/global
> config, an inherited `GIT_CONFIG_COUNT` block) is **operator-trusted** and still honoured — CA bundles,
> proxies, `url.<base>.insteadOf` mirrors — so it is part of the trusted host: an `insteadOf` there can change
> where a URL is fetched from; the token header is matched against the URL *after* that rewrite, so it is
> still only ever sent to the repository's own host (a mirror on another host is fetched without it).
> Prefer `locate` for nodes that must not reach
> the network; scope network egress and the control token appropriately when enabling `clone`. Any value
> other than `locate`/`clone` **fails startup** (fail-closed).

The **wire format is snake_case** (`ServiceJson.Options` = `SnakeCaseLower` + ignore-null, matching the
rest of Sextant's JSON). Response bodies are serialized with `ServiceJson.Options` explicitly; request
bodies bind through a matching `Http.Json.JsonOptions` registration so control-plane bodies like
`{ "repository_remote_url": ... }` bind to the contract records.

## HTTP surface — control vs query planes

The host deliberately **separates control endpoints from query endpoints**, and health from readiness:

| Endpoint | Plane | Auth | Meaning |
| --- | --- | --- | --- |
| `GET /health` | — | open | Service **AVAILABILITY**: the process is up and the catalog is reachable. |
| `GET /ready` | — | open | Worker **CAPACITY**: `503` when this node has no worker (query-only), so an operator can tell "up" from "can index". |
| `POST /control/ensure` | control | control token | Idempotent ensure-snapshot (criterion 1). Accepts an optional monotonic `branch_head_sequence` for forward-only branch-head advance (Phase 14, issue #84), **or** an `expected_head_commit` head CAS, plus `forced` and `branch_update` (see [Branch-pointer guards](#branch-pointer-guards-head-cas-branch_update-none-retire-svc-67)); the result carries `branch_advanced`. A branch-moving ensure admitted to the branch-intent log returns its `admission_id`, which `/control/refresh-status/{admission_id}` resolves as `kind: ensure`; the 503 response also includes the candidate id when durable admission may still be completing. Blocks until terminal (`200`; `202` when transient-requeued, until the next start settles it as cancelled, see [Job lifecycle (#327)](#job-lifecycle-queued-means-admitted-in-this-run-issue-327)) unless `?wait=false`. When its queued admission is durable but the write is still waiting for the writer after `CONTROL_WRITE_WAIT_SECONDS`, it returns `202 {"job_id":<integer>,"identity_hash":…,"status":"queued","attached":…}` with the id the job is (or will be) registered under, which `/control/status/{job_id}` resolves at once (issue #158, see [Queued control writes](#queued-control-writes-issue-158)). If SQLite prevents durable admission for the full bound, it returns `503 {"status":"unavailable"}` instead; the service-owned ensure remains active and may still persist and finish after the response. A caller disconnect/timeout **never** cancels production. A repository URL the [repository URL policy](#repository-url-policy-svc-5) refuses, both branch guards together (`conflicting_branch_guards`) or an unknown `branch_update` (`invalid_branch_update`) is `400 {"status":"rejected","reason":"<code>"}` before any job exists (audited `ensure`/`denied`). A user caller (`act=user` assertion) may ensure only a repository it can read: otherwise `403 {"status":"rejected","reason":"not_granted"}` (SVC-4), whatever the body asks. A user caller's ensure is then bounded (SX-6d, see [User callers on the control plane](#user-callers-on-the-control-plane-issue-193)): `default_branch: true`, any `branch_head_sequence`, or a non-refresh advance with no `expected_head_commit` or any advance with no `branch_name` is `400` (`default_branch_not_allowed`, `branch_head_sequence_not_allowed`, `branch_guard_required`, `branch_required`). |
| `POST /control/contribute` | control | control **or** contribute token | Ingest a client/CI semantic contribution (Phase 16); the least-privilege contribute token authorizes this endpoint only. |
| `GET /control/status/{jobId}` | control | control token | Job status + per-project diagnostics (criterion 5) + checkout `coverage` (#119) + phase `timings` (#267, see [Job phase timings](#observability-criterion-5)). For a user caller, a job on a repository it cannot read is the same `404` as an unknown id (SVC-4). |
| `GET /control/resolve` | control | control token | Resolve a repository branch (`?branch=`, else the default) to its current published snapshot (+ its `coverage`, #119), plus `commit_sha`, the resolved `branch` name, `is_default` and `head_sequence` (SVC-7; a null `commit_sha`/`head_sequence` is omitted), and `current_identity_hash` + `identity_current`: whether the snapshot is what an ensure of its commit would build on this node now (both omitted when there is no `commit_sha` or the head is a contribution; see [Identity currency](#branch-pointer-guards-head-cas-branch_update-none-retire-svc-67)). For a user caller, a repository it cannot read is the same bare `404` as an absent one (SVC-4). |
| `POST /control/branches/retire` | control | control token | Delete a branch pointer (`{repository, branch, expected_head_commit?}`, SVC-6); its snapshots stay for retention. The service's idle-branch rule retires idle non-default branches through the same path (issue #299, see [Maintenance loop](#maintenance-loop-idle-branch-retirement--scheduled-retention-issue-299)). When branch-intent ordering is active, an admitted retirement returns `admission_id` on its `200` or `202` response; poll `/control/refresh-status/{admission_id}` for `kind: retire`. `200 {"retired":true}`, or `{"retired":false}` for a missing branch (idempotent). The default branch or a head-CAS mismatch is `409 {"status":"rejected","reason":"default_branch"\|"head_mismatch"}`; a refused URL or blank branch is `400`. When the retirement has not applied within `CONTROL_WRITE_WAIT_SECONDS` (a production holds the writer), the answer is `202 {"status":"accepted"}`: it applies once the writer frees, with both guards evaluated then (issue #158, see [Queued control writes](#queued-control-writes-issue-158)). A `503 {"status":"unavailable","admission_id":…}` includes the candidate id; if the admission was committed or finishes committing, it resolves via `/control/refresh-status/{admission_id}`, otherwise it is `unknown`. A refusal before admission has no id. Audited `retire`. A user caller is refused with `403 {"error":"caller_not_allowed"}` (issue #193, see [User callers on the control plane](#user-callers-on-the-control-plane-issue-193)). |
| `GET /control/queue` | control | control token | Operator-only, paged listing (`repository`, `branch`, `offset`, `limit`) of unfinished branch intents, durable queued ensures (including `branch_update: none`), queued/running jobs and the running production. Entries include repository, branch, kind, commit, admission/job id, state, admission time, branch-update mode, lane, attempts and last error; the response also has repository/kind summary counts. |
| `POST /control/queue/cancel` | control | control token | Operator-only cancellation (`{repository, branch?, admission_id?, job_id?, include_running?:false}`). A catalog transaction independent of the writer gate settles matching intents and unstarted jobs, removes their queued ensure and refresh rows, and preserves jobs with other waiters. Running jobs continue unless the operator requests cooperative cancellation with `include_running: true`. The response carries counts, cancelled ids and skipped ids/reasons and is audited as `cancel`. |
| `POST /control/retention` | control | control token | Run the service-owned retention/GC pass (`?execute=true` to apply, `?seconds=N` for a longer budget up to `SEXTANT_SERVICE_RETENTION_PASS_SECONDS`; default 10 s, or 60 s for a dry run, which holds no writer). A user caller is refused (`403 caller_not_allowed`). |
| `PUT`/`DELETE`/`GET /control/grants/self` | control | control token + `act=user` assertion | The caller's own repository grants (see [Repository grants](#repository-grants-and-visibility-svc-4)). |
| `PUT`/`DELETE /control/grants/tenant` | control | control token + `act=application` assertion | The tenant-wide repository grants. |
| `GET /control/grants?scope=tenant` | control | control token + `act=application` assertion | The tenant's distinct reconcile targets, with counts and no user ids. |
| `GET /control/metrics` | control | control token | Observability snapshot (criterion 5), including per-phase `phase_latency` (#267); `?format=prometheus` for text exposition, else JSON. `write_lock` (`sextant_write_lock_*` in Prometheus) reports `holds_total`, `holds_over_threshold`, the `longest_hold_ms`/`_owner`/`_at_unix_ms`, `waits_over_threshold`, `longest_wait_ms`/`_owner` and `threshold_ms` of the catalog write lock (issue #342), plus `waiting_writers` (in-process writers currently waiting), `yields_to_waiters` and `yield_timeouts` (index transactions that paused for a waiter, and how many hit the cap; #344). A user caller is refused (`403 caller_not_allowed`). |
| `GET /control/audit` | control | control token | Durable audit log (criterion 5); optional `action`/`repository`/`limit` filters. **Operator-only**: a user caller is refused (`403 caller_not_allowed`). |
| `GET /control/pilot` | control | control token | Pilot-readiness gate (criterion 7); `?workload=trusted\|untrusted&hard_isolation=&recent_backup=`. A user caller is refused (`403 caller_not_allowed`). |
| `POST /control/backup` | control | control token | Write a consistent catalog + artifact backup to `?dir=` (criterion 6). A user caller is refused (`403 caller_not_allowed`). |
| `GET /query/snapshots/{identityHash}/symbols` | query | query token (or delegate token + caller assertion) | One immutable page of a snapshot's symbols, cursor-paged (federation, issue #51). |
| `POST /mcp` | query | query token (or delegate token; `tools/call` needs a caller assertion) | Authenticated HTTP MCP semantic queries (criterion 4). |

A null query token allows anonymous reads (single-node development). The control plane has no such default:
the service refuses to start without a control token unless `SEXTANT_SERVICE_INSECURE_OPEN_CONTROL_PLANE=true`
explicitly opens it, with a loud startup warning (SX-6d). Token checks are constant-time. Query
reads use a connection **independent** of the service writer (Phase-9 WAL supports concurrent readers), so
a low-latency query never blocks behind a running index. Control-plane **reads** — `/control/status`,
`/control/resolve` (and its coverage), metrics, audit — do the same (issue #148), so they answer promptly
for the whole duration of a long index.

### Repository selection on `/mcp`

A catalog can hold several repositories. An `/mcp` read names the one it wants either per call, in the
reserved `repository` tool argument, or per connection, in the `X-Sextant-Repository` request header (its
remote URL). The host always honors both, whether or not a read policy is configured. The read then pins
that repository's default-branch snapshot, or a named branch's snapshot when the call also sends the
reserved `branch` argument:

| Request | `REQUIRE_REPOSITORY_SELECTION=false` (default) | `REQUIRE_REPOSITORY_SELECTION=true` |
| --- | --- | --- |
| Names an indexed repository | That repository's default-branch snapshot (subject to the read policy, when one is set) | Same |
| Names a repository and a `branch` | The complete snapshot that branch's pointer targets (branch names match exactly) | Same |
| Names a repository (or branch) with no complete snapshot | Nothing, as a `repository_not_found` tool error (`isError: true`): an actionable message under an open read, the uniform not-found (below) under an enforced read policy. Never widened to other repositories or branches | Same |
| Names a `branch` but no repository | `meta.error.code = repository_required`, with no results | Same |
| Names nothing (or only blank values) | The unselected default: the only repository of a single-repository catalog, or **every** repository of a multi-repository catalog | `meta.error.code = repository_required`, with no results |

The `repository_required` error is an MCP tool error (`isError: true`) and names no catalog repository: for a
request without a verified caller it depends only on the request, so it reveals nothing about what the catalog
holds. For a verified caller its message also lists the repositories that caller's own grants make visible (the
`list_repositories` set, as `owner/repo`), so an agent can retry at once. The default keeps a caller that names no repository (for example a legacy
gateway using the plain query token) working unchanged; turn the requirement on once every caller selects
one. The local stdio MCP server has no header, advertises no reserved arguments, and never requires a
selection.

The **uniform not-found** is the one answer an enforced read policy gives to every read it cannot serve: a
repository the caller may not read, one that does not exist, a branch with no complete snapshot, or an
unprovisioned service. It is a `repository_not_found` tool error (`isError: true`) with one fixed message that
says what to pass instead (a repository you can read, as listed by `list_repositories`, and no `branch` for the
default branch). Every case gets the same code and the same bytes (only `queried_at` differs), and it echoes
nothing the request named, so it is not an existence oracle; what Phase 17 forbids is a distinct denial code. It
is an error, not an empty result, so an agent never reads "you cannot read this" as "no matches" (issue #163).

#### Reserved tool arguments (SVC-2)

A client that forwards tool arguments verbatim over one pooled connection with only static headers selects
per call through two reserved arguments. The service adds them in MCP request filters on its stateless
`/mcp` (`ToolSelectionFilters`); the tools themselves are unchanged.

- **`tools/list`** advertises two string arguments, `repository` and `branch`, on every
  repository-scoped remote tool (every tool on the remote allowlist except `list_repositories`, which reads no
  index). The
  `repository` description says "Optional" only when omitting it can read something: with
  `REQUIRE_REPOSITORY_SELECTION` on it says "Required", and with delegate tokens configured it states the one case
  in which a verified caller may omit it (implicit selection, below). A tool that already declares an
  argument of the same name keeps its own and is advertised only the other one (no remote tool does
  today).
- **`tools/call`** removes the reserved arguments before the tool binds its own, so a tool never sees them.
  `repository` accepts `https://{host}/{owner}/{repo}[.git]`, `{host}/{owner}/{repo}`, or `{owner}/{repo}`
  when `REPOSITORY_HOSTS` lists exactly one host besides `*`. It must pass the same URL policy as
  `/control/ensure` (`REPOSITORY_HOSTS`/`REPOSITORY_OWNERS`) and is canonicalized with it before selecting.
  A JSON `null` or blank value counts as absent.
- **Precedence:** the `repository` argument wins over the header. When both are sent and name different
  repositories (compared canonically, so `https://github.com/Acme/Widgets.git` and `acme/widgets` are the
  same), the call fails with the tool error `selector_conflict`. A reserved argument that is not a string, or
  a repository the URL policy refuses, fails with `invalid_selector` (the message carries only the policy's
  reason code, never the value). A `branch` argument works with a header-selected repository.

The filter errors are MCP tool errors (`isError: true`) whose text is the usual JSON error envelope
(`meta.error.code`). The selection of each call is kept in the request's `HttpContext.Items`
(`ToolCallSelection`), where later per-call checks can reuse it.

### Agent-sized output on `/mcp`

The remote tools answer an agent, so every response is shaped to fit its context:

- **Eight tools.** `/mcp` lists only the tools agents call (`ServiceApp.RemoteQueryTools`, S12): `find_symbol`,
  `find_references`, `get_call_hierarchy`, `get_implementors`, `get_type_hierarchy`, `get_type_members`,
  `get_file_symbols` and `list_repositories`. The other index tools (`get_index_status`, `semantic_search`,
  `get_api_surface`, …) stay on the local stdio server only, and nothing the remote surface sends names them:
  descriptions, the `initialize` instructions, warnings, errors and size-cut messages point only at the eight.
  `project_id`, `include_projects` and `project:` scopes take the `project_id` that `find_symbol`,
  `get_file_symbols` and `get_type_members` print (`in_project_id` on a `find_references` row).
  `RemoteToolSurfaceGuardTests` pins the list and the texts through the real host, and scans every string
  constant and literal on the remote path. A tool added later is never exposed by default. `RemoteQueryTools`
  is the one list: the selection filter and every test of the surface read it, so adding or dropping a remote
  tool is a one-line change there (plus this list and [MCP tools](mcp-tools.md)). The guard already holds calls
  for the measured candidates (`get_type_dependents`, `semantic_search`, `find_by_attribute`,
  `find_unreferenced`), which run only while the tool is listed.
- **Paging.** Every tool that can return an unbounded list takes `limit` (default 50, max 200) and `cursor`,
  and reports `meta.total` and `meta.next_cursor` (see [Paged results](mcp-tools.md#paged-results)). A
  truncated first page leads with a `summary` (counts per project, file or kind) before `results`. A cursor
  is bound to the tool, its query arguments and the served snapshot (so its repository and branch): reused
  anywhere else, or after the branch has moved, it fails with `meta.error.code = invalid_cursor`. `limit` and
  `include_source` change no row, so they are not bound.
- **Paths.** Every path in a response is repository-relative (`src/App/Foo.cs`); the worker's checkout
  directory never appears (#145). A path outside every checkout (a package's source file) is reduced to its file
  name, including where it keys a summary count. Path inputs (`file_path`,
  `file:` and `solution:` scopes) take the same relative form, and an absolute path is refused with
  `invalid_argument` (the message does not echo the path). `RemoteOutputFilter` (the innermost `tools/call`
  filter) applies this as a post-pass, so the
  local stdio server keeps its absolute paths.
- **Lean `meta.snapshot`.** Each response carries only `{repository, branch, commit, coverage, warning?}`
  (the 12-character commit; `warning` only when the answer may be incomplete: partial coverage, an incompatible
  indexer, or a dirty working tree), plus `repository_selection` when the caller named no repository and the
  service chose it: `implicit` for its one visible repository, `inferred` for the one visible repository that holds
  the call's symbol or path (repository inference, below). A tool error carries the same lean block. The coverage
  record is in `/control/resolve`, and the full provenance in a local server's `get_index_status`
  `index.snapshot`. A
  partial-coverage warning counts what is missing and names no project or tool, in at most 160 characters
  (`RemoteResponsePresenter.MaxPartialWarningChars`): `Partial index: ` + counted gaps (first `the time budget
  left N of T projects not fully indexed`, see "The time budget" below; then `N of T projects did
  not load`/`did not compile`/`did not load or compile`, `U of D submodules were not checked out`, `S configured
  solution(s) could not be used`, `E part(s) of the checkout could not be scanned`; a gap that does not fit is
  folded into `, and other gaps`) + `, so results may be incomplete.` A partial record that counts no gap gets
  `Partial index: some projects or submodules were not indexed, so results may be incomplete.`
  `coverage.notes` (stray project files, restore problems) never produce a warning.
- **Server `instructions`.** `initialize` returns a short instruction string telling the agent to pass
  `repository` and to page with `next_cursor`. A gateway that does not forward server instructions, or a client
  that drops them (Copilot CLI keeps them only for an allowlisted server), loses only this hint: the tool
  descriptions stand alone, and the `repository` argument reads `Required: owner/repo` (or
  `Required: host/owner/repo` with several allow-listed hosts) when `REQUIRE_REPOSITORY_SELECTION` is on, and
  `Required unless exactly one is granted: owner/repo` when delegate tokens are configured (a verified caller that
  can read exactly one repository may omit it; see implicit selection below).
- **Compact `tools/list`.** Descriptions are one or two short sentences, the reserved `repository` argument is
  one short line and `branch` carries no description (omitted, it reads the default branch), and an optional
  argument is advertised as its plain type (no
  `["T","null"]` union, no `default: null`; an explicit JSON `null` still means "omitted").

### Caller assertions (SVC-3)

A gateway that serves many callers over one pooled connection authenticates with a **delegate token**
(`SEXTANT_SERVICE_DELEGATE_TOKENS`) and names the caller of each request in a signed **caller assertion**:
a compact HS256 JWS in the `SEXTANT_SERVICE_CALLER_HEADER` header (default `X-ProcessStack-Caller`). The
signing keys are `SEXTANT_SERVICE_CALLER_KEYS`, and each key belongs to exactly one tenant.

**The assertion.** The JOSE header is `{"alg":"HS256","typ":"JWT","kid":"<kid>"}` (`typ` may be omitted).
The header parameters `jku`, `jwk`, `x5u`, `x5c` and `crit` are refused. The payload carries:

| Claim | Meaning |
| --- | --- |
| `iss` | Issuer; checked against `CALLER_ISSUERS` when set |
| `aud` | Must equal `CALLER_AUDIENCE` (a string, or an array containing it) |
| `tid` | Tenant id; **must equal the tenant of the signing `kid`** |
| `tslug` | Tenant slug (recorded) |
| `act` | `user` or `application` |
| `idp`, `sub` | For `act=user` only: the identity provider and the full subject. `idp=processstack` needs a `sub` with no `:`; any other `idp` needs `{idp}:{connectionInstanceId}:{peerId}` |
| `app`, `cid`, `via` | Calling app, connection and surface (`via` is `mcp-surface` or `activity`). ProcessStack sets `app` to the application's id, not its slug |
| `dep` | Optional deployment id, sent only when the calling run is bound to a deployment (recorded). When present it must be a non-empty string |
| `run` | Optional run id |
| `jti`, `iat`, `nbf`, `exp` | Assertion id and times: 60 s skew, at most 300 s from `iat` to `exp` |

A verified `act=user` assertion also needs its `idp` in `CALLER_IDPS`, and, when `CALLER_APPS` is set,
every assertion needs its `app` in it. Because `app` carries the application's id, `CALLER_APPS` lists
application ids, never slugs.

**Where an assertion is accepted.**

| Request | Bearer | Assertion |
| --- | --- | --- |
| `/mcp` discovery (`initialize`, `ping`, `tools/list`, notifications) | delegate | Optional, so a pooled client connects and lists tools once; verified when present |
| `/mcp` `tools/call` | delegate | Required: without one the call is the tool error `caller_required`; a caller refused by `CALLER_IDPS`/`CALLER_APPS` is the tool error `caller_not_allowed` |
| `/query/*` | delegate | Required: `401 {"error":"caller_required"}` |
| `/mcp`, `/query/*` | query token, read-policy principal, or an open plane | Refused: `401 {"error":"assertion_not_allowed"}` |
| `/control/*` except `/control/contribute` | control | Optional; when present it must verify, and the audit actor becomes the caller. A verified user caller reaches only ensure, status, resolve and the grant routes ([below](#user-callers-on-the-control-plane-issue-193)) |
| `/control/contribute` | control or contribute | Refused: `401 {"error":"assertion_not_allowed"}` |

An assertion that fails verification is `401 {"error":"invalid_caller_assertion"}` with
`WWW-Authenticate: Bearer error="invalid_token"`; a caller refused by the idp or app allow-list is
`403 {"error":"caller_not_allowed"}`. Sending the header more than once counts as a failed verification.
With no `CALLER_KEYS`, an assertion on `/control/*` is `assertion_not_allowed`. Each refusal logs one warning
(category `Sextant.Service.Host.CallerAssertion`) with the reason code, the `kid` and the `jti`, and never
the assertion, another claim or a token.

**What a caller may read.** A verified caller must name its repository (as if
`REQUIRE_REPOSITORY_SELECTION` were on for that request), unless implicit selection or repository inference picks
it (below). A
delegate read is decided by the caller's [repository grants](#repository-grants-and-visibility-svc-4): a
repository the caller holds no grant for gets the uniform not-found, and a delegate snapshot-page request for
it is the uniform `404`. A delegate token therefore opens nothing on its own. A request without a delegate
token is unchanged.

**Audit.** A control call that carries a verified assertion is audited as `HashActor("{tid}/{sub}")` for a
user caller or `HashActor("{tid}/app:{app}")` for an application caller, instead of its bearer. Its audit
detail gains the suffix `;idp=…;kid=…;via=…;cid=…;dep=…;jti=…` (SVC-4). Each value is written only when it is
at most 64 characters of `[A-Za-z0-9._:-]`, else as `-`; an application caller has `idp=-`, and an assertion
without `dep` has `dep=-`.

### Repository grants and visibility (SVC-4)

A **grant** makes a repository visible to a caller. Grants live in the catalog (`repository_grants`,
migration `024`), keyed by `(tenant, principal, repository, branch)`:

- **Principal:** the full, exact `sub` of an `act=user` caller, or `'*'` for a tenant-wide grant. The
  principal and tenant come **only** from the verified assertion. A body or query that names one (`tenant_id`,
  `tid`, `principal`, `sub`, `user`, `user_id`, …) is refused with `400 principal_in_body`.
- **Repository:** the canonical `https://{host}/{owner}/{repo}` key, with the first-submitted spelling kept
  for reconcile.
- **Branch:** `''` for the repository's default branch.

**Visibility is repository-level.** A user caller sees a repository when it holds a grant of its own on it
or its tenant holds a `'*'` grant. An application caller sees only the tenant's `'*'` grants. Every indexed
branch of a visible repository is readable; the grant's branch only drives indexing and reconcile. The same
`sub` under another tenant's key sees nothing. Visibility is read once per HTTP request and never cached
across requests, so a revocation takes effect on the next call.

**Tenant-wide grants are leased (issue #179).** A `'*'` grant authorizes reads only while its last write
(`updated_at`, refreshed by every `PUT /control/grants/tenant`, which the application's reconcile repeats) is
within `SEXTANT_SERVICE_TENANT_GRANT_LEASE_HOURS` (default `0` = **disabled**, grants never lapse; anything other than
a whole number `0`-`8760` fails startup). **Rollout order:** (1) deploy an application whose nightly reconcile re-PUTs
every tenant grant; (2) confirm renewals (`updated_at` advancing nightly for every tenant grant); (3) only then set the
lease, recommended at least 168 hours (7 days) so a multi-day outage of the app's scheduler does not cut reads. Enabling
it earlier would lapse every grant not written within the window and deny reads. At startup the service logs the
effective lease and, when enabled, a WARNING with the count of tenant grants already older than it. A lapsed grant is ignored at read time on every surface (reads,
`list_repositories`, implicit selection, repository inference, snapshot pages), so a tenant whose application
deployment was deleted stops authorizing reads without any platform hook; a re-PUT renews it. The row is not
deleted, and `GET /control/grants?scope=tenant` still lists it as a reconcile target. Keep the lease comfortably
longer than the app's reconcile interval (nightly). Per-user grants are not leased. No migration: the lease
reuses `updated_at`.

- `GET /control/grants?scope=tenant` lists lapsed grants on purpose: they are the reconcile targets, and the
  application renews one by re-PUTting it (until then reads through it are denied).
- Lapsed grants still count toward `MAX_GRANTS_PER_TENANT` (deliberately unchanged); the application should DELETE
  grants it no longer wants.
- A grant whose `updated_at` is in the future (the service clock rolled back) is treated as written now, so it
  lapses one lease after the current time and never outlives the lease.

Trust model (issue #181): grants are the read boundary and are bound to the asserted `tid`, so another tenant
cannot read by naming a repository, even though content-addressed snapshots are shared. Only `act=application`
creates tenant grants; a user's self grant is bound to the asserted `sub`. The service does not check that a
user can reach the repository on GitHub: that check belongs to the app at watch time, and within a tenant a self
grant for a connection-visible repository is trusted. Once visible, every indexed branch is readable. Once a
request has a verified caller:

- **Reads:** a delegate read of a repository the caller cannot see is indistinguishable from a repository that
  does not exist.
- **Cross-repository tools** list only consumer repositories the caller can see.
- **Implicit selection:** a delegate read that names neither a repository nor a branch reads the caller's
  **one** visible repository with a complete default-branch snapshot, and says so: `meta.snapshot.repository`
  names it and `meta.snapshot.repository_selection` is `implicit`. With none, it fails with
  `repository_required` (`isError: true`), whose message lists the caller's visible repositories. With several,
  repository inference (next) may still pick one.
- **Repository inference:** when a caller can read several such repositories (at most 25), a call of
  `find_symbol`, `find_references`, `get_call_hierarchy`, `get_implementors`, `get_type_hierarchy`,
  `get_type_members` or `get_file_symbols` that names neither a repository nor a branch is looked up in each of
  them, with the tool's own argument read exactly as the tool reads it (`RepositoryInferenceFilter`, a `tools/call`
  filter right after the SVC-2 selection filter). If exactly one holds the symbol (or path), the call reads it and
  `meta.snapshot.repository_selection` is `inferred`; a repository holding the name as written outranks one holding
  only its trailing name. If several hold it, the call is `repository_required` listing only those. If none does,
  it is the `repository_required` above. A caller that can read more than 25 is not inferred and no repository is
  looked up: the decision is a count, not a choice of 25, so the call is always the `repository_required` above
  (its first 20 repositories by name, then how many more). Fuzzy `find_symbol` uses the same scoped FTS query,
  result limit and kind filter as the tool: one repository with matches is inferred; several require explicit
  selection regardless of relevance ranking. A `find_symbol` narrowed by `project_id` or a
  `scope` other than `all`, and an absolute path, are not inferred. **It never widens access:** the candidates are
  only the caller's own visible repositories (`SnapshotService.ListSelectableRepositories`); each lookup is a read
  through the request's own authorizer (`DatabaseProvider.ProbeRepositories`), so a repository the caller could not
  read by naming it is skipped before anything in it is looked at; the inferred read is then authorized again like
  any named read; and the error names only repositories that passed both. A repository the caller cannot read is
  never chosen or named, even when it alone holds the symbol: the call reads exactly like one for a symbol no
  repository holds. Each lookup is a few indexed queries per repository, so an inferred call costs roughly one
  extra symbol lookup per readable repository.
- **`/control/ensure`** by a user caller needs the repository to be visible, otherwise `403 not_granted`
  (audited `ensure`/`denied`), and its body is then bounded (SX-6d, see
  [User callers on the control plane](#user-callers-on-the-control-plane-issue-193)). An application caller
  (a trigger) and an assertion-less call are unchanged.
- **`/control/status/{jobId}`** by a user caller is `404` for a job on a repository it cannot see.
- **`/control/resolve`** by a user caller is the same bare `404` as an absent repository when it cannot see
  the repository (checked before the branch is resolved). An application caller and an assertion-less call
  are unchanged.
- **Every other control route** (retire, retention, backup, metrics, audit, pilot) refuses a user caller with
  `403 caller_not_allowed`, whatever it can see ([issue #193](#user-callers-on-the-control-plane-issue-193)).
- **Failures fail closed:** if the grant catalog cannot be read, the read fails (a tool error or a `5xx`)
  rather than reading as allowed. A grant write, or a user's `not_granted` or SX-6d bound ensure refusal, that cannot be
  recorded (the service lost its writer lease or is stopping) is `503 unavailable` and writes nothing.

**Routes.** Every route needs the control token **and** a verified assertion with the stated `act`.

| Route | `act` | Request | Response |
| --- | --- | --- | --- |
| `PUT /control/grants/self` | user | `{repository, branch?}` | `200 {grant:{repository, branch, source, created_at}, created}` |
| `DELETE /control/grants/self?repository=&branch=` | user | `branch` omitted = the default-branch grant; `branch=*` = every branch | `200 {deleted: n}` |
| `GET /control/grants/self` | user | — | `{grants:[{repository, branch, source, created_at, status}], result_count}` |
| `PUT /control/grants/tenant` | application | `{repository, branch?}` | As for self, principal `'*'` |
| `DELETE /control/grants/tenant?repository=&branch=` | application | As for self | `200 {deleted: n}` |
| `GET /control/grants?scope=tenant` | application | — | `{targets:[{repository, branch, sources, watchers}], result_count}`: the distinct targets to keep indexed, with counts and **no user ids** |

- **`status`** is `{resolved_branch?, snapshot_status, commit_sha?, published_at?, identity_hash?}`.
  `snapshot_status` is `complete`, `partial`, `pending` (an ensure is queued or running), `no_supported_code` (the
  branch's most recent finished ensure was `unsupported` because the commit contains no solution (.sln/.slnx) file;
  `resolved_branch` and `commit_sha` are that job's, #353) or `missing` (never indexed, or the last attempt failed).
- **Re-PUT:** re-PUT of an existing grant returns `created: false` and keeps its first spelling and source.

**Refusals:**
- **401:** no verified caller is `401 {"error":"caller_required"}`.
- **403, wrong actor:** `403 {"status":"rejected","reason":"wrong_actor"}`.
- **403, `sub` of `*`:** a user whose `sub` is `*` gets `403 {"error":"caller_not_allowed"}`.
- **400, malformed request:** `invalid_body` (not a JSON object of at most 16 KiB with a string `repository`, or a repeated DELETE parameter), `branch_not_allowed`, `invalid_scope`, or a [URL policy](#repository-url-policy-svc-5) code. A DELETE is accepted for a host or owner no longer on the allow-list, so an old grant can always be revoked.
- **409, limit:** `409 grant_limit` at `MAX_GRANTS_PER_PRINCIPAL` or `MAX_GRANTS_PER_TENANT`.
- **503:** returned when the service cannot record the write (lost writer lease, shutdown).

Every PUT and DELETE, accepted or refused, is audited as action `grant` with a detail like
`put_self;created` or `delete_tenant;deleted_2`; the `GET` routes are not audited.

**`list_repositories`** is an MCP tool on the service `/mcp` only. For the verified caller it returns
`{repositories:[{repository, sources, branches:[{branch, is_default, status, commit_sha?, published_at?}]}], meta}`:
every visible repository, with its catalog branches plus any granted branch not indexed yet. A branch `status` is one
of the grant `snapshot_status` values above, including `no_supported_code`. It takes no
arguments and is exempt from the reserved `repository`/`branch` arguments. A request with no verified caller
gets the tool error `caller_required`.

### `search_symbols` (removed in S12)

The service-only `search_symbols` tool (SVC-F: a grant-scoped name-prefix search across every visible
repository) is gone, with its `SEXTANT_SERVICE_SEARCH_MAX_WIDTH`/`SEARCH_MAX_HITS` settings (now ignored).
To find a declaration, call `find_symbol` (`fuzzy: true` for a full-text search) in the repository you name;
`list_repositories` still lists what a caller can read. Migration `025`'s name index stays, because the symbol
resolver seeks it too; its repository-URL index is now unused but kept (dropping it would need a migration).

### User callers on the control plane (issue #193)

A control call with a verified `act=user` assertion reaches **only** the routes that apply their own user
rule: `/control/ensure`, `/control/status/{jobId}` and `/control/resolve` (the SVC-4 visibility gates above)
and the grant routes (their `act` rule). Every other control route refuses a user caller with
`403 {"error":"caller_not_allowed"}` (no `WWW-Authenticate` challenge). The rule is default-deny, so a control
route added later refuses user callers too unless it opts in with its own rule (`ControlCallerRules`).

| Route | `act=user` | `act=application` or no assertion |
| --- | --- | --- |
| `POST /control/ensure` | Gated by visibility (SVC-4), then the body is bounded (SX-6d, below) | Unchanged (`default_branch`, sequences and unguarded advances still work) |
| `GET /control/status/{jobId}`, `GET /control/resolve` | Gated by visibility (SVC-4) | Unchanged |
| `/control/grants/self` | Allowed (own grants) | `403 wrong_actor` for an application; `401 caller_required` without an assertion |
| `/control/grants/tenant`, `GET /control/grants?scope=tenant` | `403 wrong_actor` | Allowed for an application; `401 caller_required` without an assertion |
| `POST /control/branches/retire` | `403 caller_not_allowed`, audited `retire`/`denied` | Unchanged |
| `GET /control/queue`, `POST /control/queue/cancel` | `403 caller_not_allowed` | Unchanged |
| `POST /control/retention` | `403 caller_not_allowed`, audited `retention`/`denied` | Unchanged |
| `POST /control/backup` | `403 caller_not_allowed`, audited `backup`/`denied` | Unchanged |
| `GET /control/metrics`, `GET /control/audit`, `GET /control/pilot` | `403 caller_not_allowed` (not audited, like the grant `GET`s) | Unchanged |
| `POST /control/contribute` | Any assertion is `401 assertion_not_allowed` (SVC-3) | Unchanged |
| Any other `/control/*` path | `403 caller_not_allowed` | Unchanged (`404`/`405`) |

- **Order:** the refusal runs after the assertion is verified (a bad assertion is still `401
  invalid_caller_assertion`, and an idp/app allow-list refusal is still the SVC-3 `403`) and before the route
  reads its request or any catalog state. The response is therefore identical whether the named repository
  or branch exists, and it is the same even when the user holds a grant on the repository.
- **Retire is application/operator-only.** Visibility is not enough, because a grant makes a repository
  readable, not retirable: a user retiring a branch of a repository other users watch would be a destructive
  cross-user action. The app retires branches as its application identity (repository delete and reconcile).
- **Audit rows:** a refused retire, retention or backup writes a `denied` row under that action with detail
  `caller_not_allowed` plus the caller suffix (`dep=-` when the assertion has no `dep`), attributed to the
  user caller, with no repository scope (the refusal precedes reading the request).
- **`/control/audit`** is never readable by a user caller, so a user can never read another caller's audit
  rows, and `metrics`/`pilot` (cross-tenant counts and cost) stay operator data.
- **Application and control-token callers are tenant-unscoped by design (issue #181).** On `/control/*` a trusted
  application (`act=application`) or a control-token call with no assertion is not narrowed to its tenant's
  grants: `/control/status`, `/control/resolve`, `/control/ensure` and the rest read and write job and snapshot
  metadata for any repository by URL or job id, and the control token is the only protection. Only `act=user` is
  grant-scoped there. `/control/audit`, `/control/pilot` and `/control/metrics` are operator routes: they take no
  tenant rule and a user caller is refused. Tenant isolation of repository DATA holds on the read surfaces
  (`/mcp`, `/query/*`) through grants, not on the control plane. Keep the control token out of tenant hands.
- An application caller and an assertion-less control call are unchanged, and a deployment without
  `CALLER_KEYS` never has a verified caller on `/control/*` (an assertion there is `401 assertion_not_allowed`).
- **Request targets are normalized before these rules.** On a real Kestrel socket, `%2e%2e`, `./`,
  percent-encoded letters, a case change and an absolute-form target all reach the route they normalize to
  and get the same refusal. `;x`, `//` and an encoded `%2f` match no route: they are `403` under `/control` and
  `404` outside it (`KestrelControlPathTests`, #198).

**User ensure bounds (SX-6d, issue #198).** A grant lets a user read a repository and index a commit of it. It
does not let the user change the branch state every reader of that repository shares. For a user caller only,
after the visibility gate (so an ungranted user sees only `not_granted`, whatever the body), the ensure body is
checked in this order, reading nothing but the body:

| Body | Response (`400 {"status":"rejected","reason":…}`, audited `ensure`/`denied` with the repository scope) |
| --- | --- |
| `default_branch: true` | `default_branch_not_allowed` |
| any `branch_head_sequence` | `branch_head_sequence_not_allowed` |
| `branch_update: none` | allowed (moves no pointer) |
| `refresh: true` with a named branch | allowed (uses only the verified remote head) |
| no `expected_head_commit` | `branch_guard_required` |
| a missing or blank `branch_name` | `branch_required` (an ensure that names no branch claims the default) |

A user's CAS (`expected_head_commit` plus `branch_name`) moves only the branch it names, and only while that
branch still points at the expected commit. A stale CAS attaches without moving anything. `default_branch: false`
and `forced` are allowed. A body that also trips an SVC-6+7 conflict (`conflicting_branch_guards`,
`invalid_branch_update`) keeps that code.

**A user's advance targets the remote's current head (issue #203).** In clone mode, after the body checks, a user
ensure that may move a pointer (not `branch_update: none`) is refused with `409
{"status":"rejected","reason":"commit_not_remote_head"}` unless its `commit_sha` is the commit `refs/heads/<branch>`
names on the remote right now. The service asks the remote itself (`git ls-remote <url> refs/heads/<branch>`, same
credential scoping and 30 s timeout as the #199 lookup; the request never supplies it), so a user CAS cannot move a
branch to an older commit or a `refs/pull/*` head. A confirmed missing branch is also `409`; an unavailable or
timed-out observation or a full lookup slot is retryable `503 {"status":"rejected","reason":"lookup_busy"}`
with `Retry-After: 5`. Both outcomes are audited as `ensure`/`denied`. If the caller disconnects, the `git` call is killed so it
does not hold its slot.
Head answers are shared between concurrent callers but never remembered, because a push moves the head. In locate
mode (no clone) there is nothing to ask and the check is skipped. Application and assertion-less callers are
unchanged.

A granted user may also request a refresh of a cataloged branch or a branch verified to exist remotely. Its commit
and CAS hints do not select a head and are not compared to the remote; default promotion still needs confirmation.

**A user's pinned commit must be on a branch (issue #209).** On GitHub a base repository also serves fork-network
commits (`refs/pull/*` heads and objects shared across the fork network), and the worker evaluates what it fetches
with MSBuild, so a user could otherwise get untrusted fork code evaluated by pinning its SHA with `branch_update:
none`. In clone mode a user ensure with `branch_update: none` is therefore refused with `409
{"status":"rejected","reason":"commit_not_on_branch"}` unless `commit_sha` (a full 40/64-hex id) is reachable from a
`refs/heads/*` branch of the canonical repository. The service decides this itself, before any job row or
evaluation: it fetches only `+refs/heads/*` (commits and trees, no blobs, no tags, no pull refs) into a throwaway
repository with the #199 credential scoping and a 2 minute bound, then asks `git for-each-ref --contains`. A commit
present in the remote only through a pull ref is never transferred, so it is not found. A blank or abbreviated
id is refused with `409`; an unavailable or timed-out check, like a full lookup slot, is retryable `503
lookup_busy`, never `commit_not_on_branch`. Both outcomes are audited as `ensure`/`denied`. Concurrent checks of one commit share a call; answers are not
remembered. A user CAS (`expected_head_commit`) is unaffected: its #203 check already requires the commit to be a
branch head. **Contract change:** a user can no longer index a commit that is on no branch (an unmerged pull
request head, a force-pushed-away commit); an application caller still can, and a user can index such a commit
once it is merged to a branch. Locate mode fetches nothing, so the check is skipped there. Application and
assertion-less callers are unchanged. The MCP `start-indexing` tool (`commitSha`) of the ProcessStack app is
subject to this refusal for user runs.

**No implicit default for a user (issue #199).** A repository's first branch normally becomes its default (the
#104 safety net). For a user caller it does so only when that branch is the one the remote's `HEAD` names. The
service looks that up itself by running `git ls-remote --symref` in clone mode, with the same credential scoping
as a clone and a 30 s timeout. The request never supplies it. The lookup happens only while the repository has no
default and only for an ensure that may move a pointer, never under `branch_update: none`. Lookups are bounded:
- concurrent lookups of one repository share one call;
- an answer is remembered for 60 s;
- at most 4 run at once per tenant (the verified caller's tenant), and at most 32 calls are outstanding globally;
- default and head lookups have a 30 s service-side deadline; reachability has two minutes. Git is killed and
  reaped on cancellation. A custom resolver that ignores cancellation keeps its global slot until it returns.
  Saturation returns an unavailable/busy result rather than treating an unobserved branch as absent.

**Latency (issue #203).** Such an ensure, `?wait=false` included, is registered only after its lookup finishes
(and a user advance only after the #203 head check above), so the call can block for up to about 30 s per lookup
(a slow remote) before it returns; a user `branch_update: none` ensure waits for the #209 reachability check, which can
hold it for up to 2 minutes. A fast remote adds one `ls-remote` round trip. The wait is deliberate: the
fail-closed answer decides how the branch is created, so it cannot run after registration. The branch is created
non-default when the lookup is unavailable: in locate mode, when every lookup slot is busy, or when the remote is
unreachable or its answer is unparseable. The repository then gets a default from an application
ensure (a push or reconcile) or from a user ensure of the remote's default branch. Application and
assertion-less callers are unchanged.

## End-of-job memory reclaim (#320)

A job's managed heap peaks at several GiB, and the runtime keeps the freed regions committed after the job (an idle
service never triggers the GC that would decommit them). After a production, **once the write gate is released**,
the service schedules a reclaim on a fresh thread-pool work item (so the job's frames have yielded): finalizers
run, an aggressive blocking compacting GC (with a one-time LOH compaction) decommits the heap, and glibc's
`malloc_trim(0)` returns native arenas (SQLite, the MSBuild host, brotli). All threads pause for about **2 s**.
The reclaim never holds the gate, never blocks the job's caller and never throws; it changes nothing a snapshot
contains. The first plain collection is kept because finalizable objects survive it and only a collection after
`WaitForPendingFinalizers` can free them.

It is **skipped** when the service is shutting down, when another production is in flight or queued for the writer
(checked again right before collecting), when the working set is under 1 GiB
(`JobMemoryReclaimer.MinWorkingSetBytes`: an idle service sits near 0.5 GiB, so little is left to give back), and
when another reclaim is running. When it runs it logs `Job <id>: memory reclaimed in <n> ms (working set <a> -> <b> MiB,
managed heap <c> MiB; gen2 gc <n> ms, finalizers <n> ms, aggressive gc <n> ms, malloc_trim <n> ms).`, so a long reclaim
can be attributed to a phase. `malloc_trim` assumes glibc, which the Debian/Ubuntu-based dotnet runtime service image uses; on
musl the native trim is a no-op and only the managed part applies.

### Start-of-job reclaim and skip reasons (issue #325)

A burst never gets an idle moment, so the post-job reclaim is skipped (busy, superseded by the next job's, or given
up after about two minutes) and the next job used to start on top of the previous job's committed memory. Now the
service remembers that a job's memory has not been returned: the **next production that reaches its worker** (an
attach, reuse or re-select that never runs a worker neither takes nor clears the debt) reclaims
first, on its own thread under the write gate, before restore or load, when the working set is at least the threshold.
Nothing of the previous job is reachable then, so the roughly 2 s pause is cheap. It logs `Job <id>: start-of-job
memory reclaimed in <n> ms (working set <a> -> <b> MiB, ...)` with the same per-phase timings. A post-job reclaim that
ran (the idle case), or found the working set below the threshold, clears the debt, so an idle service pays nothing
extra; it does so only if no production started while it ran (the post-job reclaim does not hold the write gate), so
a late-finishing reclaim never marks a running job's memory clean. The start-of-job reclaim is not blocked by the
writer lease: `WriterLease` renews from its own timer and connection (about every third of the TTL). It never throws,
never runs two at once and is skipped during shutdown (checked again right before the collection).

Every reclaim that does not run logs one line, `Job <id>: memory reclaim skipped (<reason>): <detail>.` (prefixed
`start-of-job` for the start-of-job path), and is counted with its phase, `post_job` or `pre_job`: under
`maintenance.memory_reclaims_skipped_by_phase` of `GET /control/metrics` (an object keyed `<phase>/<reason>`; a missing
key is 0; `maintenance.memory_reclaims_skipped` keeps the per-reason totals) and as
`sextant_memory_reclaims_skipped_total{phase="...",reason="..."}` in the Prometheus text. Reasons: `busy`
(another production queued or running, or another reclaim running), `below_threshold`, `shutting_down`, `superseded`
(a newer job's reclaim replaced it) and `deferred` (still busy after the bounded retries, or the managed heap was still
large after the reclaim and its retries; the next job reclaims at its start). Reclaims that ran are
`sextant_memory_reclaims_total{phase="post_job"|"pre_job"}` and
`maintenance.memory_reclaims_run_by_phase` (`maintenance.memory_reclaims_run` is the total). Because each series
carries its phase, a job whose post-job reclaim was skipped below the threshold and whose next start-of-job check was
below it too shows as one `post_job` and one `pre_job` count, not an ambiguous double count. Counters are per service
instance.

#### Off-worker-stack continuation and the residual retry (issue #330)

A worker's async chain completes inline: the thread that finished the last extraction step went on to run the rest of
the production with every state machine of the worker still on its stack, so a post-job reclaim that started at once on
another thread found the job's whole `Solution` reachable and kept GiBs committed. The service therefore awaits the
worker through `ContinueOffWorkerStack`, which resumes the production on a fresh pool work item (the worker's
exception or cancellation still surfaces from the same `await`, so the requeue, transient and failed-result handling is
unchanged). As a second line of defence a post-job reclaim whose gen2 collection still leaves the live managed heap more
than 256 MiB (`MemoryReclaimResidualHeapBytes`) above a baseline is a **residual** outcome: the baseline is the smallest
heap any reclaim has left so far (the service's own steady state; the first reclaim has none and uses the 256 MiB
margin alone, so a legitimately large heap costs one extra retry once). A residual reclaim does not clear the memory
debt and runs again after 15 s, at most 4 times, and a newer job's reclaim supersedes a retry that is waiting. When the
retries are exhausted it is counted as `deferred`, the baseline is rebased to the observed heap, and the next job reclaims
before its restore as usual.

## The `SnapshotService` data plane

`SnapshotService` owns the durable snapshot catalog + semantic store on a **single writer connection**,
serialized by an async gate (a raw `SqliteConnection` is not thread-safe), and guarded by the
cross-process single-writer lease. On `Start` it, in order: runs migrations **without** recovery,
acquires the writer lease (**fail-closed** — throws if a live writer already holds it), recovers a valid
WAL / sweeps abandoned staging generations, and reconciles orphaned jobs.

### Idempotent ensure (criterion 1)

`EnsureSnapshotAsync` computes the request's Phase-9 `SnapshotIdentity.Hash` — filling an omitted
`config_hash` from the service's `DefaultConfigHash` (the profile's `ConfigurationHash`) so a client that
doesn't send one still lands on the **same** identity the worker publishes under. `EnsureJob` then creates
or attaches to the **one** durable `snapshot_jobs` row for that identity. The caller attaches immediately
**only** when the job is terminal **and** its result is still usable — a `complete` job whose published
snapshot was later reclaimed by retention (issue #46) is **stale**, so it is requeued and regenerated rather
than reported as a phantom-complete. Otherwise production is serialized under the write gate so only **one**
worker runs per identity while concurrent callers attach. The pluggable `ISnapshotWorker` produces the
snapshot under a per-job **scratch** directory; its output is validated — a worker that claims
`complete`/`partial` but published no complete snapshot, **or** published a snapshot whose identity does not
match the requested hash, is **downgraded to `failed`** — and published through the catalog, then a terminal
status + per-project diagnostics are recorded. A job interrupted by service shutdown is requeued,
subject to [startup reconciliation](#job-lifecycle-queued-means-admitted-in-this-run-issue-327).
An operator cancellation through `/control/queue/cancel` with `include_running: true` settles an
interrupted job as `cancelled`.

### Ensure lifecycle: production outlives the caller (issue #148)

Indexing a large repository takes far longer than a typical HTTP client timeout (ProcessStack's
`HttpClient` defaults to 100 s; proxies and operator `curl`s give up too). So an ensure's production is
owned by the **service**, never by the request:

- **A caller disconnect/timeout never cancels production.** The worker runs on a service-owned lifetime;
  the request only *waits* for it. When the caller goes away, only that wait ends — the job stays
  `running`, the worker finishes, and the snapshot publishes normally (status, diagnostics, coverage,
  branch pointer, audit row).
- **Re-ensures attach to the in-flight run.** In-flight productions are tracked per identity, so an
  ensure for an identity that is already producing attaches at once (without waiting for the writer) and
  the worker runs **once** (criterion 1). A retrying client never restarts an index.
- **Non-blocking ensure.** `POST /control/ensure?wait=false` returns **`202 Accepted`** as soon as the job
  is registered. The body is the same ensure-result shape as a blocking ensure — `job_id`,
  `identity_hash`, `status` (`queued` while waiting for the writer, `running` once the worker holds it),
  `attached` — or the full terminal result when the identity is already settled (`200`). Poll
  `GET /control/status/{job_id}` until `job.status` is terminal. Without the parameter the ensure keeps the
  blocking contract (`200` terminal, `202` transient-requeued).
- **Only shutdown cancels a worker.** On host `ApplicationStopping` (and `SnapshotService.Dispose`) the
  service lifetime is cancelled: each in-flight worker is cancelled and its job **requeued** (until the next start settles it as cancelled, see [Job lifecycle (#327)](#job-lifecycle-queued-means-admitted-in-this-run-issue-327); never
  failed; even a worker that ignores the cancellation and then reports a failure is requeued, because such a
  failure is usually just the shutdown surfacing). Dispose waits up to `ShutdownDrainTimeout` (30 s) for those requeues to land **before** it
  releases the writer lease. From the moment shutdown begins, every ensure is refused with **`503`**
  (`status: unavailable`), including a waiting one and a `wait=false` attach to a production that is
  winding down. The body claims nothing about the job (it may have been requeued, never registered, or
  already settled), so the client retries against the next instance and that ensure reports the real state.
- **A worker that ignores cancellation never races a successor.** If a production is still running when
  the drain bound expires, Dispose **abandons** the writer lease instead of releasing it. Every write
  probe then fails closed: the straggler's write session aborts at its next batch, and its result is never
  recorded. The lease row is left to **expire by its TTL**, exactly as if the process had crashed, and the
  host leaves the shared catalog open for process exit. A restart within the TTL is refused by the
  fail-closed lease guard until it expires; the next owner's startup reconcile then requeues the
  `running` job.
- **Single writer is unchanged.** Productions of *different* identities are still serialized by the one
  writer, and registering a **new** identity's job needs that writer too. A `wait=false` ensure no longer
  waits for it past a short bound, though: see [Queued control writes](#queued-control-writes-issue-158).
  The ensure survives its caller disconnecting either way: it registers and produces once the writer
  frees up.
- **Lease loss mid-run fails closed.** If the writer lease is stolen during a worker run, the service
  records **nothing**. The job stays `running` for the new owner's startup reconcile to requeue (#38).

**Recommended clients:** use `?wait=false` and poll `/control/status/{job_id}` with backoff, with a
polling budget sized for your largest repository (hours for a monorepo, not minutes). A blocking ensure is
fine for small repositories or operator use. Either way, a client timeout is now harmless: re-issue the
ensure to re-attach, or poll the job. Status and resolve reads never wait for a running index, so a short
per-poll timeout (a few seconds) is appropriate.

### Queued control writes (issue #158)

A production holds the single writer for its whole run, which can take hours for a monorepo. Two event-driven
control writes must not make their caller wait that long: registering a new identity's job
(`POST /control/ensure?wait=false`) and retiring a branch (`POST /control/branches/retire`). Both are
**service-owned** operations that take their turn on the writer when the service admits them. The caller waits
at most `SEXTANT_SERVICE_CONTROL_WRITE_WAIT_SECONDS` (default `5`, at most `25`) for the bounded control-write
decision; an admitted write itself never gives up.

- **Ensure with `wait=false`.** For remote branch-moving ensures, the response bound includes the durable
  `queued_ensures` write and convergence marker that record admission before acknowledgment. If that catalog write cannot acquire SQLite's writer lock within the bound,
  the endpoint returns `503 {"status":"unavailable"}` rather than claiming a durable admission. This 503 does
  **not** cancel or roll back the already service-owned in-memory operation: once the catalog lock frees, it may
  persist, register and produce. Retry the same identity; the ensure is idempotent and attaches if it is still
  in flight. Once admission is durable, the caller waits only for the remaining control-write budget. If the
  ensure is still waiting for its writer turn, it returns `202` with
  `{"job_id": <integer>, "identity_hash": "…", "status": "queued", "attached": <bool>}`. It may instead return
  the usual `202` `running` result or a `200` terminal result if the operation advanced before the answer.
  Locate-mode and `branch_update: none` ensures retain the best-effort admission behavior: their admission
  write is awaited outside the response bound, but a failure is logged and the ensure proceeds. A terminal
  no-op attach may skip that write. If the admission was not recorded, a crash can lose the queued work.
  A `wait=false` request with `refresh: true` first confirms the remote branch head; that remote lookup is a
  precondition outside this bound, with its own 30-second injected-clock deadline. A timeout returns 503 with
  reason `refresh_lookup_busy` (also used for unavailable or saturated lookups). Retry it. Its durable refresh-marker admission is then subject to the same bound and
  returns `503` if the catalog stays locked, without canceling the service-owned admission operation. For user
  callers, branch-head verification and `branch_update: none` reachability checks also run before ensure
  admission and may take up to their documented remote-lookup bounds; the control-write bound does not cover
  that intake work. The #199 implicit remote-default lookup, when needed, is service-owned after admission; its
  delay does not make the caller's wait unbounded, and the admitted ensure may continue after a queued response.
  - `job_id` is always a JSON integer. It is the identity's durable job id when its row already exists;
    otherwise it is an id **reserved** for the identity, and the row is inserted with exactly that id when the
    ensure's turn comes.
  - `GET /control/status/{job_id}` resolves a reserved id at once, as a `queued` job described by the
    submitted repository, commit and branch, with no diagnostics. It keeps resolving the id once the row
    exists. If the registration fails instead (for example the instance lost the writer lease before its turn),
    the reserved id answers `404`: ensure the identity again.
  - Another ensure of the same identity while the first is queued gets the same `job_id`. The identity is
    registered once and produced once. `attached` is `false` only for the request that reserved the id.
  - The `202` is given without reading the job's state under the writer, so an identity whose job is
    already terminal may be answered `queued` too; polling then reports the terminal `job.status`. In every
    case the ensure's branch decision (the advance, CAS or attach) is made when its turn comes, not at
    submission.
- **Blocking ensure** (no `wait`, or `wait=true`): unchanged. It waits for the result.
- **Retire.** When the retirement applies within the bound, the response is unchanged
  (`200 {"retired":…}` or `409`). Otherwise it is `202 {"status":"accepted"}`, with no `retired` field.
  - The retirement stays queued and applies when the writer frees.
  - The default-branch guard and the `expected_head_commit` CAS are evaluated **when it applies**, against the
    branch as it is then.
  - Its `retire` audit row (`retired`, `absent`, `default_branch` or `head_mismatch`) is written then. To learn
    the outcome, read the audit log, or `GET /control/resolve` the branch.
  - An identical retirement (same repository, branch, `expected_head_commit` and audit actor) submitted while
    another one is queued is admitted as a separate branch intent and receives its own audit outcome.
- **A caller's disconnect or timeout never drops a queued write.** The request token only bounds that
  caller's own wait.
- **Branch ordering (issue #273; contract: [`docs/branch-ordering-rules.md`](branch-ordering-rules.md)).** Remote
  branch-moving ensures, refreshes, explicit and maintenance retirements, and upstream deletions append a durable
  `branch_intents` row before acknowledgment. Its global autoincrement `id` is the branch's admission order: each
  branch's intents form a **strict FIFO queue**, and only its first unsettled intent can run; priority lanes select
  among runnable branches, never reorder work within one branch, so a retire followed by a recreate stays in that
  order. An ensure or refresh admission can coalesce the contiguous tail of pending, unclaimed work: refreshes and
  ensures with `branch_update: advance` (the default) that do not pin a custom identity via `tree_sha`, `config_hash`,
  `rebuild_generation` or `branch_head_sequence`. `branch_update: none` ensures are not replaceable. A claimed or
  retrying intent, a non-replaceable ensure, or a retirement/deletion stops the scan, so replacements never cross
  those requests. A refresh that only waits for the [minimum index interval](#minimum-index-interval-issue-489) is not
  retrying and stays replaceable. The queue keeps at most the running request plus the newest pending ensure and its own following
  refresh. Every replaced intent is settled as `coalesced` and records the replacing request's `admission_id`; its
  `queued_ensures` row or pending-refresh marker is removed in the same transaction. The replaced ensure's job status
  and refresh-admission status expose `replaced_by_admission_id`, so restart replay cannot restore replaced work.
  Every branch-moving ensure's own following refresh is admitted in its transaction, directly behind it.
  Coalescing is checked both when an intent is admitted and again when a queued ensure reaches its turn, before its
  snapshot job is created or started. The dequeue check uses the same replaceability rules and settlement transaction,
  so pre-existing backlogs are also reduced without skipping the branch tip or crossing a pinned, claimed, retried,
  retirement, or deletion intent.
  A queued ensure whose intent is already settled (coalesced into a later admission while it waited, or settled
  before a restart) ends with its intent: its durable `queued_ensures` row is deleted at its writer turn, and a
  restart's replay step drops such a row (`queued_ensure_dropped ... its branch intent already settled`) instead of
  replaying it (issue #473). Before this, those rows survived every restart and held
  `sextant_queued_ensures_oldest_age_seconds` (and the `queue_delay_high` alert) up until they expired.
  **Retries and expiry (rule 7).** A failing intent keeps its place and retries on its own due time
  (`next_attempt_at`, 30 seconds doubling to one hour); there is no periodic sweep. Every intent kind expires after
  `QUEUED_ENSURE_MAX_AGE_HOURS` (default 168) with no effect: a queued ensure is dropped by its replay step, a
  retire/delete head is settled `expired` (`branch_intent_expired`; one whose persisted payload cannot be read ends
  `refused`, `branch_intent_refused`), and a refresh whose latest admission is older than the max age ends
  `expired` (`refresh_expired`). Dropping a destructive request is safe: nothing is deleted. The status read reports
  the outcome.
  **Retirements (rule 5).** An upstream deletion yields (`upstream_activity`) to any intent admitted at or after the
  listing that called the branch deleted, read from `branch_intents`; an idle retirement keeps its pointer and
  pending-work guards. Every resolver method is required (the resolver interfaces have no default implementations).
  An identical branch-moving ensure (same request and caller) shares a still-running earlier ensure E only when
  the admission transaction that would otherwise admit it finds E's intent still the branch's newest: the only
  intent allowed after E is E's own following refresh, whose id is recorded on E's intent
  (`following_refresh_id`). New requests behind E may coalesce it only if it and its following refresh are both
  replaceable tail work. The decision is made once, in that admission transaction, and stored by its effect: a share admits no
  intent, and an admitted ensure intent takes its own turn unless a newer admission coalesces it. Replay never
  re-derives it, so retention may prune settled intents on its plain seven-day schedule. Any later retire, delete or
  non-replacing ensure means the request is admitted as its own ensure intent with its
  own refresh and runs in order after them, attaching E's snapshot without another worker run. A shared request
  reuses E's result and `admission_id`, including on its queued `202` while E still waits for the writer; the
  decision waits for E's own admission transaction to finish. Only a `503` issued before that decision carries the
  request's own candidate id, which is then never recorded and resolves as `unknown`. Other control writes, such
  as retention or another branch's traffic, no longer prevent sharing. Ensures without an intent (locate mode,
  `branch_update: none`, terminal failure attaches) keep the in-process rule: any other write admitted in between,
  including a retirement that has not yet taken its turn, prevents sharing.
  A terminal attach to an already-published snapshot is admitted like any other branch move, including when
  the branch already selects it: its turn may update the sequence or default ownership. A terminal failure
  with no snapshot can still attach without an intent and cannot change branch state. `branch_update: none`
  and locate-mode requests without a remote-head resolver create no intent.
  See [Watched-branch refreshes](#watched-branch-refreshes).
  **Upgrade.** Migration `035` clears `queued_ensures`: requests queued before the upgrade are not converted (pushes
  are redelivered and callers retry). Every row queued from then on has its intent.
  **Restart (rule 6).** Durable intents resume in FIFO order. Startup resumes every queued row in `seq` order: one
  decide-and-commit step reloads the row and re-applies the drop rules (age: `expired`; an unusable request, the
  current URL policy or a revoked user grant: `refused`), deleting a dropped row and settling its intent in that
  transaction, and otherwise starts the row's ensure, which waits for its branch head. A step that fails is logged
  (`queued_row_retry`) and retried on its own backoff (1 s doubling to 60 s); an in-process guard per row keeps two
  callers from starting it twice. A queued row with no matching intent is re-admitted when convergence is enabled or
  started directly otherwise; its normal settlement removes the row and its queue-metric contribution. A row admitted
  while convergence was off gets its intent (and following refresh) at the end of its branch queue then. It never holds
  a writer turn; the started row takes its turn like any other.
  Replay uses the service's current configuration:
  a remote-head resolver enables convergence intents, while locate mode keeps its legacy behavior. No mode
  discriminator is persisted.
  Other control writes (contribution ingest, retention, backup, denied-audit rows) use the same writer.
- **Graceful shutdown drains.** Once shutdown begins, a new ensure or retire is refused with
  `503 {"status":"unavailable"}` and nothing is queued. Writes queued before that **drain**: Dispose
  cancels and requeues the running production, then waits (up to `ShutdownDrainTimeout`, 30 s) for each
  queued write to take its turn before it releases the lease. A queued retirement applies, and a queued
  registration inserts its job row under its reserved id. That job is not produced: it stays `queued` until the
  next start settles it as `cancelled` (see [Job lifecycle](#job-lifecycle-queued-means-admitted-in-this-run-issue-327)),
  and the next ensure of the identity produces it.
- **Crash and replay.** Remote branch-moving ensures have a durable `queued_ensures` row and convergence marker
  before 202. Other ensures have a row only when their best-effort write succeeded and was not skipped for a
  terminal attach. Recorded ensures are replayed in admission order unless too old, malformed,
  forbidden by current repository policy, or no longer granted to the user; each row's replay step (see above)
  makes that decision in the same transaction that deletes it, so a grant restored before a retried drop admits the
  row instead, and a drop that has not committed is never resurrected. Startup resumes queued ensures and pending
  retire/delete intents; their order on a branch is the intent queue's. A replayed ensure retains its recorded place
  unless a newer admission coalesces its eligible pending tail; replaced ensure rows are deleted with their settlement
  and cannot be restored by replay. A non-replaced ensure takes its recorded turn, which is correct for an identical
  request (its earlier twin's effect is already applied and nothing after it has run), even when that twin has since
  settled or been pruned. Refresh markers replay independently. Every intent still waits
  for earlier intents of its branch. A 503 may precede admission, so it does not prove whether the operation
  committed; a retry after it shares the earlier ensure only if nothing was admitted on the branch in between.
  - A reserved `job_id` can answer `404` until replay registers the job; re-ensure the identity if needed.
  - A reserved id is never given to another identity. Before it hands out an id with no row yet, the service
    persists an id floor in `<catalog-db>.job-id-floor`, and ids start above it after a restart. If that
    file cannot be written and no durable id is available, a remote branch-moving ensure returns `503`; a
    best-effort ensure waits for its result instead. Neither hands out an unrecorded id.
    A malformed floor file **fails startup**.
  - Pending retirement and deletion intents retain their payload and replay at startup in branch order.

  Keep a reconcile as the backstop. The ProcessStack app's
  nightly reconcile re-ensures watched branches and retires branches the host no longer has.

### Watched-branch refreshes

A watched branch is refreshed toward its verified remote head after a push or failure. A push to any watched
branch can be a **refresh request**, not a chained set of push commits. The
push caller identifies it explicitly in `POST /control/ensure` with `"refresh": true`; without that field,
including for an ordinary `expected_head_commit` CAS, the request is an explicit ensure. Admission commits a
durable `pending_refreshes` marker and a following `branch_intents` row before responding. Each request receives its own
`202` response with `status: "queued"` and its own string `admission_id`; it has no `job_id` field. A later request
can settle this refresh as `coalesced`; `/control/refresh-status/{admission}` reports its `replaced_by_admission_id`.
Refreshes run in their branch's FIFO order like every other intent (see Branch ordering), and create no job or reserve
a job id until their turn. The
request's commit, `before`/`expected_head_commit`, and `forced` values appear only in the admission audit record;
they are not saved as marker data or used to select an indexed commit.
Retry a 503: the service-owned admission may still commit after the response. A retry after that marker is claimed
can create another marker. Each marker retries on its own backoff. On its first attempt a refresh does not produce
again an identity that failed within the last retry interval (the ensure it follows just ran it): it attaches that
result and retries later.
Startup and every durable refresh retry arm the shared due-time scan; logs record `refresh_turn_armed`,
`refresh_turn_woken` and `refresh_turn_claimed` with the admission and due time.

For an uncataloged branch, the verified branch-head resolver must confirm that it exists before admitting a marker.
If a successful observation confirms the branch is absent, the request is audited and returns
`409 {"status":"rejected","reason":"refresh_default_unconfirmed"}` rather than indexing a caller-supplied hint.
An unavailable observation returns retryable `503` with reason `refresh_lookup_busy`. The legacy 409 reason code
is retained for wire compatibility.
At its turn the refresh publishes the head GitHub reports; when the final observation reports this branch as the
remote default, the catalog default follows it. Handling an upstream default-branch rename (keeping the old default
until the new one is built, deferring the old branch's refresh) is out of scope for #273 and tracked as a follow-up.

When the refresh turn starts, Sextant resolves the branch's current remote head with the verified remote-head
resolver; only a known head is indexed or attached. An unknown, busy, or timed-out lookup indexes nothing and
leaves the pointer untouched. The marker is retried with exponential backoff (30 seconds, doubling per failure
up to one hour); a worker failure also returns the marker to retry. A refresh waiting out its retry deadline is not
absorbable and is not woken by a new push: the push queues its own refresh behind it, which runs after that retry.
Past the max age a refresh that never finished ends `expired`. A confirmed missing ref settles as `branch_gone`.
An unsupported commit settles as `unsupported`; a later refresh at the same index identity reuses that verdict.
A verified head whose snapshot fails the pointer repair checks settles as `failed` with `pointer_not_advanced`.
After `SEXTANT_SERVICE_REFRESH_MAX_ATTEMPTS` attempts a refresh that still requires a retry settles as `failed`.
The admission status retains the last error, which is also written to the audit log for exhausted retries.
`sextant_refresh_attempts_exhausted_total` counts exhausted refreshes.
After production, one fresh `git ls-remote --symref` advertisement observes both the default and branch head
immediately before deciding the pointer, without another asynchronous lookup between observation and decision.
Every branch, including the default, follows that verified head, even for a rewind or non-ancestor force-push.
Freshness replaces the ancestry guard: an older observation cannot authorize a move, while a genuine remote rewind
must converge. A null or unusable pointer is repaired to the verified published head as well. A later push
after a marker is claimed creates a second marker and a separate turn.

If the final observation finds that the remote moved while a refresh was indexing, the refresh keeps useful
forward progress instead of discarding it: when the existing ancestry checker proves the built commit is an
ancestor of the observed head, and the branch has no published commit or its published commit is an ancestor
of the built commit, the refresh uses `RepairRefreshPointer` to publish the built snapshot. The refresh re-asks
the same ancestry key at a short interval while the checker reports that its rebuild is in progress, up to the
two-minute repair ancestry bound; a timeout leaves the ancestry unknown and does not publish. The same refresh
then retries after the base retry delay (30 seconds, not its accumulated backoff, because the publish was
progress) and reads the latest head on its next turn, leaving that catch-up work pending while other repositories
can use the worker. A pointer that references anything but a published complete snapshot fails closed: no early
publish. A rewind, force-push, or unknown ancestry does not authorize this
early pointer advance. A `remote_head_changed` retry is never immediate.

#### Minimum index interval (issue #489)

A repository with frequent pushes can be indexed almost back to back. `SEXTANT_SERVICE_REPOSITORY_INDEX_INTERVAL_MINUTES`
sets a minimum time between two production starts of the same branch, for each branch of the listed repositories. It is
off by default and needs a remote-head resolver (clone mode). The trade-off is that answers for such a branch can lag its
head by the interval plus one build.

- **What waits.** Refreshes, and unpinned `branch_update: advance` ensures, when they are about to start a worker run.
  An already-built commit is attached at once. The check runs on the request's writer turn, so until then a new request
  reports plain `queued`.
- **What never waits.** A branch with no published snapshot, a pinned ensure (`tree_sha`, `config_hash`,
  `rebuild_generation` or `branch_head_sequence`), `branch_update: none`, a retirement, an upstream deletion, and every
  other branch and repository.
- **From when.** The start of the branch's last production that published a snapshot (`snapshot_jobs.started_at` of a
  `complete` or `partial` job), pinned ones included. A failed or cancelled production starts no interval: its commit is
  retried on the ordinary backoff (30 seconds doubling to one hour, up to `REFRESH_MAX_ATTEMPTS`), so a retry is not held
  for the interval and cannot loop either. A later push after a failure is built at once, as without the setting.
- **One waiting request.** Only the newest refresh at the branch tail waits. An ensure is handed to the refresh admitted
  behind it: it ends `coalesced` with that refresh's id in `replaced_by_admission_id` and a `reason` starting with
  `index_interval`, so a blocking caller is answered instead of held. Pushes that arrive during the wait replace the
  waiting refresh as usual. At the due time the refresh reads the remote head and indexes that.
- **The due time is fixed.** It is the refresh's durable `next_attempt_at`, so it survives a restart. A request that
  replaces a waiting refresh inherits it, so neither a steady stream of pushes nor a pinned production postpones it. At
  startup a removed or shortened setting takes effect immediately.
- **Status.** `GET /control/refresh-status/{admission_id}` reports `queued` with `attempts: 0`, `next_attempt_at` (the due
  time) and `last_error: "index_interval"`; `GET /control/queue` shows the same fields. The log line is
  `branch_index_deferred`. The production queue-wait metric does not count the wait.
- **Retirements and deletions.** One that is allowed to cancel earlier work cancels the waiting refresh and applies. One
  that is not (for example an `expected_head_commit` mismatch) must stay behind that refresh (rule 3), so the refresh
  stops waiting and runs at once.
- **Expiry.** The interval is capped at half of `QUEUED_ENSURE_MAX_AGE_HOURS`, so waiting never expires a request.

A selected rebuild of the verified head remains selected rather than reverting to its original identity.

The branch-intent log orders refreshes with ensures, retirements, and deletions. A retrying refresh at the head
blocks only its own branch until its retry time (or its expiry); other branches continue. Successful processing
atomically records the outcome and removes the marker. Claims left by a dead service instance are scheduled
again at startup. If a turn cannot claim its marker or fails before claiming it, it retries after a bounded
in-memory backoff with its own armed wake; it does not spin on the writer.

**Recovery of an unsettled turn (one rule for every intent kind).** A claim records the turn that owns it. A turn
that ends without settling its intent (an exception, a transient write failure such as a busy catalog, caller
cancellation or shutdown) returns the intent to `pending` with a recorded `next_attempt_at`, from that turn's own
finally path: a refresh claim is returned with its marker's retry time (shutdown returns it immediately, without
counting an attempt), and a failed retirement or deletion turn records its retry time on the intent, which
stays the branch head. If even that write fails, the turn's claim token dies with it: a later turn of the same
process treats a claim whose owning turn is no longer live as reclaimable, so the branch recovers without a restart.
Nothing sweeps on a timer: one wake is armed for the earliest due time (an earlier due time replaces it), an intent
that defers arms it, and startup arms it from the durable due times. A wake whose scan faults logs
`branch_intent_wake_failed` and re-arms itself on a bounded backoff; the maintenance tick never starts a retry. Each wake starts every runnable branch head of every kind (refresh, explicit ensure,
retirement and deletion) that has no live executor in this process, once its durable retry time and a bounded
per-intent backoff (30 seconds doubling to one hour, on the service clock) have passed. A remote ensure that ended
unsettled keeps its `queued_ensures` row and intent and is resumed the same way. Only a branch's head ever runs, so
recovery never reorders a branch; startup still releases every claim and replays pending work.
Retirement and deletion replay and their execution turns both honor the persisted retry deadline.

Every branch intent (refresh, ensure, retire and delete) has a public string admission id. Poll `GET /control/refresh-status/{admission_id}` with the control token for any of them; the
response carries `kind` (`refresh`, `ensure`, `retire` or `delete`) and its state. A non-refresh intent reports
`queued`, `retrying` (with `attempts`, `next_attempt_at` and `last_error`), `claimed`, or its settled outcome: the
ensure's job status, or a retirement or deletion outcome (`retired`, `absent`, `deleted`, `already_gone` or a guard
reason). Replaced ensure jobs also expose `replaced_by_admission_id` in `/control/status/{job_id}`. For a refresh it returns `queued`, `claimed`,
`retrying` (with `attempts`, `next_attempt_at`, and `last_error`), `completed` (with `snapshot_id` and
`commit_sha`), `coalesced` (with `replaced_by_admission_id`), `expired` (past the max age, without effect), or
`unknown`. Completed refresh outcomes are retained
for seven days and pruned at startup, on refresh admission and by maintenance; retirement/deletion outcomes are read
from the durable intent log, whose settled rows are pruned after seven days by a bounded, indexed oldest-first scan. A user caller
can read an admission only when its repository is visible to that caller.

An HTTP response that admits an intent also returns its `admission_id`: a branch-moving `/control/ensure` and
`/control/branches/retire` return their admission ids, including on an `unavailable` response when the admission write
is still in flight. Poll it after retrying, since an admission that did not commit resolves as `unknown`. In locate mode
without a remote-head resolver, branch operations retain their legacy writer ordering and do not create branch-intent
admissions. Upstream deletions are service-owned (the maintenance upstream-branch pass) rather than directly
requested by an HTTP caller.

Every branch-moving explicit ensure in remote/clone mode atomically admits an `ensure` intent and its following
refresh intent with its `queued_ensures` admission, before acknowledging or running it, including rebuilds and
an explicit ensure that attaches an already-published snapshot (for example one built by an earlier
`branch_update: none` ensure), even if that snapshot is already selected. Such an attach waits behind earlier intents of its
branch, is bound by the admission response wait (a `503` retry attaches the same identity without another worker
run: it shares the original admission while that is still the branch's newest intent, and is otherwise admitted
after the intervening intents. A retry that runs after the original finished reuses its retained snapshot even
when a refresh has since superseded it, guarded or not: an intact superseded snapshot of the requested identity is
re-selected without the worker), and is followed by convergence to the remote head. Only a terminal failure with no snapshot keeps
best-effort semantics.
This covers worker failure or unsupported results, CAS/sequence mismatch, superseded or coalesced intermediates,
transient requeues, exceptions, caller cancellation, shutdown before or during a turn, and partial results.
The admission fails closed if persistence fails; a crash cannot record an outcome without its marker.
Explicit ensures retain their commit and guards; their pending intent may be coalesced only when it is an eligible
advance request at the contiguous unclaimed tail, and their following marker resolves the latest head. In the
absence of a concurrent retirement, A -> B -> C converges to C (or newer) even if B fails, without another push or a handover.
`branch_update: none` remains historical work and creates no marker. Locate mode without a remote-head resolver
retains its legacy linked-successor semantics.
Before removing a marker, the refresh re-reads the remote head; a newly advanced head is processed immediately
without waiting for another push. A branch whose head GitHub no longer reports leaves the marker retrying until it
expires; deleting a branch confirmed deleted upstream from a refresh is out of scope for #273 (follow-up issue).
- **Per-branch order and retirement.** Explicit and maintenance retirements execute at their place in the log and
  settle as `retired` or `absent`; a refresh admitted after a retirement runs afterward and may recreate the branch.
  Pending intents are replayed after restart. Admission status reports the `completed`, `expired` and retirement
  outcomes.
- `queued` is a marker-admission status, not a job outcome. Poll the admission-status endpoint
  for refresh progress; ordinary explicit ensures continue to use the job status API.
- HTTP refresh always returns its committed admission (`queued`) with HTTP 202 immediately, whether `wait` is omitted,
  true, or false. A newer admission can later settle it as `coalesced`; poll the admission-status endpoint for its
  outcome and replacing admission id. Refresh responses omit `job_id`.

**Forward-only branch-head advance (Phase 14, issue #84).** An ensure request may carry an optional
monotonic `branch_head_sequence`. Because the service ensures *every* delivered commit (including
out-of-order/older ones) to build immutable content-addressed snapshots, the control plane owns commit
ordering and supplies this sequence so Sextant advances the data-plane branch pointer **forward-only**: the
pointer (and stored `branches.head_sequence`) advance only when the supplied sequence is strictly greater
than the stored one; a lower/equal sequence still ensures/attaches the immutable snapshot but leaves the
branch pointer untouched (no transient regression to a stale snapshot). A NULL sequence — the local
CLI/daemon path — advances unconditionally and never writes the column, preserving pre-#84 behavior (a
null-sequence service ensure that *reuses* a published snapshot follows the stricter #162 rule below).

**Re-selecting a superseded snapshot on reset/force-push (issue #85).** A branch advance supersedes the
previous head, so after A@10 → B@20 the snapshot for A is `superseded`. A sequence-bearing ensure of A
(e.g. A@30 after a reset/force-push) re-selects A on the no-worker reuse path, the same way the
orchestrator's `SelectExistingSnapshot` does. In ONE write transaction under the single-writer gate, A is
restored to `complete` and the same forward-only gate runs. A higher sequence re-points the branch back to A
and supersedes B. A lower/equal sequence is declined: the pointer and `head_sequence` stay untouched, but A
stays `complete`, so it can still be resolved by commit, as #84 already specifies for the orchestrator path.
The job verdict comes from A's durable coverage row (`partial` when that row is partial). The row is read and
reported, never rewritten or backfilled.

A superseded snapshot is only reused when it is still **intact**. All of these must hold:
- it was published (`published_at` set);
- it is not an overlay;
- it still owns mapped project-version data;
- every Phase-12 provider it consumes is still published.

The `index_runs` ledger is not consulted. `run_id` is bound when the row is first staged, and a retry
republishes into the same id. Retention also reclaims ledger rows independently of the snapshot's data.

Otherwise it is demoted to `failed` and the ensure falls through to the worker, which rebuilds the identity
into the same snapshot id instead of resurrecting a data-less snapshot. A snapshot whose row retention has
already GC'd is simply regenerated (issue #46). The null-sequence path does not re-select in locate/local
mode: it still hands a superseded identity to the worker (remote branch-moving ensures re-select, see below).

**Null-sequence reuse re-points only when history cannot regress (issue #162).** An ensure with no
`branch_head_sequence` that reuses an already-published snapshot (a Phase-12 provider built by a monorepo
ensure, or any identity built earlier) used to be attach-if-unset. The worker path for the same request
advances unconditionally, so identical requests had different outcomes depending on whether the identity
had already been built. The reuse path now re-points the branch **only** when that cannot move the head to
older history:

- the branch has no target yet (attach, as before);
- the branch's current target is **not usable**: it is no longer `complete` (for example `superseded`), or
  retention reclaimed it (the pointer is null);
- the current target is a **pure identity change at the same commit**: same repository, same non-null
  commit, neither snapshot an overlay, and no working-tree delta. This covers an `AnalyzerVersion`, schema,
  config, or toolchain upgrade, and a flip of the node's SDK-pin override policy (issue #113, now part of the
  identity). The latest such ensure wins, as it does on the worker path, so nodes with different policies
  ensuring the same commit simply alternate the head between two equally current snapshots.

In every other case, and in particular when the current target is at a different commit, the pointer is left
alone: a null sequence carries no ordering, so an older commit must not replace a newer head. When the branch
is re-pointed, the previous target is marked `superseded` only if it was `complete` and **no other branch
still points at it**, so this path never strands another branch on a superseded head (the #128 hazard;
the other advance paths are unchanged). `head_sequence` is never written. Everything runs in the existing
single `BEGIN IMMEDIATE` transaction under the write gate, together with the #104 default-branch
bookkeeping. Reuse also clears the provider-only flag on the repository, on both the null-sequence and the
sequence-bearing path, just as the worker's `EnsureRepository` does. So a repository first seen only as a
provider becomes selectable once it is ensured directly. Sequence-bearing requests stay on the #84/#85
forward-only gate, unchanged.

On the terminal-attach fast path (an already-terminal job), checking that the job's snapshot is still usable
and advancing the branch to it happen in the same write-gate hold. Otherwise a concurrent ensure could
supersede the snapshot between the check and the advance, and the head would end up on a `superseded`
snapshot.

### Branch-pointer guards: head CAS, `branch_update: none`, retire (SVC-6/7)

A coordinator that forwards git push events knows each push's `before` commit but may not have a
monotonic sequence to hand. For that case an ensure can carry a **head compare-and-swap** instead of a
`branch_head_sequence`. The fields are additive, and none of them is part of the snapshot identity, so a
guarded and an unguarded ensure of one commit attach to the same job and snapshot:

- `expected_head_commit` (string): the commit the branch head must currently be at for the pointer to move.
- `forced` (bool): informational only. It marks a force-push and is appended to the `ensure` audit detail as
  `;forced`. It **never** bypasses the CAS.
- `branch_update` (`"advance"`, the default, or `"none"`): `none` builds or attaches the snapshot without
  touching any branch.

The result carries `branch_advanced`: `true` when this ensure moved the requested branch's pointer onto the
snapshot, `false` when the decision declined to move it or it already pointed there. It is absent when there
was no snapshot to decide for (a failed or unsupported job), and when the ensure attached to another
request's production that did not settle terminally (a transient requeue). A caller that attaches to another
request's production that did settle re-runs its **own** branch decision on the terminal-attach path above
and reports that decision.

The service evaluates one precedence table **inside the branch-advance write transaction on every path**:
the worker's `IndexOrchestrator.AdvanceBranchToSnapshot`, both reuse paths (#162 attach-or-upgrade and the
#84 sequence path) and the #85 superseded re-select.

| # | Request | Branch decision |
| --- | --- | --- |
| 0 | `branch_update: "none"` | No pointer moves and **no branch row is created**; any other guard is ignored (so `none` with both guards is not a conflict). A reuse still clears the provider-only flag, like the worker. |
| 1 | both `expected_head_commit` and `branch_head_sequence` | `400 conflicting_branch_guards` at intake, before any job. |
| 2 | `expected_head_commit` only | CAS (below). On a pass the branch advances (created first when absent). On a mismatch the snapshot is **attach-only**: no branch row is created, no default is promoted, and the pointer and `head_sequence` stay as they are. |
| 3 | `branch_head_sequence` only | The #84/#85 forward-only gate, unchanged. |
| 4 | neither | Unchanged: the worker advances unconditionally; a reuse follows #162. |

The CAS **passes** when any of these hold:

- the branch does not exist and `expected_head_commit` is empty or all zeros (git's null object id, as a
  branch-create push reports it);
- the branch exists and its target's commit equals `expected_head_commit` (case-insensitive);
- the branch exists but its target is **unusable**: the pointer is null (retention reclaimed it) or the
  target is not `complete`.

It fails in every other case. In particular it fails when the branch exists at a usable head and the empty or
zero value is sent, when the branch is absent and a real commit is sent, and when the target snapshot has no
recorded commit. A passing CAS supersedes the previous target only if it was `complete` and no other branch
still points at it (the #128 guard), and it never writes `head_sequence`.

A superseded snapshot is re-selected under **any** guard (sequence, CAS or `none`), not only under a
sequence. When intact it is restored to `complete` without the worker, exactly as the orchestrator's
`SelectExistingSnapshot` restores it. The branch is re-pointed at it **only when the guard passes**, so a
reset or force-push whose CAS matches re-points the head and a stale one leaves it alone. In remote/clone mode
(a remote-head resolver), every branch-moving ensure re-selects an intact superseded snapshot the same way,
guarded or not, and applies its own branch decision; its following refresh then converges the branch to the
verified head. An unguarded ensure in locate/local mode still hands a superseded identity to the worker.

**Remote pushes converge to the verified head.** Explicit ensures retain their `expected_head_commit` CAS;
each branch-moving remote ensure also admits a refresh marker. That marker follows the freshly verified
remote head for default and feature branches, including rewinds and force-pushes, even if an explicit CAS
fails. `refresh: true` requests this behavior directly without a per-push commit.

**Retire.** `POST /control/branches/retire` with `{repository, branch, expected_head_commit?}` deletes the
branch row for a branch deleted upstream. The snapshots stay in the catalog, and retention reclaims them once
nothing else protects them. It is application/operator-only: a user caller is refused with
`403 caller_not_allowed` before the body is read, audited `retire`/`denied` (issue #193, see
[User callers on the control plane](#user-callers-on-the-control-plane-issue-193)). The endpoint applies the
[repository URL policy](#repository-url-policy-svc-5)
exactly as ensure intake does. A refused URL (or a blank `branch`) is a `400` whose body carries only the
reason code, audited `retire`/`denied` with no repository scope. Then, in one write transaction under the
single writer:

1. A repository or branch the catalog does not know is `200 {"retired":false}` (idempotent), even under
   a CAS.
2. The repository's default branch is `409 default_branch`: it is never retired.
3. When `expected_head_commit` is present and the CAS above fails, the result is `409 head_mismatch`, so a
   branch that a newer push re-created is never retired.
4. Otherwise the row is deleted: `200 {"retired":true}`.

When the retire guard passes, its admission transaction uses the same cancellation core as
`POST /control/queue/cancel` to enumerate and settle concrete branch work admitted before the retire/delete. Pending
ensure/refresh intents become `cancelled` or `superseded_by_retire`, durable queued ensures are deleted,
unstarted snapshot jobs become `cancelled`, and `branch_update: none` ensures with no intent are included.
Cancellation settles the matching sequence, admission and job IDs in a catalog `BEGIN IMMEDIATE` transaction
independent of the writer gate. When a cancelled ensure had a reserved job ID, the transaction records its
cancelled job row so status polling works after restart. Queued ensures and refreshes consult the catalog
at their writer turn before producing.
Running work is not interrupted; the retirement waits behind it and then applies. A CAS mismatch or default-branch
refusal cancels nothing. A later push or ensure of the same branch or commit is re-admitted normally.

Every outcome writes a `retire` audit row in the same transaction. The detail is `retired`, `absent` or
the refusal reason, scoped to the request's repository. Retire is a service-owned write that takes its turn on
the single writer in submission order (issue #158). When a running production holds the writer and the
retirement has not applied within `SEXTANT_SERVICE_CONTROL_WRITE_WAIT_SECONDS`, the response is
`202 {"status":"accepted"}`. The steps above then run when the writer frees, against the branch as it is at
that point, and their outcome is recorded only in the audit row. The caller's disconnect or timeout never drops
the retirement. See [Queued control writes](#queued-control-writes-issue-158) for bounded waits and
durability.

Because a failed CAS never creates a branch, a stale push that arrives after its branch was retired cannot
re-create it. A
**sequence**-guarded ensure has no such protection: retire deletes the row together with its
`head_sequence`, so a late sequence-bearing ensure re-creates the branch. Do not mix the two guards on one
branch; the CAS path never writes `head_sequence`, so that value also goes stale.

**Resolve.** `GET /control/resolve` additionally returns the head's `commit_sha`, the `branch` it resolved
through (the default branch's own name when `?branch=` is omitted), `is_default` and `head_sequence` (a null
value is omitted). A reconciler can therefore read the head commit to send as the next push's
`expected_head_commit`.

**Identity currency.** A snapshot's identity hash folds the node's schema, analyzer, toolchain, default profile
and policies, so after an upgrade (an `AnalyzerVersion` or `SnapshotSchemaVersion` bump) or a policy flip
(`SDK_PIN_OVERRIDE`, `PACKAGE_RESTORE`) the snapshot a quiet branch points at is no longer what an ensure of
its commit would build, although its commit still equals the upstream head. `GET /control/resolve` therefore
also returns, next to the row's own `identity_hash`:

| Field | Type | Meaning |
| --- | --- | --- |
| `current_identity_hash` | string | The identity hash an ensure of the head's commit would compute on this node **now**: no `config_hash` (the node's default profile), no tree sha, no capability override, and the node's present schema, analyzer, toolchain, capability, SDK-pin and restore components. |
| `identity_current` | bool | `identity_hash == current_identity_hash`. `false` means the head is not the identity an ensure of its commit builds now. |

The identity also folds the raw repository URL spelling, and one repository is ensured under several (a push
sends GitHub's `clone_url`, `…/repo.git`; a reconcile sends the grant's stored spelling). A spelling variant
alone is never stale: `current_identity_hash` is computed under the spelling of the snapshot's own ensure
(its job row), of the resolve request's `repository`, and of the catalog's repository row, and the first that
reproduces the snapshot's `identity_hash` is returned (`identity_current: true`). When none does, it is the hash
under the request's spelling, which is exactly the `identity_hash` the caller's own ensure of `commit_sha` will
produce. A head built by an ensure that sent a `config_hash` or `tree_sha` reads as not current, since the
default ensure builds another snapshot.
Before starting production, an ensure reuses an existing identity under any spelling still retained for that
repository and commit (the request, the catalog row, historical job rows and mapped project rows), and only when
the complete identity hash matches. Alias-reuse limit: an old snapshot whose original URL spelling is no longer
retained in any job, catalog or project row is re-indexed once; this never produces a wrong result.

Both fields are **omitted together, never `null`**, when currency is not reported, so a client treats an absent
`identity_current` as current, which is also what an older service implies:

- the head records no commit (`commit_sha` is absent);
- the head was assembled from client contributions (`POST /control/contribute`). A contribution carries its
  contributor's identity (its own tree sha, no toolchain), which no service ensure reproduces, and rebuilding
  it on the server could replace client-built projects (say, Windows-only ones) with a narrower snapshot. Its
  contributor refreshes it.

The fields are additive: old clients ignore them. A head left behind by an upgrade from analyzer `"4"` and schema
24 (hashes shortened):

```json
{
  "id": 41, "repository_id": 3, "commit_id": 17, "run_id": 41,
  "identity_hash": "e722df68…",
  "schema_version": 24, "analyzer_version": "4", "config_hash": "f421bf15…", "toolchain_fingerprint": "5c794fa4…",
  "status": "complete", "created_at": 1791178954837, "published_at": 1791178954849,
  "is_overlay": false, "is_provider": false,
  "commit_sha": "0123456789abcdef0123456789abcdef01234567",
  "branch": "main", "is_default": true,
  "current_identity_hash": "33bdf552…",
  "identity_current": false
}
```

To refresh a stale branch, ensure the same head with a CAS on it: `commit_sha` and `branch` from the resolve,
`expected_head_commit` = `commit_sha`, `branch_update: "advance"`. The CAS passes (the head's commit equals the
expected value), the worker builds the new identity, and on publish the branch moves to the new snapshot (the
previous one is superseded unless another branch still points at it, #128); resolve then reports
`identity_current: true` with the new `id`, and queries serve the new snapshot. A repeat of that ensure is a
reuse (`branch_advanced: false`), never a re-index. Like any ensure, it attaches to a recorded terminal job of
the same identity: if the current identity's job already ended `failed` or `unsupported`, the ensure returns that
result without rebuilding, and `identity_current` stays `false` until the commit or the node's identity changes.
A reconciler should treat that result as settled for the pass rather than retry it in a loop (a `failed` job
needs a fix, a new commit, or an identity change).

The local CLI/daemon path never sets these guards (`SnapshotContext.ExpectedHeadCommit` and
`SuppressBranchUpdate` stay null), so its branch state is byte-identical.

### Restart recovery (criterion 2)

The catalog, published data, branch pointers, and dependency edges are all durable SQLite. A restart
holds a **fresh** lease token, so `ReconcileOrphanedJobs` resets every `running` job **not** owned by the
new token back to `queued` for re-attempt (until the same start settles it as cancelled or coalesced, see
[Job lifecycle (#327)](#job-lifecycle-queued-means-admitted-in-this-run-issue-327)) — a job a dead worker abandoned is never stuck `running`, and a
job a still-live writer owns is left alone.

### Job lifecycle: `queued` means admitted in this run (issue #327)

A job is produced only when a client's `ensure` calls for it; nothing drains the queue in the background. So
`queued` means **admitted by this service run** and waiting for its in-process turn. A `queued` row an earlier
run left behind (a restart or crash before its turn, a requeue after a cancel or a retention reclaim, or a
`running` or phantom-terminal row startup just reset) has no turn any more and would otherwise stay `queued`
forever. It would also count as pending work, blocking idle-branch retirement and repository reclaim and
inflating `sextant_jobs_queued`.

Startup therefore **settles** every such row, right after `ReconcileOrphanedJobs`, in transactions of at most 500
rows, with the existing statuses only:

- `coalesced` when a newer job of the same branch already ran. A newer `failed` or
  `unsupported` job counts as "ran": both are re-produced on a later ensure anyway (a `failed` job unless its result
  is reusable, see the ensure lifecycle), so the coalesced row loses nothing.
- `cancelled` otherwise, with `last_error` "not produced: its service run ended before its turn (restart); a
  later ensure produces it".

Neither is a result worth reusing. A later ensure of the same identity requeues the row and produces it
(a `cancelled` job is never attached as a cached result). The settle runs under the writer lease before the
service accepts any request, so a row admitted by this run is never settled; the next restart settles it if its
turn was lost. Settling touches **no timestamp** (`completed_at` stays NULL, `created_at`/`updated_at`/`started_at`
keep their values), so a settled row neither makes its repository look freshly active for reclaim nor counts as a
fresh outcome: the job metrics (all-time counts, rolling-window rates, latency samples) exclude rows whose
`last_error` starts with `not produced:`, and the rows are counted only in `sextant_startup_jobs_settled_total`.
The settlement time is the audit row's. The pass is audited as `reconcile` (detail `settled_queued_coalesced_<n>_cancelled_<m>`, committed in the last settlement batch's transaction), logged
as one line, and counted in `sextant_startup_jobs_settled_total{kind="coalesced"|"cancelled"}`. The first start
after this change also backfills rows that accumulated earlier. `sextant_jobs_queued` is afterwards the number of
jobs admitted in this run, and the maintenance passes see only real work.

### Structured diagnostics (criterion 5)

A partial / failed / unsupported job records one `snapshot_job_diagnostics` row per affected project with a
machine-parseable `code`, `severity`, and `message`. `GET /control/status/{jobId}` returns them, so a
client learns **which** projects failed and **why** (extending the Phase-9 completeness gate + Phase-8
capability meta) instead of a single opaque failure. A node with no configured worker uses
`UnavailableSnapshotWorker`: it is available for **queries** but reports no capacity, and any ensure
resolves to an `unsupported` job rather than hanging queued forever. The evaluation time budget adds
`time_budget_exhausted` and `solution_deferred` (partial) and `evaluation_budget_exceeded` /
`evaluation_budget_policy` (aborted); see [The time budget](#the-time-budget-publish-what-fits-abort-what-will-not-stop-issue-245).

## Platform-specific routing by worker capability (Phase 15)

The ProcessStack server runs on **Linux**, but a C# graph may target Windows (`net8.0-windows`) or Apple
platforms (`net8.0-ios`, `-maccatalyst`, …). Linux evaluates *most* such projects fine with restored
reference packs; only projects whose evaluation Linux genuinely **cannot** complete are routed to a native
worker. Routing keys off **demonstrated evaluation success + policy, NEVER the TFM name alone** — a
`net8.0-windows` class library that Linux loaded cleanly is never needlessly routed.

For .NET 10 the Linux image installs the macOS workload and stages the iOS, Mac Catalyst,
tvOS and Android API 36 reference assemblies selected by the SDK manifests. If design-time
evaluation misses a platform assembly, the loader can supply it even when another failure
was reported first. On Apple targets without the workload, the evaluation import also
provides the SDK's C# `nfloat` alias unless `NoNFloatUsing` is set to `true`.
Reference assemblies cannot supply missing package targets, resources or native tooling.
The original evaluation failures and unbound names still count toward partial coverage.

**The capability model + routing decision are ProcessStack-agnostic and live in `Sextant.Core.Platform`:**

- `WorkerCapability` — a stable, comparable advertisement of what a worker can faithfully evaluate (OS,
  architecture, SDK bands, installed workloads, reference packs, target platforms, custom tools). Its
  deterministic `Fingerprint` (SHA-256) is recorded in snapshot provenance and folded into the Phase-9
  snapshot identity **only when non-null**, so a snapshot built under one capability set is never silently
  reused under an incompatible one (extends the Phase-8 config-hash + Phase-11 read-time compat gate).
- `CapabilityRequirement` — what a project graph needs; a *portable* requirement is satisfied by any
  worker. A requirement derived from the TFM string is only a **hint** (`RequirementSource.Declared`);
  routing escalates only on a `DemonstratedFailure`.
- `CapabilityRouter` — the **pure** decision engine: given each project's discovered requirement, its
  demonstrated Linux outcome, the available worker capabilities, and the policy, it decides per project to
  keep it on Linux, escalate it to the least-specialized compatible native worker, or fail it closed. It
  never executes anything.
- `PlatformRoutingPolicy` — per-repo/profile policy (`platform_routing` in `sextant.json`, env
  `SEXTANT_PLATFORM_ROUTING`): `auto` (default — escalate to any compatible native worker) or `linux_only`
  (never escalate; a non-Linux-evaluable project is marked unsupported). An `allowed_native_operating_systems`
  set can enable one OS while withholding another during capacity provisioning.

**The execution seam is service-side (`Sextant.Service.Placement`), behind the same core contract:**

- `IWorkerPlacement` — advertises a `Capability` and produces a snapshot when selected. `LocalPlacement`
  (the Phase-13 in-process indexer) is the **default (Linux)** placement. The actual native Windows/macOS
  worker EXECUTION is ProcessStack's trusted-placement job (**Phase 14, deferred**) — a Phase-14 placement
  implements this same interface without the core routing contract ever depending on ProcessStack.
- `IPlatformEvaluationProbe` — observes the demonstrated Linux outcome per project. The default
  `AssumeLinuxCapableProbe` reports everything Linux-capable (correct zero-cost behaviour for the common
  portable case); a deployment with native workers substitutes a real probe.
- `CapabilityRoutingSnapshotWorker` — the `ISnapshotWorker` that ties probe → `RouteJob` → fail-closed
  diagnostics **or** execute the selected placement. Routing is **job-granular** in Phase 15 (one worker
  per job; per-project mixed production is a later phase).

**Fail closed (criterion 4).** When no compatible worker exists (or no single worker covers the union of a
job's escalated requirements), the job resolves to `unsupported` with a structured `no_compatible_worker`
diagnostic per affected project (reusing `snapshot_job_diagnostics`) and **no** complete snapshot is
published — never a silent empty success. A routed success additionally records a `routed_to_native_worker`
info diagnostic in provenance.

**Local operation is untouched (CRITICAL 2).** A plain single-node/local run leaves the snapshot
capability null (identity byte-identical to pre-Phase-15) and, with only the default placement registered,
the routing worker never escalates — so a local Linux/Windows/macOS dev box indexes its own platform
exactly as before, with **zero** routing infrastructure required.

Because the native placements are a substitutable seam, the routing **decision** + fail-closed + fingerprint
logic are fully covered on a Linux CI with fake Windows/macOS placements (criterion 6). The env-gated
`PlatformFixtureMatrixTests` (`SEXTANT_RUN_PLATFORM_MATRIX=1`, `[TestCategory("Performance")]`) sweeps the
full fixture matrix without destabilizing the default suite on runners lacking a native toolchain.

## On-disk volumes — scratch is quarantined (criterion 3)

`ServicePaths` materializes four roots and enforces the load-bearing invariant that **worker scratch is
separate from the persistent checkout/artifact/cache volumes**:

- The constructor asserts the scratch root is not nested inside any persistent volume (or vice versa) and
  throws otherwise.
- Scratch is allocated **per job** under the scratch root; `ReleaseScratch` refuses any path that resolves
  outside the scratch root (a persistent volume, the catalog directory, or a `..` escape).

So a botched worker-scratch cleanup can **never** reach — let alone delete — a published snapshot's durable
data. This extends the Phase-8 retention servable guard + Phase-9 `BranchPointerProtection`.

The checkout volume also holds `.sextant-sdk-pin/`, the SDK-pin restore journals (issue #113). It is a
sibling of the checkouts, never inside a working tree, and is empty except while a job has a `global.json`
pin neutralized or after a crash in that window. Keep it on the same persistent volume as the checkouts:
it is what lets the next job put a neutralized `global.json` back.

## Untrusted evaluation sandbox (Phase 17, criterion 2)

MSBuild project evaluation is an **untrusted execution boundary — even for a private repo** (imported
targets, SDK resolvers, inline `UsingTask`/`Exec` tasks run arbitrary code). Every service-worker evaluation
of a checkout therefore runs through `EvaluationSandbox`, which enforces a wall-clock **time budget**, a
watchdog **memory ceiling**, **secret scrubbing** + an **offline/no-telemetry** environment, and
**fail-closed scratch confinement** (it refuses to run if the per-job scratch is not under the scratch root,
so evaluation never writes into a persistent volume — except the requesting repository's own NuGet package
folder on the cache volume, issue #272, which it refuses to point anywhere else).

> ⚠️ **Defense in depth, NOT a hard security boundary.** The untrusted work runs **in-process**, so a
> hostile project can still read/write arbitrary filesystem paths the worker user can reach, spawn child
> processes, open network sockets, and ignore the cooperative cancellation (a tight native loop never
> observes the token). The memory ceiling is a cooperative abort, not an OS hard cap; the offline posture is
> best-effort environment, not a kernel network block.

**Operational rule:** do **not** host untrusted third-party repositories in multi-tenant production on this
in-process tier. It is adequate for local/single-node use and for **explicitly-onboarded, trusted pilot
repositories**. True OS-hard isolation (job object / cgroup + rlimits + network namespace / `sandbox-exec`,
over an **out-of-process** evaluator) is tracked as **issue #76** and is a **documented precondition** for
untrusted multi-tenant production — it will be wired into the security runbook and the pilot exit criteria
(criterion 7), and cross-referenced from the ProcessStack integration (#19). The single-node local CLI/daemon
path does not run this worker, so leaving the sandbox unwired there keeps local operation byte-identical.

### The time budget: publish what fits, abort what will not stop (issue #245)

The sandbox's time budget (`SEXTANT_SERVICE_SANDBOX_TIME_BUDGET_SECONDS`, default 30 min) covers the whole
evaluation: restore, load and indexing. Before issue #245, a checkout that did not fit was aborted at the
budget and published nothing, however much of it had been indexed. In production, `elevenworks/monorepo` (61
solutions, 468 declared projects) spent 300 s restoring, about 19 min loading and 4 min on symbols, and was
aborted during reference extraction. On a 24-core dev machine the same commit took 953 s with restore on (316
restore, ~285 load, 133 symbols, 126 references and calls, and 39 for comments, dependencies and the API
surface) and 481 s with restore off. Under a 7 GiB memory cap and 14 CPUs, like production, it took 797 s and
peaked at 2.8 GB of anonymous memory, so memory is not what makes production slower (issue #247).

The worker now plans its phases inside the budget (`EvaluationTimePlan`, clock-driven, so tests replace the
clock):

| Step | May use | What the budget leaves out |
|---|---|---|
| Package restore | a fifth of the budget, or `PACKAGE_RESTORE_TIMEOUT_SECONDS` if shorter | projects not reached by the union traversal or per-solution fallback (the existing restore notes) |
| Load (multi-solution union only) | 45% of the time from the restore's end to the extraction deadline | declared projects not opened by then: never loaded, reported as **not loaded** (not as skipped) |
| Symbols | 40% of the time from the load's end to the extraction deadline | later projects are registered but get **no symbols** |
| Relationships, references, calls, comments | until 90% of the budget (the extraction deadline) | later projects get **no relationships, references, calls or comments** |
| Dependencies, API surface, publish | the last 10% | nothing |

Each deadline is checked between projects, and the first project of the load and of the symbol step always runs,
so a step that starts late still makes progress. Each step's share is computed from when the step before it
actually ended, so a stopped restore that overruns its limit while its process tree is killed (at most 40 s) is
absorbed by the steps after it. Provider (submodule) projects are never left out of the symbol or extraction
steps: a provider snapshot is shared and reused, so an empty provider project would be reused empty. A provider
project the load did not reach is reported in the provider's own coverage: a reason, and a `time_budget` that
counts it (`projects_not_loaded`) and names the provider's own selected solutions that declare it, relative to the
provider. A single selected solution is opened
by `OpenSolutionAsync` in one call, so the load step has no deadline there (the later steps still do).

**What gets recorded.** When anything was left out, the snapshot is published **partial**. The coverage gains a
`time_budget` object (`budget_seconds`, `projects_not_loaded`, `projects_not_indexed`,
`projects_not_fully_extracted`, `solutions_unfinished`, and `unfinished_solutions`, the first 100 by selection
order, repository-relative). A selected solution is unfinished when it declares a project that was not loaded, or
covers (declares or reaches through a project reference) a project left out of a later step. The budget's
reason goes **first**, because on a repository too large for the budget it is the largest gap: "The indexing time
budget (30 min) ran out before the whole checkout was indexed: 2 of 61 selected solution(s) are unfinished
(Apps/Mobile.sln, Tools/Tools.sln). 14 project(s) were not loaded, 0 have no symbols, and 3 are missing
relationships, references, calls or comments." Up to 5 solutions are named, then "+N more". The lean query
warning counts the same gap first, naming nothing: `Partial index: the time budget left 17 of 468 projects not
fully indexed, so results may be incomplete.` (the three counts summed, out of the declared projects). The job records a
`time_budget_exhausted` warning (the same sentence) and one `solution_deferred` warning per unfinished
solution, with the solution's path in `project_path`.

**The hard abort stays.** The plan cannot interrupt a step that is already running: one project that takes too
long to open or compile, or evaluation code that will not stop. The sandbox still cancels the evaluation at the
full budget; the job fails, publishes nothing, and records an `evaluation_budget_exceeded` error plus an
`evaluation_budget_policy` info diagnostic whose message is the aborting policy's token (below). Untrusted
evaluation is never unbounded.

**A partial snapshot is final for its identity.** It is published like any other snapshot, so a later ensure
of the same identity reuses it; raising the budget does not rebuild it (the budget is not part of the identity,
so a raise re-indexes nothing). An operator can then request a new
[rebuild generation](#rebuilding-a-published-commit-issues-235251) of that commit; the next commit is indexed afresh. What fits depends on the machine and its
load, so a partial snapshot's content is not reproducible; the first run to publish an identity is the one
served. Readers can still observe a run's earlier batches before it publishes, as for any run (Phase 3).

### Rebuilding a published commit (issues #235/#251)

An application/operator can send `POST /control/ensure` (including `?wait=false`) with an explicit
`rebuild_generation` token after improving restore conditions or increasing the evaluation budget. This is
not an in-place force flag: the token is folded into the immutable snapshot identity on both admission and
publication, including submodule providers. A fresh token produces a separate job and generation; repeating
the same token and inputs attaches to that job, even if it remains partial or failed. Omit the token for
ordinary ensures, which retain their original identity and reuse behavior. No automatic retry, global
budget identity component, schema bump, or mass reindex is introduced.

For example, the ensure body for a branch currently at a known SHA is:

```json
{
  "repository_remote_url": "https://github.com/org/repo.git",
  "commit_sha": "<current-sha>",
  "branch_name": "main",
  "expected_head_commit": "<current-sha>",
  "rebuild_generation": "budget-raised-20261006"
}
```

The token must contain 1-64 ASCII letters, digits, `.`, `_`, or `-` (`400 invalid_rebuild_generation`).
An advance requires a named branch and `expected_head_commit` equal to `commit_sha`
(`400 rebuild_head_guard_required`); sequences cannot be combined with that CAS. Alternatively,
`branch_update: "none"` builds without selecting any branch. The CAS is evaluated at publication: a
branch that moved to another commit while this request waited is left alone, and `branch_advanced: false`
reports that result. Only the named branch is selected; another branch at the same SHA keeps its existing
snapshot. Verified `act=user` callers cannot request a rebuild (`403 rebuild_not_allowed`, after visibility
and before any job exists); control-token-only operators and application callers can. Refusals and ensures
are audited; a rebuild ensure's detail includes `rebuild=<token>;identity=<hash>`.

The new generation records its actual coverage, never an assumed complete verdict. Its immutable
`coverage.rebuild` contains `generation` and `original_identity_hash` (the same inputs without the token,
not an overlay base or retention dependency). This provenance is returned by ensure/status/resolve and
the immutable symbol-page endpoint. `/control/resolve` checks identity currency with the selected token,
so a policy-compatible rebuild does not appear stale merely because an ordinary ensure omits it.

The old snapshot's data and coverage are untouched. Rebuild selection deliberately leaves the previous
snapshot published/servable, not superseded, under the existing retention rules. During staging, branch
queries continue to select the old snapshot; the new pointer and coverage become visible atomically at
publish. An in-flight reader stays on its pinned generation. An MCP cursor from before the branch changed
gets `invalid_cursor` on that branch rather than silently resuming on different data; it still works on a
branch selecting the old generation. Immutable HTTP symbol pages retain the old hash and row-id cursor
space, while federation caches address the new generation with a different hash. An ordinary ensure of
the recorded original identity can still return its old job/coverage, but cannot roll this branch back off
the explicit rebuild (including CAS/sequence attaches). A newer sequence on such an attach is still
consumed against the retained pointer, preventing a delayed event from regressing it. Reusing another explicit token is an operator
selection, not an ordered generation counter.

#### Retrying an aborted job

A terminal failed job is reused for its identity (#153), which would make a budget abort permanent: before issue
#245, every ensure of `elevenworks/monorepo` at its head attached to the aborted job 187. So the worker records
the aborting policy as a token, `v2;time=<seconds>;memory=<bytes>` (`EvaluationBudgetPolicy.Token`; the leading
version is bumped whenever the worker's degradation changes in a way that lets an aborted repository finish).
On the next ensure the service treats the failed job as **stale**, and runs it again on the same job, when:

- the job recorded an `evaluation_budget_exceeded` diagnostic with a token different from the node's current
  one (the budget, or the handling version, changed since it was aborted); or
- the job predates tokens (no such diagnostic) and its error is exactly the sandbox's abort message
  (`untrusted repository evaluation exceeded its time budget and was aborted.`, or its memory form).

Every other failed job, an abort under the current policy, and an abort that recorded no token are reused as
before. So each recorded abort is retried at most once per policy change, and nothing re-indexes in a loop. No
identity or schema changes: after this ships, job 187 runs again on the next ensure of that commit (the
ProcessStack app's nightly reconcile re-ensures it, because the branch still points at an old-identity
snapshot), with no control-token action, and no other repository re-indexes.

## Sharing unchanged projects between commits

By default the document extractor compares each loaded project with the current published head of the same repository and branch. The first index after migration 043 builds fingerprints. A later matching project maps the existing version into the new snapshot. Its symbols are loaded for binding fresh consumers. Changed dependencies invalidate their consumers transitively.

Inputs include workspace and generated text, source bytes, project and build files, restored assets, assembly references, compiler options and worker identity. Unresolved imports, unsupported projects, incomplete extraction and degraded binding prevent reuse through that dependency chain. Generator evaluation and compiling a fresh consumer can still compile dependencies. Explicit rebuilds start fresh.

Coverage and the index log report `projects_reused` and `projects_indexed`. The `snapshot_project_inputs` table records the originating branch head in `reused_from_snapshot_id` for each reused mapping. Retention moves ownership to a surviving mapping before deleting any project data. Provenance alone never keeps an old snapshot alive.

Set `SEXTANT_SERVICE_PROJECT_REUSE=0` to disable reuse for new builds. Existing shared snapshots remain readable and protected. No catalog reset is required.

## Retention & GC — the service is the lease owner (#46 / #37 / #54 / #38)

Now that the service owns the durable catalog and a `/control/retention` endpoint, it performs the
snapshot-DATA garbage collection Phase 9 deferred:

- **#46 — server-side GC of unreferenced snapshot data.** `RetentionService` computes a **protected set**
  (pending snapshots, snapshots on a non-deletable/servable generation, and branch-pointed snapshots),
  transitively expands it across `base_snapshot_id` + `snapshot_dependencies` (consumer→provider) to a
  fixpoint, and deletes only the orphaned (non-pending, unprotected) snapshot semantic rows. GC is
  **bounded** and protected-set-aware.
- **#37 — bounded, protected-set-aware source-blob prune.** The orphan source-blob prune now honors the
  same protected set instead of being per-row/unbounded.
- **#54 — providers of *retained* consumers are protected.** The protected set includes providers
  referenced by **any retained** consumer generation (not just branch-pointed heads), coupled with the
  Phase-12 published-status gate, so a historical-scope cross-repo usage query over a superseded consumer
  cannot lose provider rows GC'd out from under it.
- **#38 — single-writer lease.** Retention/publish/GC run under the `writer_lease`, so they can never race
  a live daemon/service. The lease is acquired fail-closed at `Start`, heartbeated for the service's
  lifetime, and a stale lease may be stolen so a crash never wedges the DB. **#344:** a renewal waits for the
  write lock at most `max(1 s, ttl/6)` (5 s at the 30 s TTL; native busy timeout plus a 1 s command timeout, so
  Microsoft.Data.Sqlite's 30 s default re-step loop cannot outlast the TTL, and the heartbeat, one per third of the TTL,
  gets several attempts before expiry); a busy renewal logs `warn: writer lease renewal failed ...` and is
  retried at the next heartbeat, and only a 0-row update marks the lease lost.
  **#320 — a crashed holder does not block its successor.** The lease row's companion `writer_run_state`
  (migration `032`, identity-neutral) records the holder's host name, machine id, container id, the container
  init's start time, boot id, pid namespace, pid, kernel process start time, holder kind (`service` | `daemon` |
  `cli`) and a random per-process instance id. When in doubt the lease BLOCKS until its TTL; a starting process
  takes over a still-unexpired lease at once only when it can PROVE the holder dead (same host name required):

  | Evidence | Verdict |
  |---|---|
  | Same instance id, other host, no recorded identity, no boot id on either side | block |
  | Boot id differs AND both sides have the same known `/etc/machine-id` | dead (reboot) |
  | Boot id differs, machine id unknown/different (never read inside a container: absent or image-baked) | no reboot proof; only the container proof below can apply |
  | Same boot, same pid namespace: `kill(pid, 0)` = ESRCH | dead |
  | ... pid present (0 or EPERM) with a different `/proc/<pid>/stat` start time | dead (pid reused) |
  | ... pid present with the recorded start time | alive: block |
  | ... `/proc` not trustworthy (`/proc/self` or `/proc/1` invisible), `/proc/<pid>/stat` unreadable (hidepid), other errno | unknown: block |
  | Different pid namespace, same container id, container init start time differs on both sides | dead (container restarted) |
  | ... same init start time (a nested namespace in one run), or either init time unknown | block |
  | Different pid namespace, other/unknown container id | block |

  `/proc/<pid>` being absent is never proof: `hidepid` hides live processes, so `kill(pid, 0)` is the authority.
  The takeover logs one line (holder, heartbeat age, proof) and is decided inside the `BEGIN IMMEDIATE` that
  rewrites the lease, so two concurrent acquirers cannot both win.
  **Unclean shutdown.** `Release` (service dispose) marks the run clean; the run state records why a run ended
  otherwise: `abandoned` (a drain timeout, see #148), `release_failed` (a database error at shutdown), or nothing
  (`unclean`: a crash or kill). Acquiring a lease whose previous run did not end cleanly logs, for a crash,
  `WARNING: previous <kind> run ended without a clean shutdown at ~<last heartbeat>; possible crash or kill (e.g.
  OOM)` (`service` for the service, `daemon`/`cli` for the others) and increments the durable counter
  `sextant_service_unclean_shutdowns_total` in `/control/metrics` (also `sextant_service_previous_run_unclean`,
  `sextant_service_previous_run_last_heartbeat_timestamp_seconds`, `sextant_service_stale_lease_takeovers_total`;
  JSON `crash`). An abandoned or failed-release run is logged as a `Note:` (not a crash) and counted in
  `sextant_service_abandoned_runs_total` / `sextant_service_lease_release_failures_total` instead. The counters
  live in the catalog, so a restored backup restores them too.
- **#244 — stored source text follows the file versions.** An executed pass then deletes every blob in the
  artifact volume's `source-text/` store whose SHA-256 no `file_versions` row records any more (at most
  256 per sweep), and reports the count as `source_texts_deleted` (absent on a dry run). It runs under
  the writer gate, so a blob an index stored ahead of its row is never swept.

### Maintenance loop: idle-branch retirement & scheduled retention (issue #299)

The service keeps every branch pointer it was ever asked to index, and a branch pointer protects its snapshots
from retention. Short-lived branches (agent branches created by push events, for example) would otherwise keep
their snapshots forever. A service-owned loop cleans them up.

- **The loop.** `SnapshotService` starts it in `Start` and stops it with the service lifetime (shutdown drains
  it like any other service-owned operation). It ticks every `SEXTANT_SERVICE_MAINTENANCE_INTERVAL_MINUTES`
  (default 60, `0` = off) on the service's `TimeProvider`, the first tick one interval after start. Ticks never
  overlap. A tick that throws is logged and counted (`maintenance.failures`), and the loop carries on.
- **Idle-branch retirement (every tick).** A NON-DEFAULT branch whose pointer has not moved
  (`branches.updated_at`) for more than `SEXTANT_SERVICE_BRANCH_IDLE_RETIRE_DAYS` (default 7, `0` = off) is
  retired, least recently moved first, at most `SEXTANT_SERVICE_BRANCH_IDLE_RETIRE_MAX_PER_PASS` (default 20) per
  tick. Candidates are read on an independent reader. A branch with a `queued`/`running` job that names it, an
  unconsumed branch-advance handover (#273), or an admitted branch-advance ensure is left alone. A branch is idle
  only if it also had no push activity: one whose newest `snapshot_jobs` row (any status, repository matched by
  normalized URL so a `.git` spelling still counts) was created within the idle window is kept and counted as
  `recent activity` in the tick log, since a pointer stuck behind live pushes (#400) is for the upstream heal
  pass to move, not for retirement. Activity counts job rows, so a push of an already-indexed commit (which
  reuses its job row and creates no new one) does not count as activity. Each
  retirement then goes through the same path as `POST /control/branches/retire`: a queued writer turn in
  submission order (#158), and one `BEGIN IMMEDIATE` transaction with its `retire` audit row. The audit actor is
  `idle_policy` and the detail carries `;source=idle_policy`. When the retirement applies, it re-checks
  everything: the default-branch guard, a compare-and-swap on the pointer it read (snapshot id **and**
  `updated_at`, else `retire`/`denied` `pointer_moved`), and the pending-work check (else `branch_busy`). A push
  that lands first therefore keeps the branch. Only branches whose head commit is known are retired. Only the
  pointer row goes. Retention's protected set still keeps every snapshot another branch, an open PR or a retained
  consumer reaches.
- **Re-created by its next push (retired heads, migration 030).** The branch still exists in git, so its next push
  sends `expected_head_commit` = its `before`, the head the rule retired. In the same transaction as the
  retirement, the rule records that head in `retired_branch_heads` (repository, branch, commit, time, cause
  `idle_policy`). The `expected_head_commit` compare-and-swap of a **missing** branch then also passes when the
  expected commit is exactly that retired head, on every ensure path (worker publish, reuse, handover
  resolution). The push re-creates the branch and the record is consumed: creating a branch row deletes it. A push
  expecting any other commit is still refused, as before. When the branch is then deleted upstream, the delete
  push's retire finds the branch already absent and clears its retired head, provided its
  `expected_head_commit` is that head or absent (audit detail `absent;retired_head_cleared`). A later stale push
  or reconcile expecting the old head therefore cannot resurrect it. Only idle-policy retirements record a head: a
  manual or delete-push retire means the branch is gone from git too, and recording one would let a redelivered
  stale push re-create a deleted branch. While the loop runs, every tick prunes records older than 90 days,
  even with the idle rule turned off (`retired_heads_pruned` in the tick log). After that, an idle-retired branch
  that was never pushed comes back only as a new branch.
- **Upstream-deleted branch retirement (every tick, issue #338).** After the idle rule and before reclaim, a
  repository with at least one NON-DEFAULT branch pointer is listed with a hardened
  `git ls-remote --heads --end-of-options <url>` over the same hardened environment and
  `SEXTANT_SERVICE_CHECKOUT_TOKEN` handling as a clone. The lister itself only refuses a URL with userinfo; the
  catalog URLs already passed the ensure-intake URL policy. The listing runs OUTSIDE the writer gate; only the
  retirements take writer turns. At most `SEXTANT_SERVICE_BRANCH_UPSTREAM_CHECK_MAX_REPOSITORIES_PER_TICK`
  (default 10) repositories are checked per tick, least recently checked first, and one repository is checked at
  most every `SEXTANT_SERVICE_BRANCH_UPSTREAM_CHECK_MINUTES` (default 60, `0` = off; the last-checked times are in
  memory, so a restart re-checks). The check time is the START of the maintenance tick that listed the repository,
  and a repository is due when that was at least the interval minus a tenth of it (at most 5 minutes) ago. So with an
  interval equal to the maintenance tick period, every repository is listed on every tick as long as tick jitter stays
  under that slack; a slow listing does not push the next check back. URL spellings of one repository are listed
  once. **Listing is bounded:** at most
  3 repositories are listed in parallel, each `ls-remote` has a 30 s timeout, and the whole listing phase gets half
  of what is left of the tick deadline when the step starts; repositories not listed in time stay due and are counted
  in the `upstream_branch_check` deferral. A listing still running from an earlier tick (its wait was abandoned; the
  git call ends by its own timeout and is harmless) is not started again until it finishes. State is mutated only
  by the tick after the listings return. A listing must be complete to act on: a timeout, a non-zero exit,
  unparseable output or an EMPTY head list for a repository that has pointers retires nothing, counts a listing
  failure and clears that repository's pending confirmations. A pointer is retired only when it was absent on two
  consecutive successful listings that began at most 3 check intervals apart (an in-memory map keyed by
  repository, branch and snapshot id holding the first listing's start time; a branch that reappears, whose pointer
  moves or whose confirmation is older than the window starts over). A stored branch name that starts with `refs/`
  or contains characters git ref names cannot have is NEVER retired (counted `unverifiable`). Branches with a
  `queued`/`running` job or an admitted branch-advance ensure are skipped (a branch-advance handover row alone
  no longer counts: it makes a branch busy only through a `queued`/`running` job of its successor commit, issue
  #401, and retiring a branch consumes its handovers). The retirement goes through
  the same guarded path as the idle rule (`IdleRetireGuard`: snapshot id and `updated_at` as read, so a moved
  pointer is `pointer_moved`, a busy one `branch_busy`, the default branch is refused), plus an upstream-only
  check: if any job row for that repository and branch, or the branch row itself, was created or updated at or
  after the moment the confirming listing started (the branch was re-created and ensured meanwhile), the retire is
  skipped as `upstream_activity`. Audit actor `upstream_policy`, detail `;source=upstream_policy`. **It
  records NO retired head and never clears one**, like a delete-push retire: the branch is gone from git, so a
  stale push must not resurrect it. Waiting for the writer is bounded by what is left of the tick deadline
  (`SEXTANT_SERVICE_MAINTENANCE_TICK_DEADLINE_SECONDS`; a retirement still queued is the `upstream_branch_retire`
  deferral and applies when its turn comes). Metrics: `sextant_upstream_repositories_checked_total`,
  `sextant_upstream_branches_retired_total`, `sextant_upstream_branch_retires_skipped_total`,
  `sextant_upstream_listing_failures_total`, `sextant_upstream_pass_duration_ms` (also in
  `MetricsSnapshot.Maintenance`), and one `maintenance: upstream-branch pass …` log line per tick.
- **Stale-pointer heal (same pass, issue #400).** The same `ls-remote` call returns each branch's head SHA. While
  `SEXTANT_SERVICE_BRANCH_UPSTREAM_HEAL_MAX_PER_TICK` is above 0 (default 10, `0` = heal off, clamped to `1000`),
  the pass also reads the DEFAULT branch pointers and compares each pointer's snapshot commit with the remote
  head. A pointer that differs, has no running job or queued retirement on that repository/branch, and differs
  on two consecutive listings no more than 3 intervals apart is healed by `upstream_policy`. Every heal admits
  a durable refresh marker: the listing's head is only a hint, and the turn reads the head again.
  It attaches or builds that head and rechecks it immediately before the pointer decision; both default and feature
  heals follow the verified remote head, including force-pushes and rewinds.
  A moving default head does not reset confirmation of the unchanged stale pointer.
  The heal is not awaited. At most the cap start per tick, the rest heal on later passes.
  The decision is re-made at admission (under the admission lock): a queued retirement, a running job, or a
  pointer that moved since the pass read it is skipped and counted `heal busy`, so a push admitted during the
  (possibly long) listing is never overtaken by a heal. Default and feature heals both admit durable refresh markers;
  failed identities retry under the refresh backoff policy. The request identity folds the submitted URL spelling, so a heal can re-index a commit
  once when the app's push used another spelling. A default branch is healed but never retired, and one absent
  from a listing is left alone. Metrics: `sextant_upstream_branch_heals_started_total`,
  `sextant_upstream_branch_heals_applied_total`, `sextant_upstream_branch_heals_not_applied_total`; the pass log
  line reports stale/busy/awaiting/deferred/started counts.

  Default-branch ensure advances are FIFO ahead of non-default work, including durable replay and requests that
  omit `default_branch` when the catalog knows the default. Explicit default-branch CAS ensures are plain CAS
  ensures and do not use linked-successor handovers. Every remote branch-moving ensure admits its convergence
  marker before acknowledgment, so failed intermediates trigger immediate refresh rather than waiting for the healer.
  The healer remains a backstop for both defaults and features. `branch_update: none` stays in the normal FIFO lane.
- **Orphan handover prune (every tick, issue #401).** Branch-advance handover rows whose branch has no pointer row,
  and no `queued`/`running` job or admitted advance, are deleted (`orphan_handover_prune` deferral if the writer
  is not available in time).
- **Inactive-repository reclaim (every tick, issue #291).** A repository is inactive when it has no branch pointer
  row, no `queued`/`running` job and no unconsumed branch-advance handover, and its most recent activity is more
  than `SEXTANT_SERVICE_REPOSITORY_RECLAIM_DAYS` (default 14, `0` = off) old. Activity is the latest of: the
  repository row's `created_at`, any `branches.updated_at`, any snapshot `created_at`/`published_at`, any job
  `created_at`/`updated_at`/`started_at`/`completed_at`, a handover `recorded_at` and a `retired_branch_heads`
  `retired_at`. The last one means a repository whose final branch the idle rule just retired waits the full
  period before it is reclaimed. At most `SEXTANT_SERVICE_REPOSITORY_RECLAIM_MAX_PER_PASS` (default 5) are
  reclaimed per tick, least active first. For each one the pass deletes, when present, its persistent checkout
  (submodule checkouts live inside it), its git object store directory (the submodule stores under it go too)
  and its per-repository NuGet package folder with its `.usage` record. Each directory is a direct child of its
  volume root named by `ServicePaths.RepoDirectoryName`; a name that is not one plain segment, a symlink or
  reparse point, or a plain file is refused (logged, never deleted, never followed). Directories are renamed to
  a hidden `.reclaiming-*` sibling inside the writer's turn, and deleted after the gate is released; a
  `.reclaiming-*` left by a crash is swept at the start of the next pass. The pass takes the write gate per
  repository and re-checks inactivity (including an admitted branch-advance ensure) inside it, so it never races
  an ensure or index of that repository; like scheduled retention it does not start while indexing holds the
  writer and is retried on the next tick. **Catalog rows are never deleted** (retention owns them): a later
  ensure re-clones cold and re-restores packages. The audit actor is `reclaim_policy`, the action `reclaim`, the
  scope the repository URL. The audit row is written after the delete, from what was actually removed: outcome
  `complete` with detail `reclaimed;<checkout,git_object_store,package_folder>;source=reclaim_policy`, or outcome
  `failed` with `reclaim_incomplete;<the kinds deleted>` when a move or delete failed; `cost_bytes` is the bytes
  of the directories that were deleted (measured outside the write gate). Bytes and repositories count as
  reclaimed only for a delete that succeeded. A failure on one repository is logged and counted
  (`repository_reclaim_failures_total`) and the loop carries on, and a leftover `.reclaiming-*` is retried by the
  next pass's sweep. A repository refused by a path guard is logged at most once per UTC day and does not count
  against the per-pass cap. The pass metrics are recorded only when the rule is enabled and the pass ran or
  reclaimed something (a pass whose writer turn was deferred records a `repository_reclaim` deferral instead).
  **Any branch row keeps a repository.** A repository that still has a branch pointer (for example a watched
  default branch, which the idle rule never retires) is never reclaimed, however quiet: reclaiming it would only
  force a cold re-clone and re-restore on its next push. Only a repository whose branches are all gone is
  reclaimed. A repository whose directory name is shared with a repository that is not inactive is also left
  alone. A contribution verification that reads a checkout reclaimed at that moment fails soft
  (`Unavailable`).
- **Scheduled retention (once a day).** After the tick's idle-branch and reclaim passes, the first tick at or after
  `SEXTANT_SERVICE_RETENTION_SCHEDULE_HOUR_UTC` (default 3) each UTC day runs the same bounded
  `execute=true` pass as `POST /control/retention?execute=true`. The audit actor is `retention_schedule` and the
  detail is `execute_batch;source=retention_schedule`. It runs at most once per UTC day, and a restart reads
  today's `retention` rows from the audit log, so it does not run twice. **Issue #333:** a busy writer no longer
  skips the pass. Its writer turns (plan, each batch, the audit row) take the gate's **priority lane**, so the pass
  runs on the tick even under continuous indexing; the whole pass is bounded by its budget
  (`SEXTANT_SERVICE_RETENTION_PASS_SECONDS`), and a pass that never got a turn is counted as a
  `scheduled_retention` deferral (stop reason `starved`) and retried on the next tick. A production admitted
  meanwhile waits for the current priority hold: at most the burst B plus one unit of work (the SQLite work target is 2 s),
  so a waiting production can be delayed by up to about 3 min.
  `SEXTANT_SERVICE_RETENTION_SCHEDULE=false` turns it off. Like a manual pass, it never runs `VACUUM` (#252).
  Compaction stays an offline operator action.
- **Writer gate: priority and expedited lanes (#333, #403).** The single-writer gate has maintenance-priority,
  refresh, default-branch expedited and normal lanes. A repository with default-branch work waiting gets a production
  slot before another repository can start a second default-branch production during that wait. A turn that releases
  without starting a worker preserves the repository’s place. Among eligible repositories,
  higher configured priority goes first, followed by due refreshes and FIFO order. Durable branch intents still
  govern per-branch execution order. Refreshes count toward the expedited streak. The `default_write_granted` and
  `default_write_released` logs identify the turn kind and intent, with the job ID or unused reason on release.
  The control-plane Prometheus
  histogram `sextant_repository_queue_wait_seconds` tracks elapsed time from durable or live admission to each
  actual production start, including replay and refreshes, with a repository label. Maintenance writes (the
  idle-branch retire, the retired-head prune, repository reclaim's
  catalog writes and audit, and the scheduled retention turns) take the **next turn after the current holder**,
  ahead of indexing. Default-branch ensures run ahead of feature-branch work, but after
  `SEXTANT_SERVICE_EXPEDITED_STREAK_LIMIT` consecutive default turns while normal work waits (default 8), one
  normal turn runs; maintenance priority and its existing 30-second burst bound are unchanged.
  **Scheduled retention holds a burst (#333 round 2).** A turn per batch (2 s) gave retention ~0.5% of the writer,
  because the priority lane was empty whenever the gate was released and the next production (5-10 min) won. The
  scheduled pass now runs its batches (snapshot units, tail, vacuum steps) in a loop inside ONE priority hold, each
  batch still committing and rolling back on its own, and releases at `SEXTANT_SERVICE_RETENTION_BURST_SECONDS`
  (default 120; `0` = release after every batch, the old behaviour) or when the pass is done, then queues again.
- **Maintenance during local builds.** When a local build has no open catalog transaction or reader,
  it can lend the writer during checkout, restore, load, coverage, and between indexing batches.
  An uploaded artifact for another repository gets first choice. At most one maintenance batch runs
  per checkpoint. Once maintenance has used more than 5% of the current turn's elapsed time, further
  loans wait until the build has earned more time. A batch already running can finish.
  Scheduled retention uses the usual 2 s snapshot batch target. It skips the build's repository and
  every provider repository registered by that run, including candidates whose removal would
  withdraw a snapshot in one of those repositories. They stay on the plan for a later turn.
  Global file and source-text sweeps, generation and API history cleanup, and vacuum wait for a
  regular writer turn. The bounded prune of expired refresh and settled intent history can also
  borrow a checkpoint within the same tick deadline. No external worker configuration is needed.
- **Retention between productions (#470).** A scheduled pass makes its plan available while waiting
  for the writer and between passes. After an actual default-branch production finishes, the holder
  spends up to `SEXTANT_SERVICE_RETENTION_INTERLEAVE_SECONDS` on that backlog before releasing the gate.
  A queued priority burst can follow this slice. Attachments and unused turns do not trigger it.
  The gate still chooses the next production using the same repository and lane ordering.
  Both paths resume the same in-memory cursors and recheck protection inside each transaction.
  The next plan picks up newly eligible generations after the current snapshot list drains or on restart.
  Each slice logs one `retention_interleave` line with duration, deletion counts, stop reason and work left.
- **Tail progress.** While snapshots remain, a scheduled pass or slice gives source texts a bounded
  sweep and runs ledger, API history and orphan file work in separate transactions from snapshot GC.
  Referenced ledger rows are checked again after snapshot deletion. The slice reserves up to a tenth
  of its budget for these database batches, checked between batches. Existing unit and batch caps apply.
  A slice keeps deleting until less than one more row chunk fits (twice its longest batch, at least 2 s),
  so it uses the seconds it is configured for (#485). If preparing the source-text lookup does not
  fit the share, it is not tried again while snapshots remain that UTC day; the pass that drains the backlog
  does it with the rest of its own budget.
- **Disk pressure.** `sextant_data_volume_free_ratio` measures space available to the service on the
  catalog filesystem. The `data_volume_low` alert warns below 15% and becomes critical below 8%.
  An unavailable reading omits the gauge and alert.
- **The pass budget counts writer-held time.** `SEXTANT_SERVICE_RETENTION_PASS_SECONDS` is spent only while the
  pass holds the writer, never while it waits for a turn. A pass that ends `more_remaining` after making progress
  is continued after `SEXTANT_SERVICE_RETENTION_CONTINUE_MINUTES` (default 5; `0` = wait for the next interval tick)
  instead of the hourly tick; the no-progress caps still apply. The continuation waits at least as long as the previous
  pass took (never less than the continue interval) and is capped at 100 continuation ticks per UTC day; after that the
  pass continues on the interval ticks. A pass that never got the writer before the tick deadline (zero batches, stop
  reason `starved`, e.g. productions longer than the deadline) keeps the day open and does **not** count toward the
  no-progress cap; only the UTC day bounds it, so retention runs once the writer frees. The audit row of a completed
  reclaim has its own 5 s writer wait, independent of the tick deadline.
  An idle-branch retire is answered `branch_busy` while a branch-advance ensure of the same repository and branch is
  admitted, since the priority lane could otherwise run it before that earlier ensure.
- **Every maintenance tick has one deadline.** All steps share `SEXTANT_SERVICE_MAINTENANCE_TICK_DEADLINE_SECONDS`
  (default 900, clamped to 86400); each step waits for the writer for what is left of it, so the loop never blocks
  longer than that. A step that cannot get its turn in time is **deferred to the next tick** with one log line
  (`maintenance: <step> deferred ...`) and the later steps still run. A deferred retire stays queued as a
  service-owned write and still applies its own guards (CAS, default, pending work) when its turn comes; it is
  counted (`idle_branches_retired_total` / `idle_branch_retires_skipped_total`) when it applies, and the next tick
  leaves a branch with a queued retire out of its candidates, so the queue never grows duplicates.
- **Observability.** Each tick logs one line for the idle-branch pass (retired / idle / busy / attempted /
  skipped, duration), one for the reclaim pass (repositories, bytes freed, inactive, skipped, failed, duration)
  and one for a scheduled retention pass (deleted snapshots, file versions and source texts,
  duration, `more_remaining`). `GET /control/metrics` reports a `maintenance` block: `ticks`, `failures`,
  `idle_branches_retired_total`, `last_idle_branches_retired`, `last_idle_pass_at_unix_ms`,
  `last_idle_pass_duration_ms`, `repositories_reclaimed_total`, `repository_bytes_reclaimed_total`,
  `repository_reclaim_failures_total`, `last_repositories_reclaimed`, `last_repository_bytes_reclaimed`,
  `last_reclaim_pass_at_unix_ms`, `last_reclaim_pass_duration_ms`, `scheduled_retention_runs`,
  `scheduled_retention_skipped_busy` (always 0 since #333, kept for dashboards), `maintenance_writer_turns`,
  `maintenance_writer_wait_ms_total`, `maintenance_writer_wait_ms_max`, `maintenance_deferrals` (per step) and the latest
  scheduled pass (`last_scheduled_retention_*`). The Prometheus text adds the `sextant_maintenance_*`
  (including `sextant_maintenance_writer_turns_total`, `sextant_maintenance_writer_wait_ms_total`,
  `sextant_maintenance_writer_wait_ms_max` and `sextant_maintenance_deferrals_total{step=...}`),
  `sextant_idle_branches_retired_*`, `sextant_repositories_reclaimed_total`,
  `sextant_repository_bytes_reclaimed_total`, `sextant_repository_reclaim_failures_total` and `sextant_scheduled_retention_*` gauges. The counters are per service
  instance. The startup log prints the effective policy.

### Bounded retention contract (#127 / #252)

`POST /control/retention?execute=false` is a **read-only, point-in-time plan** on an independent WAL
reader: no writer gate, lease acquisition, deletes, audit writes, migration, or VACUUM. It reports eligible
generations/snapshots/projects, API rows, and *currently* orphaned file versions. File versions newly
orphaned by future cascades are not simulated. `reclaimed_bytes_known: false` means no physical-space
estimate is available; `reclaimed_bytes: 0` is not a claim that nothing can be reclaimed.

`?execute=true` has a **per-pass work budget, including writer-queue wait**, and releases the
service writer between transactions. The budget is 10 s by default for the interactive call; `?seconds=N`
raises it up to `SEXTANT_SERVICE_RETENTION_PASS_SECONDS` (default 600, capped at 3600), which is also the budget
of the scheduled daily pass (issue #303).

**Planning and rollout (#504).** API history uses two seeks per distinct commit on
`ix_api_surface_git_commit` to find the next commit and its newest capture. The protection closure still
reads snapshot and run metadata. Migration `046_retention_blob_lookup` builds an identity-neutral expression
index over `file_versions` once, synchronously before startup completes. No snapshot rebuild is needed.
Allow space for the index, temporary sort and WAL. A local synthetic million-row build took about 1.3 seconds
and 25 MB of index space. Budget minutes on a large busy volume and time a copy first. File-version count
and storage throughput matter more than total catalog size.

The scheduled log includes `rows_deleted` (direct catalog deletes, including partial chunks),
`reclaimed_bytes` (SQLite pages freed for reuse), `max_hold_ms` and `eligible_snapshots` (plan candidates
left to recheck). `eligible_files_min` and `eligible_texts_min` are lower bounds from the latest sweep,
looking ahead at most 64 entries after the delete cap. Zero can mean no further orphan in that sample.
`unknown` means no observation. Exact totals would require scanning the catalog and blob store.
Compare these with actual volume growth across several days, since freed pages can be reused immediately.

**Plan, then batch (issue #303).** The pass first computes its plan on a read connection, with no writer held: the
protected set (pending snapshots, branch pointers, open PRs, uncertain ownership, and everything they reach over
`base_snapshot_id` and `snapshot_dependencies`, plus every provider a retained consumer reads) is two recursive-CTE
closures over a temp edge table, not managed fixpoint loops, so it scales to a catalog of tens of thousands of
snapshots. Each batch then runs under `BEGIN IMMEDIATE` and **re-verifies every candidate with direct checks**:
still not pending, still on the generation it was planned on, and that generation is not staging, not the servable one
and not provider-protected (a snapshot on a deleted generation only), not pointed at by any branch or open PR, and
neither it nor any snapshot that reads it (base or provider) is outside the candidate set. An API-history commit is
re-checked against the protection set and the keep window (newest `api_snapshot_keep_commits` by latest capture).
A candidate that fails is skipped (`snapshots_skipped`), never deleted, and a snapshot created after the plan is never
a candidate. At most one project cascade/one orphan snapshot, 256 run rows, 256 API rows, and 256 orphan file
versions go in one batch. The report carries `batches` and `max_batch_writer_hold_ms`. A pass that stops on its
budget reports what it computed and deleted so far (the counts are not zeroed); the next pass recomputes the plan and
continues. API-history discovery gets at most half of what is left of the budget and is deferred to the next pass if
it does not fit, so it can never keep snapshot GC from progressing.
SQLite's progress handler interrupts long planning/deletion statements at a **2-second batch work
deadline**; an interrupted batch rolls back whole.

**Chunked project deletion (issue #252).** A snapshot project version is no longer deleted by one FK cascade. Each
batch deletes at most `RetentionService.ProjectChunkRows` (512) rows of the snapshot's first remaining project
version, in this order: its occurrences, comments and API-surface rows; then its symbols in groups of 256 (with the
occurrences and relationships that target or originate from them); then its file versions and files; the project row
last. A batch is one transaction, so the writer is released between chunks, and the candidate is re-verified at the
start of every chunk. A half-deleted project version is already withdrawn (never published, never served) and its state
is in the catalog itself (the first project still present), so the next chunk, in this or a later pass, continues it;
the snapshot row goes only once its last project is gone. `project_chunk_rows_deleted` in the report counts the rows.
**Writer holds and retries (#504).** The scheduled pass and post-production slice try a snapshot chunk
before the source-text or ledger sweep. The scheduled work budget counts time holding the gate. The tick
deadline still bounds queue waits. If no turn is granted, the in-memory plan remains available to the next
slice or pass. Each chunk commits and releases the SQLite writer independently, including within a gate burst.
The SQLite progress handler bounds verification and chunk work to about two seconds in total. A lower
`SEXTANT_SERVICE_RETENTION_UNIT_MAX_SECONDS` still applies. When the hold budget interrupts a chunk,
retention rolls it back and halves the row limit on the same plan, down to one row. A unit still too slow at
one row or exceeding a lower configured cap is reported as oversized and deferred until the next UTC day.
The timer cannot preempt a blocked filesystem call, commit or rollback. Cancellation (including the end of the pass budget) still
interrupts a unit and rolls the batch back as `time_budget`. Native lock waits are 100 ms per attempt
with a one-second command retry limit. Request cancellation stops subsequent work and rolls back an
in-progress batch; earlier committed batches remain applied and have `retention`/`complete` audit rows
with detail `execute_batch`. A queued publish runs before the next retention batch.

**Pass time contract (issue #321).** Active work is bounded by its budget (`?seconds=` / `SEXTANT_SERVICE_RETENTION_PASS_SECONDS`)
plus a margin. A new deletion unit starts only while its cap (the unit cap, or half the pass when shorter) still fits in
the remaining budget, except that **the first unit of a pass always starts**, so a pass whose planning used most of its
budget still deletes. What may overrun the budget, in the scheduled pass: the closing audit row waits at most 3 s for the
writer, the post-vacuum WAL checkpoint at most 5 s, and a batch in flight at the limit rolls back within about 2 s, so a
scheduled pass allows budget + 10 s in addition to planning and gate waits (`RetentionPassMargin`, the sum of those three). A skipped audit row leaves no
"done" row, so the day stays open like after a crash; it is reported as `audit_skipped: true` in the response and counted
in `maintenance.retention_audit_skipped` / `sextant_retention_audit_skipped_total`. An interactive
`POST /control/retention?execute=true` waits up to 30 s for the audit row (a human is waiting anyway), so it may run up to
budget + 30 s + the other two terms. `timings` splits writer wait from work for every step, including the audit and the
post-vacuum checkpoint. A pass whose planning finished but that stops on its budget or the unit-start rule before deleting anything reports
`stop_reason: unit_budget`; a pass cut off while still planning reports `plan_budget` instead (below). The scheduler continues
either on the next tick, at most 3 times in a row, then closes the day (a day closed after `plan_budget` stops logs
`retention planning did not finish within the pass budget on N consecutive passes; the day is closed`).

**Dry run (issue #335).** `POST /control/retention` without `execute` plans on its own read connection and holds no writer,
so its default budget is **60 s** (an executed pass keeps 10 s), settable with `?seconds=N` and capped by
`SEXTANT_SERVICE_RETENTION_PASS_SECONDS` like an executed pass (a ceiling below 60 lowers the default to it). Because it holds no
writer it never blocks indexing, but it does hold **one read transaction for up to its whole budget**, which pins the WAL (a checkpoint
cannot truncate past it) for that long; so only one dry run runs at a time, and a second concurrent one is refused with
`409 {"status":"busy","reason":"retention_dry_run_running"}`. Give the client a timeout above the dry-run budget (at least 70 s for the
default).
Every report carries `plan_complete` (`true` when planning finished, `false` when it was cut off) and `plan_ms`, how long planning ran
(set on every path where planning ran, dry run or executed; absent only where it did not, such as a source-text sweep slice), so you can see where the budget went.
A dry run that finishes planning with nothing eligible reports `more_remaining: false` and no `stop_reason`. If planning does not
finish, the report says `plan_complete: false`, `more_remaining: true`, `stop_reason: plan_budget` and the counts known so far, which are
lower bounds (the CLI prints `planning did not finish; counts are lower bounds`): raise `?seconds=`.
An executed pass whose plan does not finish reports `plan_budget` too (instead of `time_budget`); the scheduler treats it like the other
budget stops (it continues, bounded by the no-progress cap).

`more_remaining: true` means another pass may be needed, and every such response names a `stop_reason`:
`plan_budget` (planning itself, i.e. the classification, API-history discovery or file-sweep planning, did not finish within the budget, so nothing is known to be eligible or not; see below), `time_budget` (planning finished and the pass budget ran out while deleting), `unit_budget` (see above), `batch_budget` (one batch hit its own 2 s cap while the pass still
had time), `sweep_budget` (the blob sweep did), `api_deferred` (API-history candidates could not be planned or verified in
time; the next pass does them), `sqlite_busy`, `vacuum_budget` (free pages are left; wins over `api_deferred`,
`sweep_budget` and `work_remaining` when pages were vacuumed), `source_text_cap` (more orphan source-text blobs than one
pass deletes), `source_text_undeletable` (a blob would not delete; the scheduler closes the day), `source_text_error`
(the source-text store could not be enumerated or an IO error cut the walk; also closes the day; after an IO error part-way
through a shard the cursor moves past that shard, so the next slice does not stop at the same blob again),
`source_text_keys_budget` (the source-text slice ran out of its lookup preparation budget, which is at least one 2 s batch whatever the
pass has left and at most the pass budget plus that; it deletes and walks nothing, so it is not progress, but like the other
budget stops the scheduler continues it only a bounded number of times in a row) and `work_remaining`
(a fallback when no other reason applies). These explicitly report bounded deferral, not completion. A tail step
(one API commit, one file-version span) that runs past the 2 s batch cap with nothing done is halved and retried, and at the
smallest size is skipped with one log line: an API commit for the rest of the UTC day, a file-version span until the sweep wraps (the sweep's cursor is in memory, so a restart also starts it over). The response also carries `left_work`, a one-line
summary of what each step still has queued (e.g. `snapshots=0 runs=0 api=0 files=cursor@120 texts=more`); it is additive,
null on a dry run, and clients that do not know it can ignore it. The orphan-blob sweep examines at most 256 spans of 4096
`file_versions` ids per pass and resumes from a shared in-memory cursor, so a very large table is swept over several
passes without a stop reason (`left_work` then shows `files=cursor@<id>`). The source-text sweep (#336) walks the store in ordinal order (shard, then blob name) from a service-lifetime in-memory cursor
(a restart starts at the first shard), so successive 2-second slices continue where the last stopped and wrap after the last
shard. Each blob gets an indexed lookup of its 16-byte hash prefix in the same writer turn as its delete.
This protects a blob written ahead of its `file_versions` row. Only files inside shard directories
(`<root>/<2 hex>/`) are swept: blobs, `Put` temp files and the temp names `TryGet` moves a corrupt blob to all live there.
A completed cycle with no stop reason reports `texts=0` whether or not it found an orphan. A timed-out plan also sets these fields; its empty
counts are **not** a complete plan. Execution's `reclaimed_bytes_known: true` reports freed pages reusable
by SQLite, **not a smaller database file**. No full VACUUM runs on the hot path. A catalog created with
`auto_vacuum = INCREMENTAL` (every new catalog; `IndexDatabase` sets it before the first table exists) gives disk back
at the end of an executed pass: adaptive `PRAGMA incremental_vacuum(N)` steps (#344: N starts at 256 pages, doubles while a step takes under half of `SEXTANT_SERVICE_VACUUM_TARGET_HOLD_MS` (default 1000), shrinks proportionally past 1.5x of it, clamped to 16..8192, so a slow catalog holds the lock about a second per step instead of up to 140 s), each its own
writer turn so a queued publish goes first (a step is recorded as one `incremental-vacuum` write-lock hold; the PRAGMA waits for
and holds the lock in one call, so its duration may include the busy wait), then one non-blocking `wal_checkpoint(TRUNCATE)` (the busy wait is zero for
that call, so a reader pinning the WAL makes it return busy at once; it is logged and retried next pass). Vacuuming stops
a 2 s safety margin before the pass limit, and the checkpoint runs on the service lifetime, not the spent pass token.
`pages_vacuumed` reports it; a pass that
spends its budget with free pages left reports `more_remaining` / `stop_reason: vacuum_budget`. On a catalog created
before this change (`auto_vacuum = NONE`) the step is a no-op and freed pages are only reused; switch it once with the
offline `sextant catalog compact` ([runbook](runbooks.md#runbook-offline-catalog-compaction-sextant-catalog-compact)).
A pinned reader can still grow the WAL.

**Scheduling contract.** Safe to run daily and cheap to continue: every pass is bounded by its work budget, every
transaction is bounded (a batch, a project chunk, a vacuum step) and the writer is released between them, so indexing
publishes interleave. The maintenance loop runs the scheduled pass once per UTC day from
`SEXTANT_SERVICE_RETENTION_SCHEDULE_HOUR_UTC`; a pass that stops with `more_remaining` after making progress (rows deleted,
chunk rows deleted or pages vacuumed) stays due and is continued after `SEXTANT_SERVICE_RETENTION_CONTINUE_MINUTES` (default 5), until a pass finishes or
makes no progress. Progress means the planned backlog shrank (snapshots, project versions, API commits, project chunk
rows), the file-version sweep cursor or the source-text walk advanced, or pages were vacuumed; file versions or source
texts freed by ongoing indexing alone do not count (#336). **Each sweep runs one cycle per scheduled day:** the day's first
scheduled pass starts both of the scheduled passes' own cursors (separate from the manual passes' cursors) at the beginning, the scheduled pass and its continuations keep a sweep open (more
remaining, `sweep_budget`) until its cycle reaches the end, and a sweep that has finished its cycle is skipped by the
later passes of that day (`files=0` / `texts=0`, not more remaining). Two sweeps that finish on different passes
therefore cannot keep the day open under steady churn; blobs orphaned after a sweep passed them wait for the next day's
cycle. The scheduled day is the day whose scheduled pass started the continuation chain, so a chain that runs past 00:00
stays one day; only the first pass of the next scheduled day starts both over. Manual `POST /control/retention` passes keep
sweeping a slice per call from their own cursors and never read or change the scheduled cursors or the day's state (held in memory; a restart costs at most one
more cycle). Repeated bounded passes converge to the same state as one unbounded pass.

Branch pointers, open PRs, pending retry snapshots, and their transitive overlay/provider closure are
never eligible. Restaging a retry binds `snapshots.run_id` to its new publishing run in the staging
transaction; immutable re-selection preserves ownership. For existing catalogs with a complete/superseded
snapshot bound to an abandoned or missing run, retention **conservatively retains** the snapshot and its
dependencies: no migration, repair, or destructive inference from a stale pointer.

These are cooperative work bounds, not real-time guarantees on filesystem I/O or SQLite rollback.
A single project cascade that cannot finish within the deadline is deferred rather than partially
deleting a potentially servable snapshot. Repeated `more_remaining`/`time_budget`/`plan_budget` responses require
operator investigation; do not loop blindly. Since issue #299 the service's own [maintenance loop](#maintenance-loop-idle-branch-retirement--scheduled-retention-issue-299)
submits **one** bounded `execute=true` pass a day (budget `SEXTANT_SERVICE_RETENTION_PASS_SECONDS`, default 600) (from `SEXTANT_SERVICE_RETENTION_SCHEDULE_HOUR_UTC`, default
03:00 UTC; `SEXTANT_SERVICE_RETENTION_SCHEDULE=false` turns it off) and records its report in the logs and
`/control/metrics`. It never loops on `more_remaining`.

Multi-project snapshot GC withdraws publication (`failed`, NULL run/publish pointer) atomically with
the first project deletion, including every affected downstream consumer/overlay, transitively and
cycle-safely. A provider cascade can remove a consumer's dependency edges and occurrences, so invalidating
only the provider would leave damaged consumer data reusable. These tombstones remain eligible across
batches even for a quota eviction within a retained run. An intervening ensure must **rebuild**, never
re-select half-collected data; restaging assigns a new run and pending protection immediately stops
further collection. Ledger rows owned by surviving snapshots (including retained providers/bases on
expired runs) stay until those snapshots are collected, so normal GC never manufactures a legacy
NULL ownership pointer and permanently protects healthy data.

## Snapshot source text (#244)

Reference snippets (`context_snippet`, `source_context`) and `include_source` blocks come from the bytes
the snapshot indexed, never from the repository's checkout: that checkout is shared by every branch and
pull-request head of the repository, and a later index moves it to another commit. As the worker hashes
each file for its `file_versions` row it also stores the bytes, Brotli-compressed, in
`<artifact-root>/source-text/<2 hex>/<sha-256 hex>.br` (content-addressed, so identical files share one
blob; a file over 16 MiB is not kept). A query reads the blob for the file version's recorded hash and
serves it only when the decompressed bytes hash to it; a blob that does not is deleted, so the next index
stores the content again. Storing a file whose blob is already present writes nothing and reads nothing
(issue #270: a re-index stores every file again, and verifying each blob decompressed and re-hashed it).
Only a project indexed from a checkout on this service
reads the store: a contributed project's hashes come from the client, so a contribution naming another
repository's file hash must not read its text. When there is no verified blob (a snapshot indexed before #244
whose content no later index stored, a reused provider, or an overlay) or the project was contributed, it falls
back to the checkout file, again only when its hash matches, and otherwise returns the location without text.
No schema or identity change: an old snapshot serves text again once its files are stored.

## Remote snapshot federation (#51)

Phase 11 built the **local** federation planner, immutable-snapshot pinning, and a base-snapshot-source
seam. This service provides the **remote** half:

- `GET /query/snapshots/{identityHash}/symbols` serves one immutable page of a snapshot's symbols by its
  portable identity hash, with a stable cursor (result **paging**), from a short-lived per-request read
  connection.
- `RemoteHttpBaseSnapshotSource` is the client seam Phase-11's planner slots into. It is **cache-first**
  (**caching by snapshot id** via `SnapshotPageCache`, a bounded LRU keyed by `{identityHash}:{cursor}:
  {limit}`), enforces a per-request **timeout** (linked CTS), and on timeout / connection failure / 401 /
  403 raises `RemoteSnapshotUnavailableException`. A page already in cache is served **without contacting
  the peer** — the transparent **offline fallback** to a cached base.

## Provider-snapshot growth is immutable (#53)

A provider snapshot that *gains* a project after publish must never mutate an already-complete generation
(the same immutability contract as Phase 9/10/12). A late-referenced provider project produces a **new
pending** provider generation and republishes atomically; `MarkComplete` is a guarded no-op on a snapshot
that is already complete. `ProviderGrowthImmutabilityTests` is the regression.

## Observability (criterion 5)

The service exposes a **clean, dependency-free** observability surface on the **control plane only** — every
signal is operator data, so none of it is reachable with a query token (criterion-1 leakage guard: audit
rows and per-repository cost would otherwise reveal repository/snapshot existence and cross-tenant counts).
For the same reason a user caller (`act=user` assertion) on the control plane is refused with
`403 caller_not_allowed` on metrics, audit and pilot (issue #193), so it can never read other callers' audit
rows.

Metrics and reports wait up to 1.5 seconds for collection after resolving grants. Concurrent callers
with the same visibility share the work. If it takes longer, collection continues and the endpoint
returns the last result for that scope (up to 64 scopes per endpoint). Check `X-Sextant-Age-Seconds`
for the age of the returned snapshot, including reports served from the ten-minute cache.
Before the first result, HTTP 503 (with `Retry-After: 30`) carries `{"status":"incomplete","measured":false}` for JSON metrics
or `{"status":"incomplete","counts_complete":false}` for reports. Prometheus gets only
`sextant_metrics_measured 0` until a snapshot exists, then `sextant_metrics_measured 1` alongside
the measured series. Use `time() - sextant_metrics_collected_timestamp_seconds` for age in PromQL.

A report caller that cannot retry (a once-a-day email) can pass `GET /control/report?wait=<seconds>` to wait
longer for the computation, up to 55 seconds, so a freshly started service still answers with a report
instead of the incomplete 503.
Volume and total byte series are omitted until all volumes have been measured. A slow refresh can leave the last result several
poll intervals old, so check the age before acting on it.

- **`GET /control/report`** is the operator status report the `sextant` app emails daily: which repositories are
  indexed and how much. Authorization is exactly `/control/metrics`: the control token; an assertion-less call
  (the operator) sees every repository; an application caller sees only the repositories its tenant holds a
  tenant-wide grant for (`RepositoryGrantKey.IsVisible`; a granted repository the catalog has never seen is listed
  as `none`); a caller with no tenant sees none; a user caller is `403 caller_not_allowed`. Snake_case JSON, built
  in memory and sent whole, so it always ends in a complete object. Fields:
  - `generated_at`, `truncated` (more repositories than `ReportMaxRepositories`, default 500, or the no-code
    list was cut at `ReportMaxNoCodeJobs`, default 10,000), `counts_complete` (false when the time budget ended
    before every count was measured; the unmeasured count is left out).
  - `repositories[]`, ordered and cut by label (ordinal), one per default branch: `repository` (scheme, host, path
    only, `DefaultBranchFreshnessTracker.LabelOf`), `branch`, `commit` (12 chars; shown for complete, partial,
    unknown, superseded and pending), `indexed_at`, `verdict` (`complete`, `partial`, `unknown` = complete
    snapshot with no stored coverage row, `superseded` or `pending` = the default branch's snapshot is not
    servable, `no_supported_code`, `none`), `projects_indexed`, `projects_excluded` (from the coverage row),
    `documents`, `symbols` (counted only for complete, partial and unknown), `lag_seconds` (explicit null when
    unknown), `lag_unknown`, `behind_remote` (true, false or null: the indexed commit against the last remote head
    the freshness tracker saw; `lag_seconds: 0` alone does not mean current, because the lag counts from when the
    indexed commit was first observed not to be the remote head, and a process restart resets that clock), and `gap_reasons`: fixed
    categories only, at most 5, empty unless partial (`projects_not_loaded`, `projects_partially_loaded`,
    `projects_not_indexed`, `projects_not_fully_extracted`, `projects_degraded`, `solutions_unusable`,
    `submodules_unpopulated`, `scan_errors`, `load_failures_unattributed`, `time_budget_exhausted`, `other`).
    Coverage reason text is never reported.
  - `totals`: `repositories`, `by_verdict`, `projects_indexed`, `documents`, `symbols` (sums of the measured
    values) and its own `counts_complete` (false while any counted repository has an unmeasured count). There is
    no `references` count: counting `occurrences` can stall on a large catalog.
  - `last_24h`: `jobs_by_outcome` and `repositories_reindexed` for the listed repositories only (the same window and
    filter as `recent_jobs`), and `truncated` (the list was cut, so these cover part of the caller's repositories).
    Tool query counts are **not** reported: the service counts queries only since process start.
  - `storage` (`catalog_bytes`, `catalog_free_ratio`): operator only; omitted for an application caller.
  - **Cost and bounds.** Reads only, never the write gate. At most one report computes at once; a concurrent
    request for the same caller scope shares its result, another scope waits its turn. A complete report is cached
    whole per caller scope for 10 minutes; an incomplete one is only a fallback while the next request continues counting. Each
    count (`snapshot_projects`, `ix_files_path`, `ix_symbols_project_access`: covering index range counts) is its own
    short read on its own connection, so no read transaction stays open across counts. A finished count is cached by
    snapshot at once (immutable; 20,000 entries), and counting goes to the least recently attempted repository
    first, so one that never finishes cannot starve the rest. The computation belongs to the service: it stops at
    `ReportBudget` (default 30 s) or shutdown even if the caller is gone; an overrun of the cheap reads within the HTTP wait answers
    `503 {"status":"unavailable","reason":"report_timeout"}`. Measured on a read-only copy of the 27 GB catalog (9
    default snapshots, up to 152 projects, 9,071 documents, 147,732 symbols): every count was 0.00 to 0.08 s
    (documents at most 0.08 s, symbols at most 0.03 s, projects 0.00 s), possibly with a warm page cache.
- **`GET /control/metrics`** returns a point-in-time [`MetricsSnapshot`](../src/Sextant.Service/Observability/MetricsSnapshot.cs):
  indexing latency (worker run time), queue delay (wait before a worker claimed a job), success &
  completeness rates, worker capacity, storage (catalog + artifact + cache + checkout bytes), cache reuse
  (idempotent-ensure attach rate + federation page-cache hit rate), and query latency (p50/p95/max). Add
  `?format=prometheus` for text exposition a scraper/dashboard can ingest directly. Alerts are evaluated
  over the snapshot (`queue_delay_high`, `low_success_rate`, `low_completeness_rate`, `worker_exhaustion`,
  `storage_pressure`). The existing `jobs` block retains cumulative counts/rates and the cumulative `sextant_job_success_rate`
  gauge is informational only; `low_success_rate` uses the 24 h rolling-window rate below. A separate `recent_jobs` block reports terminal jobs by `completed_at`
  over a rolling 24-hour window (`window_start_unix_ms` inclusive, `window_end_unix_ms` exclusive),
  including bounds, sample count and recent rates. `sample_count` includes all terminal outcomes.
  Both rates and the minimum-sample gate use only `complete + partial + failed`. Unsupported and
  cancelled jobs remain visible separately. With no eligible jobs both rates are null.
  `low_success_rate` counts complete and partial publications as successes. `low_completeness_rate`
  and pilot `snapshot_completeness` count only complete publications in the numerator. The existing `AlertThresholds` programmatic
  configuration sets `CompletenessRateWarn` (default 0.90), `CompletenessRateCrit` (0.50), and the shared
  `SuccessRateMinSamples` (5). Rates strictly below a threshold fire; equality does not cross that
  threshold. With fewer than the minimum recent samples, completeness is not assessed, not proven healthy.
  The recent job metric reflects recorded outcomes completed in that window, not a fresh audit of
  historical coverage rows. The cumulative no-sample rate value of 1.0 remains for wire compatibility;
  it is not used as evidence of recent health.
- `sextant_branch_intents_coalesced_total{kind}` counts replaced pending `ensure` and `refresh` intents since
  process start. Coalescing is committed durably before the counter is incremented.
- `jobs.queued_ensures` reports depth and oldest age in seconds for the total, expedited and normal lanes,
  including waiting admissions in memory and durable `queued_ensures` rows. Prometheus exposes
  `sextant_queued_ensures_depth` and `sextant_queued_ensures_oldest_age_seconds` by lane.
- **Job phase timings (issue #267).** Every job the worker produces records where its time went, in
  [`snapshot_job_timings`](../src/Sextant.Store/Migrations/028_snapshot_job_timings.sql) (migration 028, a
  job-telemetry table and so identity-neutral: adding it re-indexes nothing). `GET /control/status/{job}` returns
  them as `timings`:
  - Timings are recorded after the job's result, so failing to store them never changes a job's outcome.
  - `total_ms`, `cpu_ms` (this process, all threads, including concurrent query traffic) and `child_cpu_ms`
    (child processes that exited during the job, such as restore runs and MSBuild BuildHosts; read from
    `/proc/self/stat`, so null where `/proc` is unavailable).
  - `phases`, in execution order: the worker's `checkout`, `sdk_pin`, `restore`, `load`, `coverage_scan`, then the
    indexer's (`registering_projects`, `extracting_symbols`, `extracting_occurrences`, …, with `projects` and
    `status`), then `indexer_other`: the indexer's time outside its phases (setup, the publish transaction,
    post-publish maintenance, and a phase a failure interrupted before it was stamped), with `cpu_ms` null because it
    is not measured. Each phase has `wall_ms`, `cpu_ms` and `child_cpu_ms`; `cpu_ms / wall_ms` is the parallelism it
    achieved. The service does not count the catalog's rows after a job (the harness does), so recording timings
    adds no catalog scan.
  - `load`: `mode` (`solution`, one `OpenSolutionAsync`; `union`, the multi-solution union in one pass plus any
    project opened individually, issue #268; or `union_per_project`, every project opened individually),
    `wall_ms`, `projects_loaded`, `projects_opened` (the individual opens), the slowest individual opens (`slowest_opens`, with the projects
    each open added to the workspace through its references), and `build_hosts`: the BuildHost processes the load
    started (descendants whose command line contains `BuildHost.dll`: `launches`, `peak_concurrent`,
    `peak_resident_bytes`), sampled from `/proc` every 250 ms. The counts are approximate: a process shorter than one
    sample is missed, and a child a BuildHost forks carries its command line until it execs. Null where `/proc` is
    unavailable. The sandbox's memory watchdog sees only the
    service process; this is where BuildHost memory shows.
  - `slowest_projects`: the ten slowest projects of the extraction phases, each split into `compile_ms`,
    `analyze_ms` and `persist_ms`. In `extracting_occurrences` a producer compiles and analyzes while a single
    consumer persists, so the three overlap across projects and their sum can exceed the phase's wall time.

  `GET /control/metrics` aggregates them as `phase_latency`: each phase's wall-time `count`, `p50_ms`, `p95_ms` and
  `max_ms` over the 200 most recent jobs that recorded timings, in the order a job runs them (Prometheus: `sextant_job_phase_p50_ms{phase=…}`
  and `sextant_job_phase_p95_ms{phase=…}`). A job that failed before a phase has no entry for it.
- **`GET /control/audit`** serves the durable [`audit_log`](../src/Sextant.Store/Migrations/020_audit_log.sql)
  (migration 020): who did what to which repository scope, with what outcome and at what worker cost.
  The actor is stored as a **non-reversible hash**, never the raw token; the raw secret never touches the DB.
- **`GET /control/pilot`** evaluates the pilot-readiness gate (see runbooks). Its `snapshot_completeness`
  check uses the same warning threshold and sample minimum, is advisory for trusted single-tenant
  workloads, and blocking for untrusted multi-tenant workloads. Missing/insufficient samples fail this
  check as "not assessed"; an active critical completeness alert still blocks either workload through
  the existing `no_critical_alerts` check.
- **Traces:** ensure / retention / backup emit `System.Diagnostics.Activity` spans on the
  `Sextant.Service` `ActivitySource`, so an operator can wire OpenTelemetry without any code change.

Observability is **optional** — the local stdio MCP path and standalone local indexing never construct any
of this and stay byte-identical (criterion 6 / zero service dependency).

## Backup, restore & disaster recovery (criterion 6)

A backup captures the two durable, non-reconstructable stores and **nothing else**:

- the **catalog** database, copied with SQLite's **online backup API** so it is a transactionally
  consistent point-in-time image even while the writer is active (no torn WAL); and
- the immutable **artifact** volume (published snapshot outputs).

Worker scratch (ephemeral) and the checkout/cache volumes (reconstructable from Git / federation / package
feeds) are not backed up, and **secrets are never written** into a backup — the `manifest.json` records a *credentials
boundary* listing the environment variables an operator re-provides on restore.

```bash
sextant service backup   /backups/2026-09-19   # consistent catalog + artifact copy
sextant service restore  /backups/2026-09-19   # lay catalog + artifacts back down (offline)
sextant service                                # start: migrate → recover → reconcile → RE-ENFORCE authz
```

Restore refuses a backup taken at a **newer** schema than the restoring build (same forward-only guard as
`IndexDatabase.CheckReadiness`). Because a restored service goes through the normal `Start` flow — run
migrations, recover the WAL, reconcile orphaned jobs, and load the read-authorization policy from
configuration — a restored service is a **queryable AUTHORIZED** service, never a policy-stripped one, and
the immutable snapshot it serves is byte-for-byte the one that was backed up. `POST /control/backup` writes
a backup from a running service under its writer gate; restore is offline (it must precede startup). See
[`runbooks.md`](runbooks.md) for the schema-upgrade rehearsal and DR drill.

## Production deployment checklist (gateways)

Use this list for any service that more than one person reaches, whether through the ProcessStack app
(which has moved to a separate private repository) or through another gateway that pools many callers
behind one delegate token.

> **Secret handling.** Generate every secret straight into an owner-only file and never print it. Treat
> terminal scrollback, CI logs and agent transcripts as logs: a value that reaches one has leaked, so the
> commands below print only a length or `set`/`MISSING`, and never put a value on a command line or in shell
> history. Once a secret file is consumed (its value is in the service's env file and the gateway's secret
> store), remove it with `shred -u <file>`; on a copy-on-write or journaling filesystem `shred` cannot
> overwrite the old blocks, so `rm` is the realistic option there. Rotating a secret means overwriting its
> file with a new value, replacing its env entry from that file, and restarting the service (it reads its
> secrets only at startup). The commands are in
> [Generating and installing secrets](#generating-and-installing-secrets).

| Setting | Production value | Why |
| --- | --- | --- |
| `CONTROL_TOKEN` | A long random secret, [generated into an owner-only file](#generating-and-installing-secrets) and held only by the gateway's control connection and operators | Startup fails without it. Never set `INSECURE_OPEN_CONTROL_PLANE` |
| `DELEGATE_TOKENS` | One random token per pooled gateway connection, each [generated into its own owner-only file](#generating-and-installing-secrets) | A delegate token opens nothing on its own: every read is decided by the verified caller's grants |
| `CALLER_KEYS` | `kid=base64url-key@tenantId` entries with keys of at least 32 random bytes, each [generated into an owner-only file](#generating-and-installing-secrets) and never printed. A kid belongs to exactly one tenant: never share a kid or a key across tenants | The verifier binds each kid to its tenant, so an assertion signed with one tenant's key can never name another tenant. The gateway must sign with the same key bytes under a kid the service knows (the ProcessStack app's two connections share one key, so both set the same explicit `keyId`) |
| `CALLER_AUDIENCE` | The audience the gateway signs (the ProcessStack app uses `sextant`) | Required with `CALLER_KEYS` |
| `CALLER_APPS` | The gateway app's **id**: the value ProcessStack signs into the `app` claim, which is the application's id (a ULID such as `01M389V5MBGQKSF18HC2EGC3FY`), not its slug or name (`sextant`). Find it with `processstack app status sextant --json` (the `ApplicationId` field), or as the `id` of the entry named `sextant` in `GET /v1/<tenant>/applications?search=sextant`. The id exists only after the app's first publish | Only that app's assertions are accepted, so another app that is bound to the same connection is refused (`caller_not_allowed`). A slug here refuses **every** assertion-bearing call (the grant routes, delegate `tools/call`, `/query/*`) with `caller_not_allowed` (`403` over HTTP, the tool error on `/mcp`), while `/health`, `tools/list` and the gateway's connection test still succeed |
| `CALLER_IDPS` | `processstack` (the default; set it explicitly) | Only these identity providers' users act as `act=user` callers |
| `REPOSITORY_HOSTS` | An explicit list, never `*` | The ensure/grant SSRF policy ([above](#repository-url-policy-svc-5)) |
| `REPOSITORY_OWNERS` | The `host/owner` entries of the organisations you index, comma-separated (for example `github.com/<org>,github.com/<user>`) | **Required whenever a tenant has members besides its owner** (below) |
| `CHECKOUT_MODE` | `clone` (recommended) | A user's first ensure becomes a repository's default branch only when `git ls-remote` confirms the remote's `HEAD` names it (#199). In `locate` mode an application ensure (a push or the reconcile) has to set the default |
| `BIND_ADDRESS` / TLS | A routable address, with TLS terminated in front of the service | The service serves plain HTTP. Both connections carry a bearer token and a signed assertion on every request, so plain HTTP is acceptable only on a private network |

Before deploying, check that every repository already in the catalog passes the new host and owner lists:
a repository they refuse can no longer be ensured or granted (an old grant can still be revoked).

### Generating and installing secrets

Every random secret you generate for the service (`CONTROL_TOKEN`, `QUERY_TOKEN`, `CONTRIBUTE_TOKEN`, each
`DELEGATE_TOKENS` entry and each `CALLER_KEYS` key) is 48 random bytes, base64url-encoded without padding,
written straight into its own owner-only file:

```bash
install -d -m 700 <secrets-dir>
(umask 077; openssl rand 48 | base64 -w0 | tr '+/' '-_' | tr -d '=' > <secrets-dir>/control-token)
(umask 077; openssl rand 48 | base64 -w0 | tr '+/' '-_' | tr -d '=' > <secrets-dir>/delegate-token)
(umask 077; openssl rand 48 | base64 -w0 | tr '+/' '-_' | tr -d '=' > <secrets-dir>/caller-key)
wc -c < <secrets-dir>/caller-key   # prints only the length (64), never the key
```

The `umask 077` subshell creates each file with mode 600, and nothing reaches the terminal. Use one file per
secret (for example `query-token`, `contribute-token`, and one `delegate-token-<n>` per pooled connection).
A secret issued elsewhere, such as a `CHECKOUT_TOKEN` from your git host, goes into its file without being
echoed: `(umask 077; IFS= read -rs v && printf '%s' "$v" > <secrets-dir>/checkout-token)`.

Add the env entries from the files to the service's owner-only env file, which your service manager loads
(for example systemd `EnvironmentFile=` or `docker run --env-file`):

```bash
(umask 077; touch <service-env-file>) && chmod 600 <service-env-file>
printf 'SEXTANT_SERVICE_CONTROL_TOKEN=%s\n' "$(cat <secrets-dir>/control-token)" >> <service-env-file>
printf 'SEXTANT_SERVICE_DELEGATE_TOKENS=%s\n' "$(cat <secrets-dir>/delegate-token)" >> <service-env-file>
printf 'SEXTANT_SERVICE_CALLER_KEYS=<kid>=%s@<tenant-id>\n' "$(cat <secrets-dir>/caller-key)" >> <service-env-file>
```

`printf` is a bash builtin, so the value is in no process's argv (the only external command, `cat`, receives
just the path) and goes straight into the file, never to stdout. For several delegate tokens or caller keys,
join them with `;` in one format string, with one `"$(cat …)"` per file. Never type a value after `KEY=` or
`export KEY=` at a prompt (shell history keeps it), and never pass one as a command-line argument (other
local users can read argv in the process list). Check that an entry is set without printing it:

```bash
grep -Eq '^SEXTANT_SERVICE_CALLER_KEYS=[^[:space:]]' <service-env-file> && echo set || echo MISSING
```

To replace a value (a rotation, or the query token [below](#after-the-legacy-_sextant-gateway-is-retired-not-before)),
regenerate its file with the same `umask 077` command, delete the old line by its key
(`sed -i '/^SEXTANT_SERVICE_QUERY_TOKEN=/d' <service-env-file>`, which names only the key), append the new
line with `printf`, and restart the service.

The gateway needs the same control token, delegate token and caller key (under the same kid). Move them into
its secret store file to file, or on stdin, never through a chat, a ticket or a terminal.

For an HTTP call that needs a bearer (for example `/control/metrics`, `/control/resolve` or an ensure), keep
the header in an owner-only file and let `curl` read it (`-H @file` needs curl 7.55 or later):

```bash
(umask 077; printf 'Authorization: Bearer %s\n' "$(cat <secrets-dir>/control-token)" > <secrets-dir>/control-token-auth-header)
curl -sS -H @<secrets-dir>/control-token-auth-header <service-url>/control/metrics
```

Never use `curl -H "Authorization: Bearer $TOKEN"`: the shell expands the token into curl's argv. To compute
an HMAC with a caller key (for example to mint a test caller assertion), read the key from its file inside a
small script, such as Python's `hmac` module given the key file's path. Never use `openssl dgst -hmac <key>` or
`-macopt hexkey:<key>`, which put the key in the process list.

### Why `REPOSITORY_OWNERS` is required for a tenant with other members

With only the host list, any tenant member can make the service index any public repository on that host.
The ProcessStack app's watch and import check only that the workspace's GitHub connection can see the
repository, which every public repository passes, and a grant on a repository also lets its holder index any
commit reachable in it, fork-network commits included, with a `branch_update: none` ensure (the app's
`start-indexing`, #209). Indexing runs the repository's MSBuild evaluation on the worker, inside an
in-process sandbox that is defense in depth only (#76, see [Untrusted evaluation
sandbox](#untrusted-evaluation-sandbox-phase-17-criterion-2)). The owner list keeps grants and ensures to
the organisations you trust; it does not stop a fork commit under an allowed base repository (#209), which
only #76 or a commit-reachability check closes.

### Operator-visible limits

Limits the service enforces silently per job or per process, with where each is reported.

- **Source-generator builds: 64 per process (issue #352).** At most 64 distinct generator builds (project-referenced
  generators compiled from the workspace, keyed by a hash of their emitted assemblies and dependency bytes) are loaded
  by one service process, because an assembly load context is never unloaded. Only successful loads count; a failed
  build or load does not, and a transient failure is retried by a later job. Past the cap the generator stays
  unresolved, the snapshot reports a diagnostic, and the service logs a `WARNING:` line naming it. **The count resets
  on restart**, and the first use after a restart also removes unused directories and `*.tmp` leftovers under
  `<cache>/generator-projects/`. Turn the feature off with `SEXTANT_SERVICE_BUILD_GENERATOR_PROJECTS=false`.

### Known residuals

- **Workspace-level visibility (#210).** A ProcessStack workspace's members can watch, and so read, every
  repository its GitHub connection can see. Treat everyone in a workspace as trusted with what that
  connection reads.
- **A missed push is repaired only by the nightly reconcile.** Each push ensure carries its own `before` as
  the head CAS. If one push's ensure is lost, the branch pointer stays behind and every later push's CAS
  misses (the ensure indexes but does not advance), until the app's nightly `reconcile` (or an operator's
  run of it) re-ensures the branch under the CAS of the service's current head.
- **A deleted tenant grant comes back.** `DELETE /control/grants/tenant` removes the grant, but two app paths
  create it again: every repository event from the GitHub App installation first creates or holds the
  repository's tenant grant (by design), and until the app's v2.1 the reconcile still imports the legacy
  `enrolled/*` App State rows as tenant grants (a default-branch push keeps that row current). To stop
  indexing a repository for the tenant, remove it from the GitHub App installation; its enrolled row still
  restores the grant on each reconcile until the v2.1 cleanup drops that import and the rows.
- **`internal: true` app flows can be run directly** (elevenworks/ProcessStack#3287). The app assumes any
  flow may run with inputs of the caller's choosing; the service's grant gate, the SX-6d user-ensure bounds and
  the URL policy stay the authority.

### After the legacy `_sextant` gateway is retired, not before

Once no client uses the legacy query token (the ProcessStack-embedded `_sextant` gateway was its only user):

1. Set `REQUIRE_REPOSITORY_SELECTION=true`. A read without a verified caller must then name its repository.
   Delegate reads are unaffected: implicit selection still picks a caller's only visible repository.
2. Retire the legacy `QUERY_TOKEN` by **replacing** it with a fresh random value that no client holds (or by
   configuring a `READ_POLICY`). **Do not simply unset it:** with no query token and no read policy the query
   plane is open, and a request with no bearer can read every repository (the service logs a startup warning
   when delegate tokens are configured on an open query plane). Generate the new value into an owner-only file
   and swap the env entry without printing it (see
   [Generating and installing secrets](#generating-and-installing-secrets)), then restart the service:

   ```bash
   (umask 077; openssl rand 48 | base64 -w0 | tr '+/' '-_' | tr -d '=' > <secrets-dir>/query-token)
   sed -i '/^SEXTANT_SERVICE_QUERY_TOKEN=/d' <service-env-file>
   printf 'SEXTANT_SERVICE_QUERY_TOKEN=%s\n' "$(cat <secrets-dir>/query-token)" >> <service-env-file>
   grep -Eq '^SEXTANT_SERVICE_QUERY_TOKEN=[^[:space:]]' <service-env-file> && echo set || echo MISSING
   ```

   Only a trusted federation peer that pages snapshots from this service over `/query/*` should be given the
   new value, file to file (the peer sets `SEXTANT_PEER_QUERY_TOKEN` from it), never pasted.

## Migration & schema

Migration `016_service_job_catalog.sql` adds `snapshot_jobs`, `snapshot_job_diagnostics`, and
`writer_lease`; `017_snapshot_capability_fingerprint.sql` adds `snapshots.capability_fingerprint`
(Phase 15); `018_client_contributions.sql` and `019_pull_request_retention_roots.sql` are the Phase-17
slice-1/2 additions; `020_audit_log.sql` adds the durable operational + security **audit log** (Phase 17
slice 3, criterion 5); `021_branch_head_sequence.sql` adds `branches.head_sequence` for the forward-only
branch-head advance on the ensure path (Phase 14, issue #84); `022_snapshot_coverage.sql` adds the durable
per-snapshot `snapshot_coverage` record (issue #119); `023_partial_occurrence_source_index.sql` rebuilds
`ix_occ_source` as a partial index over call edges only (issue #160); `024_repository_grants.sql` adds the
`repository_grants` table behind per-caller visibility (SVC-4); `025_symbol_name_prefix_index.sql` adds the
`NOCASE` name and repository-URL indexes that bound `search_symbols` (issue #196; the tool was removed in S12,
and the resolver still uses the name index); `026_symbol_declaration.sql`
adds `symbols.declaration`, the member declaration the MCP `signature` shows. All are additive/forward-only. See
[`schema.md`](schema.md) for the table definitions. `LatestSchemaVersion` auto-derives from the highest
migration and is **26**. Snapshot identities fold `SnapshotSchemaVersion` instead, which skips identity-neutral
(index-only) migrations such as `025` and is **26**.

> **One-time full re-index when upgrading from schema 23.** Migration `024` moves `SnapshotSchemaVersion`
> from 23 to 24, which changes every snapshot's identity hash. Each repository is therefore re-indexed once,
> on its next ensure (a push, or a manual ensure of its current head), into a new schema-24 snapshot; until
> that snapshot publishes, the branch keeps pointing at the existing one. The ProcessStack app's nightly
> `reconcile` counts a branch already at GitHub's head as up to date (it ensures one only to promote a
> GitHub-default branch the service does not mark default, #199), so a repository that gets no push keeps
> serving its schema-23 snapshot until its head is ensured by hand (`branch_name` and `commit_sha` from
> `/control/resolve`'s `branch` and `commit_sha`, and that commit as `expected_head_commit`).
> Deploy at low traffic, watch CPU, disk and the ensure queue while the re-index runs, and check that queries
> keep answering meanwhile. Migration `025` is identity-neutral, so upgrading from 24 to 25 re-indexes
> nothing.

> **One-time full re-index when upgrading to schema 26.** Migration `026` stores a new column, and
> `AnalyzerVersion` is `5`, so `SnapshotSchemaVersion` moves from 24 to 26 and every snapshot identity changes
> once, exactly as for `024` above: each repository is re-indexed on its next ensure, and until its new snapshot
> publishes it keeps serving the old one, whose member `signature` is the earlier display
> (`Ns.Type.Member(string, System.DateTime)`, no return type or parameter names). The column is added without a
> default or backfill, so the migration itself only rewrites the schema text. A build older than `026` serves no
> reads from an upgraded catalog (`CheckReadiness`: newer schema); see
> [runbooks.md](runbooks.md#runbook-schema-upgrades-with-rehearsal) for rolling back.

> **Finding the branches an identity change left behind.** `GET /control/resolve` reports
> `identity_current: false` for a head whose snapshot predates the node's present identity (see
> [Identity currency](#branch-pointer-guards-head-cas-branch_update-none-retire-svc-67)). A reconciler that
> ensures such a head (same commit, `expected_head_commit` = that commit) re-indexes quiet repositories too,
> without waiting for a push. This reporting needs no migration and changes no identity.

## Testing

Service tests are fast and hermetic: an **in-process `TestServer`** (no real network), an ephemeral SQLite
catalog, and a `FakeSnapshotWorker`. The suite maps to the acceptance criteria:

| Criterion | Test coverage |
| --- | --- |
| 1 — idempotent ensure | `SnapshotServiceTests` (concurrent ensures attach to one job; worker runs once); `EnsureCallerDisconnectTests` / `EnsureCallerDisconnectHttpTests` (#148: caller disconnect never cancels production, re-ensure attaches to the in-flight run, `wait=false`, prompt status/resolve during a run, shutdown requeues); `QueuedControlWriteHttpTests` / `JobIdReservationsTests` (#158: `wait=false` and retire answer `202` within the bound while a production holds the writer, reserved job ids resolve and are never reused, apply-time retire guards, submission order, durable retire admissions, shutdown drain) |
| 2 — restart recovery | `SnapshotServiceTests` (catalog survives restart; orphaned `running` jobs reconciled) |
| 3 — scratch cannot delete published | `ServicePathsTests` (scratch/persistent separation + `ReleaseScratch` refusal) |
| 4 — query via HTTP MCP without ProcessStack | `ServiceHttpTests` (`/mcp` mapped + auth-gated; `/query` paging); `RepositorySelectionHttpTests` (the `X-Sextant-Repository` header without a read policy, the legacy no-header unscoped read, `repository_required`); `ToolArgumentSelectionHttpTests` + `ToolSelectionFiltersTests` (SVC-2: the reserved `repository`/`branch` arguments listed on repository-scoped tools and stripped on call, argument-over-header precedence, `selector_conflict`/`invalid_selector`, branch pinning, `branch` without a repository, the unknown-branch uniform not-found); `McpClientCompatibilityTests` (an SDK client selecting through the `repository` argument); `QueryToolInputResolutionHttpTests` (issues #149/#163: symbol arguments without `global::`, `Type.Member`, parameter lists and documentation IDs; exact type lookup and `kind`; ambiguity and not-found as tool errors with candidates; `get_type_members`; implicit selection naming its repository and `repository_required` listing the caller's repositories; HTML-escaped names and the unique trailing-name fallback with `meta.warning`); `RepositoryInferenceHttpTests` (repository inference: one holder inferred, several holders listed, none, and a repository the caller cannot read never probed, chosen or named); `AgentSizedOutputHttpTests` (#145: paging, truncation summary, cursor binding, lean `meta.snapshot`, repo-relative paths in and out, server `instructions`, the `tools/list` size pin); `RemoteToolSurfaceGuardTests` (S12: exactly the agent tools of `RemoteQueryTools`, and no remote text naming another tool); `SubmoduleCheckoutIntegrationTests.RemoteMcp_RepositoryRelativePaths_*` (#145 on a real worker index: repo-relative inputs over `/mcp`, a submodule file included) |
| 5 — structured per-project diagnostics | `SnapshotServiceTests` (partial/failed/unsupported diagnostics) |
| 6 — local-only remains functional | `ArchitectureBoundaryTests` (core assemblies never reference the service; local query without a service) |

Plus store-level regressions: `RetentionSnapshotGcTests` (#46/#37/#54), `WriterLeaseTests` (#38),
`ProviderGrowthImmutabilityTests` (#53), and `RemoteFederationTests` (#51 paging/caching/offline/timeout/
auth). Coverage integrity (#119): `SnapshotCoverageBuilderTests`, `CheckoutInventoryTests`,
`SnapshotCoverageStoreTests`, `OrchestratorCoverageTests`, `SnapshotServiceCoverageTests`, and the
`CoverageRegressionFixtureTests` clone of a two-solution repo with a refused-host submodule. Null-sequence
reuse and provider coverage (#162): `NullSequenceReusePointerTests`, `EnsureNullSequenceReuseTests`,
`ProviderCoverageBuilderTests`, `OrchestratorProviderCoverageTests`, and the
`ServiceHttpTests` direct-ensure-reusing-a-provider test. Identity currency on `/control/resolve`:
`ResolveIdentityCurrencyHttpTests` (a policy flip and a simulated analyzer/schema upgrade each read as stale, a
same-commit CAS ensure re-points the branch through the real orchestrator and `/mcp` serves the new snapshot, a
URL spelling variant is never stale, and both fields are omitted for a head with no commit or a contributed head). Submodule
provisioning (#125): `CloningCheckoutProviderSubmoduleTests` (local `file://` fixtures, no network:
absolute/relative/nested pins, unfetchable → partial with reasons, sentinel-token non-persistence across every
git dir, pre-change cache upgrade, transient failure retried then degraded on the final attempt),
`SubmoduleUrlPolicyTests`, `SubmoduleProvisioningHelperTests`, and the
`SubmoduleCheckoutIntegrationTests` end-to-end Phase-12 provider-snapshot test. SDK pins
(#113): `HostFxrSdkResolutionErrorTests` (classifying the hostfxr SDK-not-found error), `SdkPinGuardTests`
(detect/neutralize/restore/journal recovery/refusals over a fake hostfxr probe),
`GitCheckoutContentVerifierTests` (the committed-content check over real git: edits, including ones
`git status` cannot see from stat data, through an `ident` clean filter, or through a `filter` driver;
staged changes; untracked/ignored files; index flags; CRLF and stored-form checkouts; a replace ref; a moved
or unborn `HEAD`; a timeout; no discovery above the checkout; and no index writes), `SdkPinSurfaceTests`
(diagnostics, coverage provenance, audit suffix, status, and the override policy's identity component),
`SnapshotIdentityTests` (the `sdkpin` fold leaves a null-policy identity byte-identical), and the real-MSBuild
`SdkPinOverrideIntegrationTests`. The integration tests cover a `10.0.999` + `disable` pin that is
overridden (with and without the sandboxed worker; the checkout bytes, mtime, `git status` and
`EvaluationFingerprint` are unchanged afterwards), the override disabled (typed failure), a resolvable pin
(untouched), an uncommitted local pin (refused, typed failure, left as found), crash recovery, and
multi-solution repos where one pin yields `partial` (override off) or `complete` (override on). One of those
repos pins a solution's directory; the other uses the #124 default union, with the pin in a nested project's
directory. Through a real `SnapshotService` over one shared catalog, a commit ensured with the override off
(`failed`, or `partial` for the multi-solution repo) is rebuilt with complete coverage under a new identity
once the override is on, instead of being reused. A re-ensure under the unchanged policy then attaches without
a rebuild. Per-pin and submodule verification (#171): `SdkPinGuardTests` (one unverifiable pin never
suppresses another's override; submodule pins verified through every gitlink, with git metadata confined to
the checkout's own, journal `version 2`, and submodule-entry recovery: restored, moved, unpopulated,
unconfirmed, repointed, malformed), `GitCheckoutContentVerifierTests`
(`GitlinkProblem` and the guard over a real absorbed submodule: both pins overridden, `.git`/`.git/modules`
byte-identical, both trees clean), and two `SdkPinOverrideIntegrationTests` over a real absorbed submodule under
the default union: a root pin plus a submodule pin both overridden (`complete`), and a submodule checked out away
from its gitlink refused with its own reason while the root pin is still overridden (`partial`).

### Phase 15 — platform routing tests

| Criterion | Test coverage |
| --- | --- |
| 1 — portable graphs stay on Linux | `CapabilityRouterTests`, `CapabilityRoutingWorkerTests` (default placement, no route) |
| 2 — Windows project routes to a Windows worker | `CapabilityRoutingWorkerTests` (fake Windows placement publishes) |
| 3 — Apple project routes to a macOS worker | `CapabilityRoutingWorkerTests` (fake macOS placement publishes) |
| 4 — no compatible worker → fail closed | `CapabilityRouterTests`, `CapabilityRoutingWorkerTests` (`unsupported` + `no_compatible_worker`, no complete snapshot) |
| 5 — capability fingerprint gates reuse | `SnapshotIdentityTests`, `SnapshotCapabilityStoreTests`, `FederatedReadContextTests` (identity fold + read-time compat) |
| 6 — matrix validated / env-gated; core stays agnostic | `PlatformFixtureMatrixTests` (`SEXTANT_RUN_PLATFORM_MATRIX`), `ArchitectureBoundaryTests` (`WorkerCapability`/`CapabilityRouter` on the core side) |

The demonstrated-not-TFM rule is unit-tested by `LinuxEvaluationAnalyzerTests`; criteria 2/3 native legs run
through a substitutable fake placement on Linux (real native execution is Phase 14).

## Leased external jobs (#503)

This lane is off by default. Enable it only for repositories and coordinators you trust. The normal
repository URL policy, branch intent ordering and repository queue priorities still apply. An eligible
first production reserves capacity at its writer turn, then releases the writer during checkout planning,
placement and capture. Offers, planning and leases count toward the limit. At capacity, including when the
repository already has an attempt, work runs locally. An ensure for the same identity shares production.

| Setting | Default | Meaning |
| --- | --- | --- |
| `SEXTANT_SERVICE_EXTERNAL_REPOSITORIES` | empty | Comma-separated HTTPS URLs such as `https://github.com/example/library` or `https://github.com/example/*`. Only a whole repository segment can be a wildcard. |
| `SEXTANT_SERVICE_EXTERNAL_TOKEN` | unset | Dedicated bearer for external endpoints only. Use a distinct secret. The control bearer also works. |
| `SEXTANT_SERVICE_EXTERNAL_MAX_CONCURRENT` | 1 | Maximum active attempts, with at most one per repository. Zero disables placement. |
| `SEXTANT_SERVICE_EXTERNAL_PLACEMENT_SECONDS` | 120 | Claim window after planning, 1–3600 seconds. |
| `SEXTANT_SERVICE_EXTERNAL_LEASE_SECONDS` | 300 | Lease from claim or last renewal, 1–3600 seconds. |
| `SEXTANT_SERVICE_EXTERNAL_HARD_CAP_SECONDS` | 7200 | Absolute lifetime from claim, 1–86400 seconds. |

Give the coordinator only the external bearer. The routes require a bearer even on an open development
plane. Use TLS and keep credentials and fences out of URLs and logs. All times are UTC. Supply
`X-Sextant-Fence: <fence>` for every operation on an attempt.

| Method and path | Result |
| --- | --- |
| `POST /control/external/claim` | 204 if empty, otherwise 200 with `attempt_id`, `fence`, `deadline` and `plan`. |
| `POST /control/external/{id}/renew` | 200 with `deadline`. Renew every minute, including while complete waits for the writer. |
| `POST /control/external/{id}/complete` | Send raw .sxc bytes within the contribution size limit. 200 after commit, 422 on rejection or loss of the lease during publication. |
| `POST /control/external/{id}/fail?reason=restore_failed` | 204 and local fallback. Optional diagnostic code uses up to 64 ASCII letters, digits, hyphens or underscores. |
| `GET /control/external/status` | Active attempts with job ID, state and deadline. Planning has no live deadline yet. |

Large repositories may need `SEXTANT_SERVICE_CONTRIB_MAX_ARTIFACT_BYTES` raised above the default
of 536870912 bytes (512 MiB). The service counts the entire request with a 64-bit limit and streams
the payload into worker scratch. Allow disk space for one catalog per concurrent upload plus SQLite
sorts and import ID maps. The service releases the file after publication, rejection or cancellation.
The JSON manifest is limited separately to 64 MiB. The service accepts configured limits above 2 GiB.
The current CLI capture still constructs an in-memory byte array, so its payload must fit a single .NET array
(slightly under 2 GiB).

A stale, unknown or already submitted fence returns 409 on submission. Renewals remain valid during
publication until the cap. A missing claim, timeout, failure or invalid artifact resumes the original
production locally once. A restart discards all fences. The durable queued ensure or refresh replays,
and the job's persisted attempt count prevents another offer, including after disabling the lane.
Existing queue cancellation, supersession, replay age limits and transient local retry rules still apply.
No database migration is required.

Publication reacquires the writer and checks the fence again at commit. The existing contribution
validator and the plan must both accept the artifact. The plan requires every literal project/framework
pair in `projects`. Only paths listed in `ambiguous_projects` can add other pairs. These paths include
legacy projects and projects with inherited, conditional, multiple or property-based framework declarations.
A missing ambiguous project is allowed. A required literal pair may be absent from the worker's payload
when the captured coverage records the exact repository-relative project path and framework in `exclusions`
with a local capability-based reason (`platform_unavailable` with platform evidence, or
`legacy_project_format`). Projects that fail to load are allowed only when the matching project/TFM is
recorded in `evaluation_gaps` and `projects_skipped` is nonzero; an aggregate skip count alone is never
evidence. A missing required pair with no matching exclusion or evaluation gap is rejected. Unsafe paths
outside the checkout or through reparse points still prevent placement. Partial and degraded captures that
meet the required floor publish with the recorded coverage, including its reasons and the same partial job
status as local production.

**Submodule providers (#515).** The planner follows literal project references across submodule boundaries.
It keeps the main project floor separate from each provider's project versions. A provider must match the
service checkout's clean gitlink, origin and commit. All planned provider targets and at least one version of
each ambiguous provider path must load. The service verifies the provider sections, coverage, run and
repository authorization. It checks main-to-provider project references against both dependency tables,
including the pinned commit and clean state. Only unconditional compiler references from loaded
consumers are mandatory. Conditional and build-only references still contribute to the provider project
floor. Every captured cross-repository dependency must have a matching snapshot edge, even when it was
conditional or transitive. A mismatch log includes counts and up to five consumer and provider path
pairs per direction.

For a **new** provider, the worker and service must match on OS family and .NET framework description.
The service checks the optional v3 `ProviderRuntime` details against the payload fingerprint and allows
different kernel or OS build versions and a different host architecture (an x64 worker can feed an arm64
service, as it already does for parent snapshots). Older captures without these details still
require an exact toolchain fingerprint match. The optional v3 `ProviderCapability` fields must reproduce
the payload's full capability fingerprint. The service ignores architecture when comparing those fields
with its local default, while OS, SDK feature bands, workloads, reference packs, target platforms and
custom tool labels must match. With no capability details or a nondefault service fingerprint, the full
fingerprint must match exactly. Both the CLI and service use `WorkerCapability.LocalDefault`, which
does not probe optional workloads. Stored capability fingerprints still include architecture.

Snapshot identity still uses the full `ToolchainFingerprint`, including `RuntimeInformation.OSDescription`.
Where that string includes the host kernel version, a kernel upgrade changes the snapshot identity and
can prevent reuse. The cross-host comparison applies only when importing a new external provider.

The writer stages new providers under the same identities a local build would use, without advancing a
provider branch. For an existing published provider, it resolves projects by logical identity and symbols
by key within that project. The worker and service may see different declarations at the same pin.
Only symbols referenced by newly imported rows must resolve. The provider's stored rows and coverage
remain intact. Both paths remap solution membership, project dependencies, snapshot dependencies
and cross-repository occurrences.

An upload can finish a provider left pending, failed or partial by an earlier run. The writer restages
the same snapshot under the upload's run, replaces its stale coverage and unpublished projects, and
keeps projects still pinned by published parents. The same compatibility checks apply as for a new
provider. If a local build lent the writer and owns the unfinished provider, the upload is rejected.
The local build finishes its turn before fallback can start. A failed publish rolls back the restaging
along with the parent.

Nested project-bearing submodules, multiple paths for the same required pin, dirty or unverifiable pins,
explicit rebuilds and nondefault restore or SDK-pin policies stay local. Incompatible uploads, including
missing links, provider growth or an unresolved reference to a reused provider, log a rejection and
resume the job locally. The transaction rolls back before fallback.

The main snapshot, new providers, dependency edges, coverage, job result, timings and
guarded pointer decision commit together. A declined head CAS leaves the published commit queryable
without moving the branch. The normal refresh and default-head verification paths still run.
`GET /control/status/{job_id}` includes `timings.external` with attempt ID, worker-reported identity,
placement and elapsed milliseconds, and artifact bytes excluding framing. The metrics phase is
`external`. See [capture from a plan](contributions.md#capture-from-a-leased-plan) for worker setup.

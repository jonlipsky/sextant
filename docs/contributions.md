# Client- and CI-assisted index contributions (Phase 16)

Sextant normally indexes a repository from one machine. But the machine that can *build* a project — with
the exact SDKs, workloads, and OS-specific reference packs installed — is often the best place to *index*
it. Phase 16 lets any environment that already possesses the required toolchain (a developer's machine or,
especially, **CI after a successful restore/build**) produce a **validated, deterministic semantic
contribution** for committed source and upload it to the [standalone index service](service.md). The
service authenticates, authorizes, hash-verifies against Git content, capability-verifies, and only then
publishes it as an immutable Phase-9 snapshot (see [service.md](service.md) and
[schema.md](schema.md#later-additive-migrations-012021)).

This is how the platform-specific project versions from [Phase 15](service.md) get produced by the
environments that can actually build them (a Windows runner builds the `net8.0-windows` project version, a
macOS runner builds the `net8.0-macos` one) and then **assembled into ONE repository snapshot**.

> **A contribution is untrusted external input.** It is authenticated, authorized (repo/commit/project),
> hash-verified against provider Git content, and capability-verified **before** a single row is imported or
> published. A contribution that fails any check is rejected with a structured reason and is **never**
> published. See [The supply-chain gate](#the-supply-chain-gate).

> **The service stays optional.** With no service configured, nothing changes — a normal build behaves
> byte-identically to today. Uploading is opt-in, an unreachable service is non-blocking unless CI explicitly
> opts in, and a dirty working tree is never uploaded. See [Service-optional & dirty-tree safety](#service-optional--dirty-tree-safety).

## `sextant contribute`

```bash
# Capture committed source and upload to a service, finalizing the snapshot (the common case). The token
# comes from SEXTANT_CONTRIB_TOKEN, read from an owner-only file; never pass it as --token on the command line.
SEXTANT_CONTRIB_TOKEN="$(cat <secrets-dir>/contribute-token)" \
  sextant contribute path/to/Solution.slnx --service https://sextant.internal

# Capture only, writing the artifact to a file (no service contacted).
sextant contribute path/to/Solution.slnx --out contribution.sxc

# CI: fail the job if the service is unreachable (the ONLY thing that makes upload blocking).
# Map the CI secret to SEXTANT_CONTRIB_TOKEN in the step's environment.
sextant contribute path/to/Solution.slnx --service "$SEXTANT_SERVICE" --require
```

| Option | Purpose |
| --- | --- |
| `<solution-path>` | The `.sln`/`.slnx` to index (positional, required unless using `--plan`). |
| `--service <url>` | Index service base URL to upload to. Omit to capture only. |
| `--out, -o <file>` | Write the artifact to a file instead of uploading. |
| `--token <token>` | Contributor bearer token. Prefer `SEXTANT_CONTRIB_TOKEN`: a `--token` value is visible in the process list. |
| `--tenant <id>` | Tenant/owner the contribution is published under (default: repository URL). |
| `--branch <name>` | Branch to advance to the published snapshot (default: current branch). |
| `--default-branch` | Mark the branch as the repository default. |
| `--allow-dirty` | Capture a dirty working tree. **Local-only; never uploaded** (see below). |
| `--require` | Fail if the service is unavailable (CI opt-in; otherwise non-blocking). |
| `--no-finalize` | Upload without finalizing, for multi-environment assembly (see below). |

The command resolves the Git facts (root, `HEAD` commit, tree SHA, branch, origin remote) itself, indexes
the committed source with the **local** SDK/workloads, packs a content-addressed artifact, and then either
writes it or uploads it. Producer identity (machine name), CLI version, toolchain fingerprint, and — in CI —
the `GITHUB_RUN_ID` execution provenance are recorded on the contribution.

## The artifact

A contribution artifact is a single content-addressed container. Single-snapshot captures use **version 2**
(#507), and the service still accepts version 1. Leased captures that include submodule providers use
**version 3** (#515) with the same framing.

```
[ magic "SEXTCTB1" + 4-byte manifest length ][ manifest (canonical JSON) ][ compact semantic payload (SQLite) ]
```

There is no zip/tar archive and therefore no archive entry timestamps; the framing itself is fixed bytes.

- The **manifest** ([`ContributionManifest`](../src/Sextant.Core/Platform/ContributionManifest.cs)) is the
  per-logical-project/TFM contract (see [platform routing](service.md#platform-specific-routing-by-worker-capability-phase-15)):
  repository
  remote URL, commit/tree SHA, schema + analyzer + config + toolchain fingerprints, the producing
  **capability fingerprint**, the payload snapshot's [identity hash](service.md), and one entry per
  contributed project version carrying its canonical id, repo-relative path, TFM, per-project capability, and
  `path@git-blob-hash` **source/import/reference fingerprints**.
- The **payload** is a compact ([migration 011](schema.md)) SQLite database holding the complete main
  snapshot and, for version 3, each complete provider snapshot in the same index run. Before packing, the
  capture path canonicalizes it
  ([`ContributionPayloadCanonicalizer`](../src/Sextant.Service/Contributions/ContributionPayloadCanonicalizer.cs)):
  wall-clock `_at` columns are zeroed, runtime `_ms` / `_bytes` measurements are zeroed, producer-local
  `projects.disk_path` is cleared, `solutions.file_path` is made checkout-relative (keeping the relative
  suffix the importer matches), `external_sources` is emitted in hash order, and the catalog is rewritten
  with `VACUUM INTO` for a stable page layout with no WAL/freelist residue.
- The **canonical digest** (`ContentAddress`) is
  `SHA-256("SEXTANT-CONTRIBUTION-V2\0" ++ canonical semantic manifest ++ SHA-256-hex(canonical payload row set))`.
  It is the **idempotency key** stored in `snapshot_contributions.content_hash`: re-uploading identical work
  from a different machine, wall-clock time, or row insertion order is a duplicate no-op, while any semantic
  change (commit, tenant, capability, working-tree flag, projects/fingerprints, or payload rows) changes it.
  `WireHash` is the SHA-256 of the exact serialized artifact bytes, for byte-parity checks.

### Fields outside the canonical digest

Producer provenance stays in the artifact for record-keeping, but is **excluded** from the canonical digest
(and listed in `ContributionManifest.CanonicalContentBytes`):

| Location | Excluded fields | Why |
| --- | --- | --- |
| Manifest | `CreatedAtUnixMs`, `Producer`, `ExecutionProvenance` | Wall-clock capture time and worker/CI identity |
| Manifest | `CliVersion`, `RoslynVersion`, `MsBuildVersion`, `SdkVersion`, `Workloads`, `ToolchainFingerprint` | Producer environment provenance (OS/runtime descriptions vary across machines) |
| Manifest | `Signature` | Attestation over the canonical manifest, not part of the content it attests |
| Payload | Columns ending in `_at`, `_ms`, `_bytes` | Timestamps, timing/cost measurements, runtime file sizes |
| Payload | `projects.disk_path`, `solutions.file_path` | Absolute producer checkout paths |
| Payload | SQLite rowids, page layout, header counters, WAL/freelist state | Depends on page allocation and insertion order, not semantic content |

Every field that governs validation, authorization, or assembly compatibility stays **inside** the digest:
`Version`, `Tenant`, `RepositoryRemoteUrl`, `CommitSha`, `TreeSha`, `SchemaVersion`, `AnalyzerVersion`,
`ConfigHash`, `CapabilityFingerprint`, `PayloadSnapshotIdentityHash`, `WorkingTreeDirty`, `Projects`
(including per-project capability and source/import/reference fingerprints, sorted by canonical id), and
`PayloadSections` (sorted by name).

With the same provenance (clock and producer identity held fixed), two captures of identical inputs produce
byte-identical `.sxc` files. When provenance differs, the bytes differ only in those documented fields while
the canonical digest stays equal.

## Uploading & idempotency

Upload is an HTTP `POST` of the raw artifact bytes to the service control endpoint:

```
POST /control/contribute?finalize=true&branch=<name>&default_branch=<bool>
Authorization: Bearer <contributor token>
<artifact bytes>
```

The service responds with an [`IngestContributionResult`](../src/Sextant.Service/ContributionContracts.cs):

| `status` | HTTP | Meaning |
| --- | --- | --- |
| `complete` | 200 | Accepted and published (or attached to an already-published assembly snapshot). |
| `assembling` | 200 | Accepted and imported; the assembly snapshot is still pending more contributions (`--no-finalize`). |
| `duplicate` | 200 | Content-addressed no-op — this exact artifact was already accepted. |
| `rejected` | 422 | Rejected by the supply-chain gate; **never published**, with structured `diagnostics`. |

Idempotency is content-addressed and durable: `snapshot_contributions.content_hash` is `UNIQUE`
([migration 018](#durable-state-migration-018)), so a re-upload short-circuits before any re-import and
attaches to the existing snapshot. This reuses the Phase-13 `identity_hash` idempotency and atomic publish —
a contribution attaches to exactly ONE snapshot generation.

## Multi-environment assembly (Windows + macOS → one snapshot)

Platform-specific project versions are built where they can be built, then assembled into a single
repository snapshot. All contributions for the same committed state target the **same capability-less
assembly snapshot identity** (the manifest's `ToSnapshotIdentity()` deliberately omits the capability), so:

```bash
# Each runner maps its CI secret to SEXTANT_CONTRIB_TOKEN in the step's environment (no --token).
# On the Windows runner — import the Windows project version but don't finalize yet.
sextant contribute Solution.slnx --service "$SVC" --no-finalize

# On the macOS runner — import the macOS project version and finalize the assembled snapshot.
sextant contribute Solution.slnx --service "$SVC"
```

Each contribution carries its own capability fingerprint and assembles only with compatible inputs. While
assembly is in progress the snapshot stays **pending** — it is never a mutated complete snapshot
(immutability). If a contribution arrives for a snapshot that is already complete, its provenance is recorded
without mutating the published snapshot.

## The supply-chain gate

Every contribution passes eight ordered checks in
[`ContributionValidator`](../src/Sextant.Service/Contributions/ContributionValidator.cs) **before** import
or publication. Each failure produces a structured
[`ContributionRejectionCode`](../src/Sextant.Service/Contributions/ContributionValidationResult.cs) recorded
in `snapshot_job_diagnostics`, and the contribution is never published:

1. **Dirty tree** (`dirty_tree`) — a contribution produced from a dirty working tree is rejected.
2. **Repository / commit identity** (`repository_mismatch` / `commit_mismatch`) — must be present.
3. **Authorization** (`unauthorized`) — the tenant must be authorized for the repo/commit/projects; a
   required-auth policy also demands a token.
4. **Schema / analyzer compatibility** (`schema_mismatch` / `analyzer_mismatch`) — must match the service's,
   so an incompatible payload is never assembled.
5. **Payload completeness** (`payload_missing`) — the payload must actually contain a *complete* snapshot at
   the declared identity.
6. **Capability declared == built** (`capability_mismatch`) — the payload must record the capability it was
   produced under and it must equal the declared capability (per snapshot and per project).
7. **Git content verification** (`content_mismatch`) — every declared `source`/`import`/`reference` blob is
   verified against provider Git content for the exact commit. A **mismatch** is always fatal; an
   **unavailable** answer is fatal only when the policy requires verification (fail-closed).
8. **Project-graph consistency** (`project_graph_mismatch`) — the payload's mapped project versions must
   match the count the manifest declares.

The validator never weakens an existing authz/immutability/completeness contract — it only *adds* gates.

### Policy

[`ContributionPolicy`](../src/Sextant.Service/Contributions/ContributionSeams.cs) defaults to **dev-open**
(single-node development): `RequireAuthorization = false`, `RequireGitContentVerification = false`,
`MaxArtifactBytes = 512 MiB`. A deployment wires an `IContributionAuthorizer` (repo/commit/project authz)
and an `IGitContentProvider` (blob verification against the provider's Git content) and turns the `Require*`
flags on to make the gate fail-closed.

## Service-optional & dirty-tree safety

Two safety rules hold regardless of environment, and are enforced by the **pure**
[`ContributionCliPlan.Decide`](../src/Sextant.Cli/Handlers/ContributeHandler.cs) before any capture:

- **Service-optional (criterion 5).** A build with no service configured behaves byte-identically to today.
  An unreachable or erroring service is **non-blocking** — the command reports it and exits 0 — *unless*
  `--require` is passed (the CI opt-in), which is the only thing that can make a contribution upload fail a
  build.
- **Dirty source is never uploaded (criterion 6).** A dirty working tree is rejected outright unless
  `--allow-dirty` is passed, and even then the artifact may only be written **locally** (`--out`), never sent
  to a service. The validator independently rejects any dirty artifact that reaches the service.

## Durable state (migration 018)

[Migration 018](../src/Sextant.Store/Migrations/018_client_contributions.sql) is additive/forward-only:

- **`snapshot_contributions`** — one row per accepted contribution: the `UNIQUE` content hash (idempotency),
  the producing capability fingerprint, producer/toolchain/tenant provenance, and the assembled snapshot it
  fed (`ON DELETE CASCADE`). An assembled snapshot's provenance therefore names every environment that
  contributed to it.
- **`projects.capability_fingerprint`** — the capability that produced each contributed project *version*
  (nullable; `NULL` for ordinary locally-indexed project versions). An assembled snapshot spans project
  versions built by different capabilities, so per-project capability is recorded, not just per-snapshot.

`LatestSchemaVersion` advances to 18; the Phase-9 identity gate folds it into every snapshot's
`identity_hash`, so an existing schema-17 base is rebuilt into a schema-18 base on first run — the safe,
expected upgrade path.

## Not the default transport

A compiler analyzer or source generator is deliberately **not** the default transport for contributions — an
explicit `sextant contribute` capture + upload is. A non-blocking incremental MSBuild hook that merely
*enqueues* a capture is a possible future addition, but it is never on the normal build's critical path.

## Offline coverage comparison

For a trusted, locally produced file, run
`sextant validate-contribution result.sxc --max-bytes 536870912 > coverage.json`.
The optional positive byte limit overrides the 512 MiB default. Validation stages the
payload on disk and limits the JSON manifest to 64 MiB. Failure exits nonzero.
The command checks framing and runs the service's structural validator against a
temporary read-only payload. It never imports, publishes, calls a provider or
verifies authorization or Git contents. SQLite execution cost and total memory use
depend on the contents of the file. Do not use this as a sandbox for hostile files.

Compare `commit` and `tree` first, then diff `projects` (sorted path/framework pairs),
`files` and `symbols` between captures of the same solution and profile. A null
`verdict` means the snapshot has no recorded coverage assessment, as is typical for
contributions. Matching counts alone cannot prove every project bound successfully.

## Capture from a leased plan

A trusted coordinator polls `POST /control/external/claim` with the control bearer or a dedicated
`SEXTANT_SERVICE_EXTERNAL_TOKEN`. A 204 means no work. Save only the response's `plan` object
outside the checkout. Keep the attempt ID and fence with the coordinator. The plan gives the repository,
commit, tree, branch, ordered relative solution paths, required project/framework pairs, schema and
analyzer versions, configuration hash and Sextant informational version including the source commit
when available. Build the service image with `--build-arg SOURCE_REVISION_ID="$(git rev-parse HEAD)"`
to include the revision when building without Git metadata. Use the same CLI build and indexing profile.

On an isolated worker, check out the exact commit with the planned origin and initialize required submodules.
Each entry in `providers` gives the checkout-relative submodule path, normalized origin, pinned commit and
provider-relative project/framework requirements. Keep those checkouts clean through capture. The CLI checks
the pins against the parent commit before loading and again after indexing.
The CLI runs the same best-effort package restore used by the service for the planned solutions before loading
the checkout. Keep the bearer outside the build environment. From the clean checkout root run the following
command with both files outside the repository.

```sh
sextant contribute --plan ../plan.json --out ../result.sxc
```

For private NuGet feeds, mount a read-only secret file outside the checkout and set
`SEXTANT_PACKAGE_SOURCE_CREDENTIALS_FILE` to its path **inside the worker**. Use one line of
`host[:port]=username:password` entries separated by `;`. The password may contain `:` but cannot
contain `;`. An unreadable, empty or malformed file fails capture without printing its contents.
For example, with the secret mounted at `/run/secrets/nuget-feeds`, run

```sh
SEXTANT_PACKAGE_SOURCE_CREDENTIALS_FILE=/run/secrets/nuget-feeds \
  dotnet /app/Sextant.Cli.dll contribute --plan ../plan.json --out ../result.sxc
```

The [credential provider](service.md#private-package-feeds-issue-231) answers NuGet authentication
challenges for the exact HTTPS host and port (default 443), even if the repository clears inherited
sources or uses its own source key. The repository must still configure the feed URL. Use a scoped,
read-only token on a trusted, isolated worker. Build code running as the worker can read the mounted
file. Keep credentials out of the plan, checkout, command arguments and logs.

Plan mode replaces the positional solution and disallows direct upload and dirty capture. It repeats
the service's strict checkout configuration and solution selection, loads the union, and records coverage,
solution membership and source bytes. Planning reads literal project targets and project references
without evaluating MSBuild. Every literal path/framework pair in `projects` is required.
`ambiguous_projects` lists paths with inherited, missing, conditional, expression-based or multiple
framework declarations. Only those paths can contribute additional frameworks, and they may be absent
when loading fails. Partial or degraded results retain the worker's coverage verdict and reasons.
Missing required pairs are accepted only when the payload's coverage records the exact project path and
framework in `exclusions` with the same capability-based reason the local indexer recorded
(`platform_unavailable` with evidence, or `legacy_project_format`). A locally skipped project may also
account for a missing pair only through a matching, documentless `evaluation_gaps` entry with a recorded
skip count; a bare aggregate skip count does not prove that omission. Any other missing pair, unexpected
path or framework, or changed version, config, commit or tree prevents publication. The normal
contribution authorization and Git verification policies apply.

For a version 3 artifact, the top-level `Projects` list covers only the main snapshot. Each provider has
a `PayloadSections` entry named `provider/<payload snapshot identity hash>` with its project count and the
canonical manifest hash derived from its own snapshot. The service reconstructs each provider manifest
from SQLite and applies authorization and Git verification to that repository and commit. The run count
includes all mapped projects. The service subtracts the provider mappings before comparing it with the
main manifest. Only the leased endpoint can publish version 3.

Send `X-Sextant-Fence` and the bearer to `POST /control/external/{id}/renew` every minute until
`POST /control/external/{id}/complete` accepts the raw file. Report capture errors with
`POST /control/external/{id}/fail?reason=capture_failed`. Stop on 409 (stale attempt) or 422 (rejected).
`GET /control/external/status` lists active jobs. Never send a leased file to the assembly endpoint.

The service opts in with `SEXTANT_SERVICE_EXTERNAL_REPOSITORIES` (comma-separated exact HTTPS URLs or
owner URLs ending in `/*`, empty by default). `SEXTANT_SERVICE_EXTERNAL_MAX_CONCURRENT` defaults to 1,
`SEXTANT_SERVICE_EXTERNAL_PLACEMENT_SECONDS` to 120, `SEXTANT_SERVICE_EXTERNAL_LEASE_SECONDS` to 300 and
`SEXTANT_SERVICE_EXTERNAL_HARD_CAP_SECONDS` to 7200. See [service settings and recovery](service.md#leased-external-jobs-503).

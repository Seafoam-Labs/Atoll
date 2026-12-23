# Architecture Overview

Atoll is a self-hosted Arch Linux AUR mirror API. It downloads AUR package metadata, stores package files with revision
history, provides fast in-memory search, and exposes each package as a cloneable Git repository over HTTP.

## Context & Goals

- **Problem:** Provide a private, searchable AUR package registry with version history and Git-compatible read access to
  PKGBUILD files.
- **Scope:** Mirrors AUR metadata and package files read-only _from AUR's perspective_ - Atoll never writes upstream.
  Local mutation endpoints are unauthenticated: trusted deployments may enable them, while publicly reachable instances
  must set `Atoll:Mutations:Enabled=false`. Git push (`git-receive-pack`) and authentication are currently out of scope.
- **Success criteria:** Search queries served from memory in < 10 ms end-to-end; metadata index stays in sync with AUR
  within the configured refresh interval (default 5 minutes). Seeded content is updated only when the optional
  package-refresh worker is enabled.

## Architecture Principles

- **MongoDB is the only authoritative state** - the in-memory index and the bare repos under `data/repos/` are both
  rebuildable caches. The index is rebuilt from MongoDB on startup. Note: the index and seed workers assume a
  **single instance**; running multiple replicas duplicates AUR fetches and races on seeding until a distributed lock is
  added.
- **Domain logic lives in services, not endpoints** - `Endpoints.cs` only routes and maps; all business rules live in
  `Services/`.
- **Boundaries follow ownership** - `Catalog` owns metadata and in-memory search; `Packages` owns authoritative package
  lifecycle; `Sync` acquires package content; `Git` owns Smart HTTP and its rebuildable repository cache. Git transport
  depends on the cache rather than `IPackageService`, and package/Git persistence does not depend on Catalog internals.
- **Host policy stays visible** - `Program.cs` composes cohesive registration groups. Sync registration preserves
  defaults, registers status stores even when workers are disabled, selects one Direct/Bulk worker or none for Off, and
  shares one
  mirror between Bulk and Refresh.

## Tech Stack

| Layer | Technology | Rationale |
| --- | --- | --- |
| Runtime | .NET 11 | Current STS runtime with built-in async primitives |
| Framework | ASP.NET Core Minimal API | Low-overhead routing; no controller boilerplate needed |
| Web UI | Blazor (Interactive Server + SSR) + Tailwind CSS v4 | Built-in web interface for catalog search, file inspection, and status dashboard |
| Database | MongoDB 8 (via MongoDB.Driver) | Flexible document model suits package metadata + per-revision content documents |
| In-memory index | ImmutableDictionary (ByNames / ByWords / ByProvides) plus derived sorted-array and posting lookups (`RelevanceIndex`) | Fast reads with a consistent per-request snapshot, no external cache tier |
| Git subprocess | CliWrap + system `git` | Reuses the `git upload-pack` implementation |
| Containerization | Docker / Docker Compose | Single `compose.yaml` spins up API + MongoDB |
| Cloud infra | Terraform (`terraform/`) | Cloud infrastructure definitions |

## Architecture

```mermaid
flowchart TD
    Client[Git / HTTP client / browser] --> Host[ASP.NET Core / Blazor]
    Host --> Catalog[Catalog / in-memory search]
    Host --> Packages[Packages application boundary]
    Host --> GitTransport[Git Smart HTTP transport]
    Host --> Sync[Direct / Bulk / Refresh]
    Host --> Security[Security scanning and access]

    Catalog --> Mongo[(MongoDB authoritative state)]
    Catalog --> Packages
    Packages --> Mongo
    Packages --> GitCache[Git repository cache]
    GitTransport --> GitCache
    GitCache --> Mongo
    GitCache --> Repos[(Bare repositories cache)]
    Sync --> Catalog
    Sync --> Packages
    Sync --> Upstream[AUR / mirror]
    Security --> Mongo
```

- **PackageIndexWorker:** Periodically downloads the AUR metadata archive (`packages-meta-ext-v1.json.gz`) with
  conditional `ETag`/`Last-Modified` headers, persists the packages whose content changed to MongoDB, and atomically
  swaps the in-memory `PackageIndexStore` snapshot. On startup, it primes the index from MongoDB so search is
  immediately available. When `DataSource:PruneDeletedPackages` is enabled, it prunes seeded packages that disappeared
  upstream (>10% drops require confirmation by a second snapshot).
- **Seed workers (Direct / Bulk):** `Seed:Mode` controls automated seeding of missing packages. Direct mode clones
  individual packages from AUR; Bulk mode batch-fetches branches from the GitHub AUR mirror into a local cache.
- **PackageRefreshWorker:** Periodically checks already-seeded packages against upstream Git HEADs, appending new
  revisions only when content changes. Shares the mirror cache with Bulk seeding.
- **PackageSecurityWorker:** Scans newly seeded or refreshed revisions using deterministic static analysis, gating
  content and Git access until verified. On startup, automatically invalidates and requeues scan results from older
  or unversioned policy versions. The pending queue is policy-aware: each document carries the minimum scanner
  policy that may claim and persist it, so a rolling deployment cannot let an older worker claim, complete, or
  downgrade work that a newer policy already claimed.
- **PackageSecurityStatusService:** Builds the `GET /v1/packages/{name}/security` read model (head revision first, then
  newest scan; an unscanned revision reads as `Pending`) and validates and queues rescan work for the package page's
  rescan button and `POST …/security/rescan` alike, so the security routes stay registration-only.
- **PackageSearchService:** Serves Atoll-native search queries in-memory from `PackageIndexStore` snapshots with zero
  database I/O.
- **AurRpcService:** Maps the same immutable metadata snapshot to the aurweb RPC v5 contract used by yay and paru. It
  also resolves split-package `pkgbase` Git requests to seeded Atoll package names.
- **Blazor Web UI:** Razor components under `Components/` provide a fast, responsive UI:
  - `PackageCatalogService`: Powers `/` with cached pre-sorted views, live filtering, and server-side pagination.
  - `PackageDetailsService`: Assembles package metadata, relations, file trees, and security verdicts.
  - `StatusDashboardService`: Aggregates worker statuses, sync metrics, and exclusions for `/status`.
- **Git services:** `GitTransferService` handles `git upload-pack` streams only. `GitSmartHttp` holds the Smart HTTP
  vocabulary (media types, cache policy) and the rule that only the fetch service is served. `GitRepositoryCache`
  owns repository paths, per-package locks, markers, materialization, and deletion. It synthesizes deterministic
  commits from retained, servable revisions; their SHAs are distinct from both Atoll revision IDs and upstream AUR
  commits.
- **Package name semantics:** `{name}` in routes is always the AUR **pkgname**. When interacting with Git mirrors or
  AUR, Atoll maps `pkgname` to its parent **pkgbase** using the in-memory index
  (`DirectPackageSeeder.ResolvePackageBase` for manual/direct seeding; the bulk and refresh candidate planners
  resolve it from the same index), correctly handling split packages.

Request paths of note (everything else is standard Minimal API routing with `GlobalExceptionHandler` converting
unhandled exceptions to RFC 9457 `ProblemDetails`):

- **Web UI:** Blazor routes (`/`, `/package/{name}`, `/package/{name}/files`, `/package/{name}/revisions`,
  `/package/{name}/diff`, `/status`) map to Razor components rendering interactive and static SSR pages directly
  backed by `PackageCatalogService`, `PackageDetailsService`, and `StatusDashboardService`.
- **Search:** `PackageSearchService` reads the current immutable `PackageIndexStore` snapshot and returns results with
  no I/O.
- **Package CRUD:** `PackageService` delegates to `MongoPackageRepository`; seeding is orchestrated by
  `DirectPackageSeeder` (`Services/Sync/Direct`), which fetches the AUR Git tree to a temp directory, reads the
  files as raw bytes, and persists them to MongoDB via `IPackageService.SeedFilesAsync`.
- **AUR RPC v5:** `AurRpcService` serves legacy GET or form-encoded POST requests at `/rpc` and path-style `/rpc/v5/…`
  requests from the in-memory catalog. Responses expose Atoll's standard `/{pkgbase}.git` aliases as `URLPath`.
- **Git Smart HTTP:** `GitTransferService` asks `IGitRepositoryCache` for a current bare repository, then pipes
  stdin/stdout to `git upload-pack`. Request bodies are buffered and their `want` lines checked against the
  repository's advertised refs first, so an unknown `want` is answered with upload-pack's own single-packet `ERR`
  rejection (HTTP 200, protocol media type) instead of a truncated stream and a mid-response exception.
  Materialization reads package revisions and scan status without mutating package
  data, and ends by packing the object store (best-effort) so fetches reuse the packfile instead of recompressing
  loose objects on every negotiation. Standard root-level `/{pkgbase}.git` aliases coexist with Atoll's
  `/packages/{name}.git` routes; split-package bases resolve to the first seeded member in deterministic name order.

## State & Storage

- **MongoDB (authoritative):**
  - `packages` — Root package documents. Stores metadata, embedded revision headers (ID, author, timestamp, message),
    `headRevisionId` pointer, and refresh sync watermarks (`lastSyncedUpstreamHead`, `lastSyncAttemptAt`,
    `lastSyncSucceededAt`, `lastSyncError`). `schemaVersion` is 3, informational on this collection: revision content
    representation is chosen by field presence in `package-revisions`. Indexed on `packageName` at startup.
  - `package-revisions` — Normalized snapshot file content (one document per retained revision, keyed by
    `{packageName}:{revisionId}`). Each file is stored as raw bytes (`contentBytes`, BSON binary) with its byte
    size and SHA-256; `schemaVersion` is 3. Documents written before schema 3 may still carry the legacy UTF-8
    string `content`, which is dual-read by re-encoding the stored string to UTF-8. New writes never produce
    `content`, and readers pick the representation by field presence, not by version, so no migration is
    required for the store to keep serving what it holds. That is self-consistency, not correctness: rows
    written through the pre-schema-3 lossy ingestion carry replacement characters wherever upstream bytes
    were not valid UTF-8, while the recorded SHA-256 is of the true upstream bytes — the re-encoded bytes
    do not match it. Such rows are repaired only by re-ingestion: refresh after an upstream move, or delete
    and re-seed (see SYNC.md). History length does not bloat root package documents; snapshots are capped by
    MongoDB's 16 MiB BSON limit.
  - `package-security-scans` — Security state and findings per revision (keyed by `{packageName}:{revisionId}`).
    Indexed on `(status, requiredPolicyVersion, leaseUntil)` for the policy-aware scanner work queue,
    `(packageName, isHead)` for head lookups and package-scoped reads, and `(isHead, status, packageName)` so the
    package catalog's head-status projection and the status dashboard's per-status counts are served from the index
    without fetching documents that carry findings. A row's lifetime is bounded by its revision: append-time
    eviction, startup compaction, and package deletion all cascade to scan rows (deleted after the revision content
    documents, so a crash leaves a reclaimable orphan row, never a live revision without scan state). Read paths
    intersect scan rows with `packages.revisions`, so a stray row never publishes a revision that 404s.
  - `seed-exclusions` — Records pkgbases whose revision content exceeds the 16 MiB document limit, preventing endless
    retries during seed and refresh.
  - `aur-metadata` — Copy of the AUR metadata dump, keyed by pkgname (`_id` = name) and delta-synced per refresh
    cycle. Boot cache for the in-memory index only, with no secondary indexes.
  - Timestamp fields are BSON dates (UTC, millisecond precision), registered process-wide by a module
    initializer so range filters, TTL indexes, and external tooling see real dates. Documents written before
    that registration may still embed `{ DateTime, Ticks, Offset }` subdocuments; the driver reads both forms
    (legacy rows keep tick precision), so no migration is required for correctness. Until a backfill rewrites
    old rows, operator range queries over them need the dotted form (e.g. `createdAt.DateTime`).
- **In-memory index (cache):** `PackageIndexStore` maintains an immutable snapshot of `ByNames`, `ByWords`, and
  `ByProvides` lookup tables. Rebuilt on startup from MongoDB and swapped atomically on metadata refresh.
- **On-disk Git repos (cache):** Bare repositories under `data/repos/` (configurable via `Atoll:Git:RepositoriesPath`),
  lazily materialized from `package-revisions`. Re-materialized whenever the head revision or security status changes.
- **Derived caches:** the in-memory index, the bare repos, the HybridCache entries, and the shared AUR mirror,
  with their invalidation rules and staleness windows, are catalogued in [Caching](CACHING.md).
- **Limits & containment:**
  - `MaxRevisions` (default 10) caps retained revision history per package. Append-time trimming only
    bounds packages that change, so a startup sweep (`PackageRevisionCompactionWorker`) trims stored
    history down to a lowered cap.
  - `MaxFileBytes` (default 5 MB) is enforced on the raw byte length of each file; each file stores its SHA-256
    over those bytes. The rule applies to invalid UTF-8 and BOM-prefixed content exactly as it does to text.
  - Revision IDs hash the package name plus ordinally sorted file names and per-file hashes (over raw bytes),
    independent of input order. Because revision IDs are content hashes, existing documents are never rewritten in
    place.
  - The 16 MiB BSON limit applies per revision document. A conservative estimate avoids routine serialization; documents
    near the limit are measured exactly. Oversized packages are recorded in `seed-exclusions`.
  - Disk growth for bare repos is unbounded (~116k bare repos if full AUR is seeded). Use `Seed:Mode=Off` or monitor
    storage/inodes.
- **Schema rollout and rollback:** Schema 3 is forward-only: pre-fix binaries have no mapping for `contentBytes`,
  so stop the old instance before the first new write and take a database backup. `git-v5` and security policy 5
  take effect on startup; policy 5 requeues every older scan, and content/Git stay gated until the worker catches
  up (`atoll_securityscan_pending`). Rolling back requires restoring the pre-deploy database or deleting/reseeding
  packages written by the new code; do not run pre-fix and post-fix binaries concurrently against one database.

## API

- **Base URLs:** `http://localhost:8080` (container), `http://localhost:5290` (dev)
- **Style:** REST, JSON · **Authentication:** none (open read/write; trusted networks only) ·
  **Versioning:** URL segment (`/v1/…`) via `Asp.Versioning` · **Error format:** RFC 9457 `ProblemDetails`
- **Version semantics:** The JSON REST surface (`/v1/search`, `/v1/packages/…`) is versioned by URL segment;
  unversioned paths and unknown versions (`/v2/…`) return `404`. Responses advertise supported versions via the
  `api-supported-versions` header. Protocol-fixed surfaces stay version-neutral: AUR RPC (`/rpc`, `/rpc/v5/…`) and
  Git Smart HTTP (`/packages/{name}.git`, `/{name}.git`) are built by yay/paru and git clients, which cannot carry
  an API version segment; `/health` and `/metrics` are operational endpoints.
- **OpenAPI:** One document per API version, served by `MapOpenApi().WithDocumentPerVersion()` (e.g.
  `/openapi/v1.json`). Minimal API handlers use typed results so response status codes and JSON models are inferred.
  `GET /v1/packages/{name}/security` documents its history and single-revision `200` payloads with `oneOf`;
  `ProducesJsonOneOf` supplies this metadata because ASP.NET Core 10 otherwise retains only one response type per
  status code and content type. Revisit the helper when upgrading to .NET 11, which supports this composition
  natively.
- **Package content shape:** `GET /v1/packages/{name}` and `GET /v1/packages/{name}/versions/{sha}` return
  `PackageFiles`. `files` maps every valid-UTF-8 file to text; `binaryFiles` maps every invalid-UTF-8 file to base64
  and is omitted when empty, so text-only responses are unchanged. A file is text exactly when its whole byte array
  is valid UTF-8, the condition
  under which a JSON string round-trips losslessly; clients that need the full tree must merge both maps. Every
  legacy content string is valid UTF-8 by construction, so a corrupt legacy binary stays in `files` until the
  package is re-ingested.

### Search parameters

`/v1/search` accepts two query parameters:

- `query` - the search text. The legacy modes (`name`, `words`, `provides`) read it as a comma-separated batch of
  values (e.g. `?query=linux,zen`); `relevance` reads it as free text split on whitespace and commas. An omitted or
  empty query deliberately returns `200` with no results rather than `400`.
- `by` - `name` (exact match), `words` (token intersection over Name/Description/Keywords, ordered by votes),
  `provides` (exact provides match), or `relevance` (deterministic tiered ranking over exact names, provides, name
  prefixes/tokens, and word postings; no typo tolerance). Defaults to `name`.
- Caps are deliberate per mode: `name` and `provides` are uncapped hydration lookups bounded only by URL length (the
  paged index feed hydrates ≤ 100 names at a time through them), while `words` and `relevance` cap at
  `Atoll:Search:MaxRankedResults` (range 1-1000; class default `50`, served as `200` by `appsettings.json` and the
  AWS task definition). Because `/v1/search` has no paging, the cap is the whole result set a REST client can reach.
  Raising it grows every ranked response; the recorded `relevance` rate gate in
  [benchmark](../benchmark/README.md) was measured at `50`.
- `relevance` accepts at most 256 decoded characters and 8 terms; an over-bound query is rejected with `400`
  `ProblemDetails`. It returns a bare `AurPackageMetadata[]` with no per-hit score, ordered by coverage, match
  quality, votes, then name.

### Package index

`GET /v1/packages` is the paged feed over the seeded-package set (MongoDB `packages` collection), designed for
external UI clients:

- `page` (1-based, default `1`), `limit` (default `50`, max `200`), `sortBy` (`name` (default), `votes`,
  `popularity`, or `version`; a single key, no multi-key sorting), and `order` (`asc` (default) or `desc`, applied
  uniformly to every key); out-of-range or malformed values return `400`.
- Ordering is `packageName` ascending for the default `sortBy=name&order=asc` (paged in MongoDB, so pages are
  deterministic). Every other combination ranks the seeded-package set through cached per-sort name views
  (`PackageIndexRanker`): votes, popularity, and version only exist in the in-memory catalog, not Mongo, so a
  page costs one name-filtered Mongo query instead of sorting the whole seeded set. Invalidation, TTLs, and the
  staleness bounds of those entries are in [Caching](CACHING.md). Tie-breaking is on `packageName` ascending for
  deterministic pages. Packages absent from
  the catalog rank as zero votes/popularity and sort first (ascending) or last (descending) on version; version
  strings compare ordinally, not semver-aware. A `page` beyond the last returns `200` with empty `items`; an
  empty corpus reports `totalItems: 0` and `totalPages: 0`.
- Each row projects the mirror-side columns (`name`, `createdAt`, `updatedAt`, `headRevisionId`, `revisionCount`);
  the embedded revisions array is never transferred. Catalog fields (`description`, `version`, `numVotes`,
  `popularity`, `outOfDate`, `url`, `maintainer`, `packageBase`, `firstSubmitted`, `lastModified`, `license`,
  `depends`, `makeDepends`, `optDepends`, `provides`) join per row from the live in-memory index at read time, so a
  browse row and its detail pane need one request, not two.
- Nullability on those joined fields separates mirror state from catalog state: `null` means the package is
  absent from the current AUR dump (pruned upstream, or the index has not loaded yet), while `[]` on an array
  field means the dump carries the package with no entries for that key. `outOfDate` is also `null` when upstream
  reports the package current, and `url`/`maintainer` also for a dump-present package (no `url=` set, or an
  orphan package, which is ~12% of the corpus). `firstSubmitted`/`lastModified` are epoch seconds and read `0`
  when the dump omits them, since the catalog holds them as non-nullable. `packageBase` is the AUR pkgbase: it
  differs from `name` on ~7% of split packages and is the segment a Git clone URL needs. Cost on the measured
  corpus (119,808 entries, 2026-09-23): the dependency arrays add 42 chars of content at p50 and 475 at p99 per
  row, and the fifteen joined fields grow an average row by roughly 240 B, putting a `limit=200` page near 135 KB
  uncompressed. Response compression covers that in every deployment, since `EnableForHttps = true` lifts the
  framework's HTTPS exclusion (see [Deployment](DEPLOYMENT.md)). Remaining catalog fields (`conflicts`,
  `keywords`, `groups`, `replaces`, `checkDepends`, `coMaintainers`, `submitter`, `urlPath`, `id`,
  `packageBaseId`) stay hydration-only through `GET /v1/search?by=name&query={page names}` (keep batches ≤ 100
  names so URLs stay short).
- On the sorted paths `totalItems`/`totalPages` describe the cached name snapshot the page is sliced from, so a
  name deleted between the ranking build and the page fetch drops out and shortens the page instead of
  re-ranking. The default `name` ascending path keeps a live Mongo count, where concurrent seeding can skew
  `totalItems` slightly against `items`. Acceptable for a browse feed.

### Endpoints

| Method | Path | Description |
| --- | --- | --- |
| GET/HEAD | `/health` | Liveness only - does not check MongoDB or index readiness (version-neutral) |
| GET | `/metrics` | OpenTelemetry metrics in Prometheus format (see Operations; version-neutral) |
| GET | `/v1/search?query=…&by=name\|words\|provides\|relevance` | In-memory package search (legacy modes take comma-separated values, `relevance` free text) |
| GET/POST | `/rpc` | aurweb-compatible RPC v5 endpoint for yay/paru (version-neutral) |
| GET | `/rpc/v5/{operation}/…` | Path-style aurweb RPC v5 endpoint (version-neutral) |
| GET | `/v1/packages?page=…&limit=…&sortBy=…&order=…` | Paged seeded-package listing for UI clients (default 50, max 200 per page; `sortBy` one of `name`\|`votes`\|`popularity`\|`version` with `order` `asc`\|`desc`, defaulting to `asc`; rows carry nullable catalog fields `description`/`version`/`numVotes`/`popularity`/`outOfDate`/`url`/`maintainer`/`packageBase`/`firstSubmitted`/`lastModified`/`license`/`depends`/`makeDepends`/`optDepends`/`provides` joined from the live index) |
| POST | `/v1/packages/{name}/seed` | Clone from AUR and persist (409 if exists). `403` when `Atoll:Mutations:Enabled=false` |
| GET | `/v1/packages/{name}` | Get head revision files (`files` text map plus optional base64 `binaryFiles`) |
| GET | `/v1/packages/{name}/versions` | Get revision history |
| GET | `/v1/packages/{name}/versions/{sha}` | Get specific revision files (`files` text map plus optional base64 `binaryFiles`) |
| GET | `/v1/packages/{name}/tarball` | Download a revision snapshot as `.tar.gz` (`?rev={sha}`, defaults to head; ungated human review surface, see the SECURITY.md gating section) |
| DELETE | `/v1/packages/{name}` | Delete package data, security scans, and materialized Git repo. `403` when `Atoll:Mutations:Enabled=false` |
| GET | `/v1/packages/{name}/security` | Get per-revision security status (`?revision={sha}` for one revision) |
| POST | `/v1/packages/{name}/security/rescan` | Mark a revision for re-scan (`?revision={sha}`, defaults to head). `403` when `Atoll:Mutations:Enabled=false` |
| GET | `/packages/{name}.git/info/refs?service=git-upload-pack` | Git ref advertisement (version-neutral) |
| POST | `/packages/{name}.git/git-upload-pack` | Git pack negotiation and transfer (version-neutral) |
| GET/POST | `/{pkgbase}.git/...` | AUR-compatible aliases for the same Git Smart HTTP operations (version-neutral) |

### Web UI routes

| Path | Render Mode | Description |
| --- | --- | --- |
| `/` | Interactive Server | Package catalog search - Best match is the default mode, `?mode=name\|words\|provides` keeps the legacy matchers, a blank query lists everything in name order - with live filtering (all/seeded/unseeded) and sorting |
| `/package/{name}` | Static SSR | Package details, metadata, relationships, clone block, security banner |
| `/package/{name}/files` | Static SSR | PKGBUILD and source file viewer across revisions (client-side syntax coloring via self-hosted highlight.js) |
| `/package/{name}/revisions` | Static SSR | Revision history list and static security analysis findings |
| `/package/{name}/diff` | Static SSR | cgit-style comparison of two stored revisions (`?from=`/`?to=`, defaulting to the target's parent). Content is read from Mongo and diffed server-side by the `git` CLI via `ITextDiffer`, so no revision is ever resolved from the rebuildable bare-repo cache |
| `/status` | Static SSR | Operational dashboard: index sync, workers, security scans, exclusions |

Helper setup and RPC/Git compatibility details are documented in [Using yay and paru](AUR_HELPERS.md).

`DELETE` removes derived scan/cache state before authoritative package data, so failures remain retryable. Cache cleanup
and package deletion hold the same per-repository lock used by materialization, preventing a concurrent request from
resurrecting the repository. `GitTransferService` also verifies that the MongoDB package still exists before serving it.

### Security scanning

Seeded AUR content is untrusted. Atoll uses deterministic static analysis and a durable per-revision scan state to gate
content and Git access; search, package lists, history, and security status remain available as metadata. New and
refreshed revisions are blocked until they verify. The full threat model, scan rules, worker pipeline, access decisions,
configuration, and limitations are documented in [Package security scanning](SECURITY.md).

## Key Decisions (ADRs)

| Decision | Rationale | Trade-offs | Status |
| --- | --- | --- | --- |
| In-memory search index (no Elasticsearch) | Fast reads (< 10 ms); full AUR metadata fits easily in RAM (~100 MB). | Must rebuild on restart; no typo tolerance (deterministic tier ranking only). | Active |
| Normalized `package-revisions` storage | Avoids 16 MiB document growth as revisions accumulate; keeps `packages` documents lean. | Content reads take an extra indexed query; two-document writes on append without distributed transactions. | Active |
| Raw-byte package content | One authoritative `byte[]` representation from ingestion through storage and serving removes the lossy decode/re-encode round trip; strict UTF-8 applies only at REST/UI/diff text edges, and the scanner gets a separate BOM-aware scan-only view. | Legacy revisions keep a string `content` until re-ingested (dual-read shim); binary REST responses grow ~33% from base64; storage is forward-only at schema 3. | Active |
| Subprocess execution for `git upload-pack` | Reuses complete and standard Git smart HTTP protocol implementation. | Requires `git` binary in container; small process-spawn overhead per Git fetch. | Active |
| Atomic snapshot swap in `PackageIndexStore` | Lock-free, zero-contention reads; consistent view per query. | Full index rebuild on refresh; temporary 2× peak memory during rebuild. | Active |
| Name-keyed delta sync of `aur-metadata` | The dump moves ~4-185 packages per 5-minute cycle, so diffing against the in-memory index and upserting only the difference cut ~240k write operations per cycle to O(hundreds) and removed the collection's secondary index. | Loses the atomic pointer swap: a boot landing mid-write reads a mixed collection, which converges on the next cycle. Migration deploys boot with an empty index until the first full sync lands. | Active |
| Cached sorted views in `PackageCatalogService` | Fast UI pagination over 100k+ packages. Each `(generation, sort)` is pre-sorted once into an array reference, and the worker's post-cycle warm rebuilds the default sorts off the request path. | First access per sort pays O(N log N) only when the warm did not cover it (a failed warm, a non-default sort). Substring queries still scan linearly (~10-25 ms). | Active |
| Frozen seeded/head snapshot in `PackageCatalogService` | Row filters probe a `FrozenSet`/`FrozenDictionary` instead of immutable hash collections; the seeded-filter scenario drops ~2.3x at 85k packages and the rebuild is ~2.7x faster. | ~5.5 MB more transient garbage per rebuild; head-status changes are not invalidated and can lag one TTL in the list, and a head promotion forces the last-wins indexed build. Window bounds in [Caching](CACHING.md). | Active |
| HybridCache for the TTL caches (`PackageIndexRanker`, catalog seeded snapshot, status dashboard) | Bounds the sorted REST feed (the seeded set is ranked once per sort into a cached name array, so a page costs O(limit) instead of sorting ~118k enriched rows) while collapsing three bespoke gate/epoch/TTL implementations into one library pattern: `GetOrCreateAsync` with keys from `AtollCacheKeys`, TTLs from `Atoll:Caching`, and the `catalog` tag. | Per-instance invalidation and coalescing only (no backplane), with the known invalidation windows, the extra Mongo list per window, and the discardable size-check serialization documented in [Caching](CACHING.md). | Active |
| Response compression (Brotli + Gzip) | Reduces dynamic SSR and API payload sizes ~5× without external infrastructure; `EnableForHttps = true` keeps it active behind the TLS-terminating proxy, where the CloudFront edge cannot compress streaming dynamic responses. | Minor CPU overhead (mitigated by `Fastest` level). Accepts the BREACH exposure of compressing pages that carry the antiforgery cookie and Blazor circuit token; residual risk accepted for a public-metadata mirror (see [Deployment](DEPLOYMENT.md)). | Active |
| Open endpoints / Trusted network model | Keeps the API and Git clone surface simple and standard for self-hosted instances. | Anyone on the network can mutate data unless `Atoll:Mutations:Enabled=false` is set. | Active |
| URL-segment REST versioning (`Asp.Versioning`) | The JSON REST surface evolves without breaking pinned clients: `/v1/…` reserves the contract, and a future breaking revision ships side-by-side as `/v2/…`. Query/header readers are disabled so the version is unambiguous and cache-friendly. | AUR RPC, Git Smart HTTP, `/health`, and `/metrics` stay version-neutral forever (client-built URLs); unsupported or unversioned paths `404`. Breaking move off the old unversioned `/search` and `/packages` paths. | Active |

Security notes not covered by the ADRs: options are validated on startup via Data Annotations (`[Required]`, `[Range]`,
`[Url]`); raw stack traces are never returned to clients; `git-receive-pack` (push) is explicitly rejected with
`403 Forbidden`.

**Git identity compatibility:** commit identity depends on ordered revisions, trees and executable modes, sanitized
revision authors, timestamps, messages, and parent order. The `git-v2` marker introduced corrected author identities;
older local caches rebuild lazily and receive new synthesized SHAs once. The `git-v3` marker adds a packed object
store and feeds only the marker string, so that rebuild leaves the served SHAs untouched. The `git-v4` marker pins
commit timestamps to UTC: a bare unix timestamp made git stamp the host's local timezone offset into the commit
object, so hosts in different timezones (or across a DST switch) synthesized different SHAs for the same history.
That rebuild changes the served SHAs once more. The `git-v5` marker records raw-byte materialization: blobs are
written from the stored bytes instead of a re-encoded string. It forces a one-time lazy rebuild of every bare repo;
an unchanged stored revision produces the same bytes and synthesized history, so unaffected packages keep their
served SHAs, while a package whose bytes are corrected by re-ingestion changes SHAs only when the corrected
revision becomes the head.

## Operations

- **Deployment:** `Atoll.Api/Dockerfile` builds the image (installs the `git` CLI); `compose.yaml` orchestrates API +
  MongoDB 8 with a health check on Mongo. Named volumes `atoll-data` (Git repos) and `mongo-data` persist state.
  Single-instance only (see Principles).
- **Configuration:** `appsettings.json` + Data Annotation validation for local dev; 12-factor environment variables for
  containers (see `compose.yaml` for an example).
- **Logging:** ASP.NET Core structured console logging; workers log seeding progress, refresh status, and errors.
  `Activity.Current?.Id` is captured in error logs for correlation. The OpenTelemetry logger provider also exports
  structured records over OTLP, attaching `trace_id` / `span_id` when emitted inside a sampled activity, while the
  console logger keeps the `awslogs` CloudWatch stream.
- **Metrics:** `GET /metrics` still serves OpenTelemetry metrics in Prometheus exposition format. Custom `atoll_*`
  instruments cover process uptime and a 10-second heartbeat (`atoll.process.heartbeat_age`, exported as
  `atoll_process_heartbeat_age_seconds`), search request count, index sizes (by names / provides / words), AUR
  refresh statistics (cumulative attempts/successes/failures counters, a consecutive-failure gauge, last timestamps),
  bulk-seed statistics, security-scan statistics (throughput, outcomes, backlog depth), and package-refresh
  statistics; ASP.NET Core request metrics, outbound HTTP client metrics (AUR / mirror fetches via
  `OpenTelemetry.Instrumentation.Http`), and built-in .NET runtime metrics are included. Alerting lives in the
  infrastructure layer (`terraform/alerting.tf`); the app's `atoll_*` series are not shipped to CloudWatch.
  The one exception is the metadata-refresh alarm: the refresh worker writes the
  `Atoll/MetadataRefresh` / `RefreshConsecutiveFailures` gauge to stdout as a CloudWatch embedded-metric-format
  (EMF) record once per cycle, and CloudWatch Logs extracts it from `/ecs/atoll-api` — no task role or
  `PutMetricData` call is involved.
- **Tracing:** ASP.NET Core (with SignalR support off so Blazor `ComponentHub/*` render callbacks stay out),
  `HttpClient`, and the custom `Atoll` `ActivitySource` are enabled. Background loop families emit bounded spans
  (`index.refresh`, `bulk.seed`, `direct.seed`, `package.refresh`, `security.scan`, `revision.compaction`, plus a
  `direct.seed.package` child) with high-cardinality package/revision ids carried as tags only.
  `CircuitSpanNameProcessor` renames each Blazor circuit span to the constant `Circuit`, keeping the Jaeger
  operations index bounded. Sampling is deployment configuration (`OTEL_TRACES_SAMPLER`
  `parentbased_traceidratio`, argument `1.0`).
- **Telemetry export:** Resource identity is fixed at `service.name=atoll-api`, `service.namespace=atoll`, and
  `deployment.environment.name=production`, with no auto-generated instance id. The app exports OTLP/HTTP
  protobuf for metrics, logs, and traces to `http://localhost:4318`; in AWS the `otelcol` sidecar
  (`otel/opentelemetry-collector-contrib:0.166.0`) receives on loopback, upserts those three resource attributes,
  batches, and forwards all three signals with gzip and TLS to `obs.seafoam-labs.org:8443` using the
  `OBS_INGEST_TOKEN` secret injected from `/seafoam-obs/atoll-ingest-token`. The sidecar also sets
  `VL-Stream-Fields` so VictoriaLogs streams key on the three dotted resource attributes. `compose.yaml` bundles
  the `grafana/otel-lgtm` development stack (OTel Collector, Prometheus, Loki, Tempo, Grafana) with a provisioned
  Atoll dashboard (`observability/grafana/`).
- **Health:** `/health` is liveness only. There is no readiness signal - the search index may be empty on first requests
  after a cold start, and `/health` does not verify MongoDB connectivity.

## Follow-up work

- Add periodic full verification for pkgbases unavailable from the mirror; direct-AUR fallback is already used when a
  mirror branch is unavailable.
- Expand scanner coverage, add source-host policy, and add manual overrides. Git already excludes pending, flagged,
  errored, and unscanned historical revisions while security is enabled.
- Evaluate content-addressed deduplication or GridFS/chunked storage for revision snapshots larger than MongoDB's 16 MiB
  document limit.
- Remove the legacy `content` dual-read once no `package-revisions` document carries a string `content` field (query
  `files` with `$objectToArray` and `$type`). Do not rewrite documents in place to reach zero: revision IDs are
  content hashes, so shim removal needs a deliberate cleanup or a full resync.
- `PackageCatalogService` substring queries and seeded/security filters still walk the full sorted view on every call
  (~10-25 ms at ~85k packages, even for a single-hit query) - a real substring/prefix index would be needed to remove
  this floor. The per-row seeded/head probe is a frozen-collection lookup, so the walk itself is what remains.
  Empty-query default views bypass the walk via the per-sort cached sorted views (2026-08-23; replaced the
  earlier top-K heap).

## References

- AUR package metadata dump: `https://aur.archlinux.org/packages-meta-ext-v1.json.gz`
- AUR RPC interface: `https://aur.archlinux.org/rpc`
- Git Smart HTTP protocol: `https://git-scm.com/docs/http-protocol`
- Local setup and quickstart: see [README](../README.md)
- Development setup and local tooling: see [DEVELOPMENT.md](DEVELOPMENT.md)
- Derived caches and staleness windows: see [CACHING.md](CACHING.md)
- Package seeding and refresh: see [SYNC.md](SYNC.md)
- Package security scanning: see [SECURITY.md](SECURITY.md)
- Deployment guide: see [DEPLOYMENT.md](DEPLOYMENT.md)

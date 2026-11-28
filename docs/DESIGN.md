# NuGet Mirror system design

| Field | Value |
|---|---|
| Document set | NuGet Mirror architecture documentation |
| Status | Ready for review |
| Revision | 6 |
| Revision date | 2026-11-27 |
| Inspected source baseline | `2d7bb4546c0b1b5cfafcbdf1cf1792d8a3a2408a` |

Companion: [Catalog-to-metadata runtime workflow](WORKFLOW.md#one-poll-cycle)

## Purpose, audience, and scope

This document describes the current architecture of the `nuget-mirror` command-line
tool for maintainers, contributors, and operators. It covers the executable boundary,
configuration, polling pipeline, concurrency, persistence, retries, cancellation, and
known evidence limits.

This is descriptive documentation. It does not propose runtime changes, define a
delivery schedule, or treat observed behavior as approved future design.

## Current-state cautions

> **Registration page reconstruction:** if any registration page is not inline, the
> reconstructed response contains only pages fetched from links; pages that were
> already inline are not added to that response. This is observed behavior, not a
> statement of intent.
> ([PackageMetadataWorker.cs:185-216](../src/nuget-mirror/PackageMetadataWorker.cs#L185-L216))

> **Metadata write completion is not a reliable retry boundary:** each file is opened
> with `FileMode.Create` and serialized directly. The worker sets `done = true` before
> the writer and stream are disposed. If disposal throws, the catch logs a retry and
> waits five seconds, but the loop then exits; the partial file may remain and the
> cycle may advance its cursor.
> ([PackageMetadataWorker.cs:117-139](../src/nuget-mirror/PackageMetadataWorker.cs#L117-L139))

> **Retries are unbounded but not uniform:** catalog-page processing retries every
> five seconds until success or cancellation. Metadata processing retries failures
> caught before `done = true`; a failure during writer/stream disposal is logged as
> a retry, but is not retried. Other uncaught failures can end the poll loop or strand
> pipeline stages.
> ([CatalogLeafItemProducer.cs:69-99](../src/nuget-mirror/CatalogLeafItemProducer.cs#L69-L99),
> [PackageMetadataWorker.cs:117-139](../src/nuget-mirror/PackageMetadataWorker.cs#L117-L139))

> **Cancellation gap:** the package-ID mapper's fallback `WriteAsync` does not pass
> the cancellation token. In that case the `MirrorService` execution task cannot
> complete; the effect on host or process shutdown depends on unverified
> generic-host stop behavior.
> ([MirrorService.cs:120-123](../src/nuget-mirror/MirrorService.cs#L120-L123))

> **Skipped IDs:** invalid package IDs are warning-logged and skipped. A batch can
> complete and advance its cursor without creating metadata for those IDs.
> ([PackageMetadataWorker.cs:66-115](../src/nuget-mirror/PackageMetadataWorker.cs#L66-L115),
> [MirrorService.cs:91-103](../src/nuget-mirror/MirrorService.cs#L91-L103))

> **Worker counts are not validated:** zero producers can return and persist the last
> selected page cursor without emitting leaves. Zero consumers can let a batch of at
> most `128` IDs complete without writing metadata; a larger batch can block on the
> package channel. Negative counts fault worker setup; a producer setup fault can
> leave the leaf channel incomplete.
> ([MirrorOptions.cs:15-16](../src/nuget-mirror/MirrorOptions.cs#L15-L16),
> [CatalogLeafItemProducer.cs:55-64](../src/nuget-mirror/CatalogLeafItemProducer.cs#L55-L64),
> [CatalogLeafItemProducer.cs:101-109](../src/nuget-mirror/CatalogLeafItemProducer.cs#L101-L109),
> [PackageMetadataWorker.cs:58-61](../src/nuget-mirror/PackageMetadataWorker.cs#L58-L61),
> [MirrorService.cs:67-95](../src/nuget-mirror/MirrorService.cs#L67-L95))

> **Uncaught poll-loop failures stop polling in this service execution:** cursor
> reads/writes and failures outside the concurrent pipeline's retry loops are not
> caught by the polling loop. Whether the host exits or remains running after the
> hosted task faults is unverified.
> ([MirrorService.cs:40-51](../src/nuget-mirror/MirrorService.cs#L40-L51),
> [MirrorService.cs:58-103](../src/nuget-mirror/MirrorService.cs#L58-L103))

> **Catalog-index read failures silently stall the pipeline:** if the index read
> throws, the producer faults before completing the leaf channel. The mapper and
> consumers wait in token-aware channel reads until cancellation; repository code
> does not log the producer failure before then. Cancellation releases those waits,
> after which the poll task ends faulted.
> ([CatalogLeafItemProducer.cs:38-52](../src/nuget-mirror/CatalogLeafItemProducer.cs#L38-L52),
> [MirrorService.cs:87-95](../src/nuget-mirror/MirrorService.cs#L87-L95),
> [MirrorService.cs:110-123](../src/nuget-mirror/MirrorService.cs#L110-L123),
> [PackageMetadataWorker.cs:58-66](../src/nuget-mirror/PackageMetadataWorker.cs#L58-L66))

> **The saved cursor can skip unprocessed leaves:** BaGet's pinned page-selection
> implementation sorts pages and includes the first page past `maxCursor`, when one
> exists. Unless `MaxPages` removes that page, the producer filters out its leaves above
> `maxCursor` but saves its later page timestamp. Once that cursor is committed,
> excluded leaves with timestamps in `(maxCursor, saved cursor]` will not be
> processed by later forward polls. Their package metadata may remain stale or
> missing until a later processed leaf for the same package ID triggers a refresh
> or a replay from an earlier cursor successfully processes that ID. A restart
> alone reloads the committed cursor; it does not rewind it. If a later cycle has
> `minCursor > maxCursor`, it still runs: a page newer than the minimum can advance
> the cursor with every leaf filtered out. This can repeat while newer catalog pages
> remain ahead of the registration cursor. An empty selection returns `minCursor`;
> `MaxPages` at or below zero therefore makes no cursor progress.
> ([CatalogLeafItemProducer.cs:40-53](../src/nuget-mirror/CatalogLeafItemProducer.cs#L40-L53),
> [CatalogLeafItemProducer.cs:77-109](../src/nuget-mirror/CatalogLeafItemProducer.cs#L77-L109),
> [BaGet page selection, v0.3.0-preview4](https://github.com/loic-sharma/BaGet/blob/v0.3.0-preview4/src/BaGet.Protocol/Extensions/CatalogModelExtensions.cs#L71-L97))

## System context and boundaries

The repository contains one `net5.0` executable project packaged as a .NET tool named
`nuget-mirror`.
([nuget-mirror.csproj:3-18](../src/nuget-mirror/nuget-mirror.csproj#L3-L18))
The executable accepts a directory argument, starts a generic host, and runs one
background service.
([Program.cs:22-62](../src/nuget-mirror/Program.cs#L22-L62),
[Program.cs:103](../src/nuget-mirror/Program.cs#L103))

```mermaid
flowchart TD
    CLI["CLI and Generic Host"] --> Service["MirrorService"]
    Service -->|Read and commit| LocalCursor["Local cursor.json"]
    Service -->|Read maximum| ParentCursor["PackageMetadataCursor"]
    ParentCursor -->|GET cursor| API["NuGet V3 endpoints"]
    Service -->|Start pipeline| Producer["Catalog producer"]
    Producer -->|GET index and pages| API
    Producer --> LeafChannel["Bounded leaf channel"]
    LeafChannel --> Mapper["Deduplicate package IDs"]
    Mapper --> IdChannel["Bounded package-ID channel"]
    IdChannel --> Workers["Metadata consumers"]
    Workers -->|GET registration metadata| API
    Workers -->|Write| MetadataFiles["Local metadata JSON files"]
```

NuGet protocol operations are provided by `BaGet.Protocol` version
`0.3.0-preview4`; the repository does not contain that dependency's implementation.
([nuget-mirror.csproj:11-18](../src/nuget-mirror/nuget-mirror.csproj#L11-L18))
The endpoint discovery, HTTP client, and page-selection implementations at that
dependency tag were inspected for the API trace below. Other external behavior
remains bounded by the [evidence limits](#evidence-limitations-and-source-reading-order).

### NuGet API discovery and catalog leaf locations

`https://api.nuget.org/v3/index.json` is a **service directory**, not a catalog page
or a list of leaves. `Program` supplies that URL to `NuGetClientFactory`. On its first
client operation, BaGet fetches the service index, selects resource URLs from
`resources[]`, and caches the resulting clients and index for that factory without
refreshing them. `PackageMetadataCursor` also caches its discovered cursor URL.
An endpoint remap is not discovered by these instances until they are recreated,
such as by restarting the process.
([Program.cs:79-87](../src/nuget-mirror/Program.cs#L79-L87),
[BaGet factory, v0.3.0-preview4](https://github.com/loic-sharma/BaGet/blob/v0.3.0-preview4/src/BaGet.Protocol/NuGetClientFactory.cs#L145-L198),
[PackageMetadataCursor.cs:34-47](../src/nuget-mirror/PackageMetadataCursor.cs#L34-L47),
[NuGet service-index contract](https://learn.microsoft.com/nuget/api/service-index))

The following URLs and JSON fields were checked against nuget.org on 2026-11-27.
The page and leaf are concrete examples, not fixed inputs: the mirror follows the
URLs returned by each response rather than constructing catalog page or leaf paths.

| Resource | URL or discovery rule | What the mirror reads |
|---|---|---|
| Service index | `GET https://api.nuget.org/v3/index.json` | `resources[].@type` and `resources[].@id`. |
| Catalog index | Resource type `Catalog/3.0.0` currently points to `https://api.nuget.org/v3/catalog0/index.json`. | `GetIndexAsync` reads its `items[]`: page URLs (`@id`), page commit timestamps, and counts. |
| Catalog page | `GetPageAsync(pageItem.CatalogPageUrl)` follows an index item's `@id`, for example `https://api.nuget.org/v3/catalog0/page8600.json`. | The page's `items[]` contains leaf summaries, including `@id`, `@type`, `commitTimeStamp`, `nuget:id`, and `nuget:version`. |
| Individual catalog leaf | A page item's `@id`, for example `https://api.nuget.org/v3/catalog0/data/2019.07.11.01.00.43/amazon.cdk.aws.kinesisfirehose.0.12.0.json`. | **Not fetched by this mirror.** The producer passes the summary already present in the page to the leaf channel. |
| Registration index | BaGet prefers `RegistrationsBaseUrl/3.6.0`, currently `https://api.nuget.org/v3/registration5-gz-semver2/`, then appends `<lowercase-id>/index.json`. | Workers fetch current package metadata, not the catalog leaf's historical details. Linked registration pages are fetched separately. |
| Upstream registration cursor | `PackageMetadataCursor` explicitly selects unversioned `RegistrationsBaseUrl`, currently `https://api.nuget.org/v3/registration5-semver1/`, then appends `cursor.json`. | Its JSON `value` supplies `maxCursor`. This is a different resource selection from the worker's registration base. |

Endpoint and field evidence:
[live service index](https://api.nuget.org/v3/index.json),
[live catalog index](https://api.nuget.org/v3/catalog0/index.json),
[example catalog page](https://api.nuget.org/v3/catalog0/page8600.json),
[NuGet catalog contract](https://learn.microsoft.com/nuget/api/catalog-resource),
[BaGet resource selection](https://github.com/loic-sharma/BaGet/blob/v0.3.0-preview4/src/BaGet.Protocol/Extensions/ServiceIndexModelExtensions.cs#L22-L68),
[BaGet catalog HTTP reads](https://github.com/loic-sharma/BaGet/blob/v0.3.0-preview4/src/BaGet.Protocol/Catalog/RawCatalogClient.cs#L20-L30),
[BaGet registration HTTP reads](https://github.com/loic-sharma/BaGet/blob/v0.3.0-preview4/src/BaGet.Protocol/PackageMetadata/RawPackageMetadataClient.cs#L28-L52),
[PackageMetadataCursor.cs:14-52](../src/nuget-mirror/PackageMetadataCursor.cs#L14-L52).

The code uses the unversioned registration cursor as the upper bound for processing
changes whose metadata is fetched from the preferred, versioned registration
resource. Whether the cursor accurately tracks that separate resource's freshness
is unverified; the code does not compare the two.

The read path is:

```mermaid
flowchart TD
    ServiceIndex["Service index: resources"] -->|Catalog resource URL| CatalogIndex["Catalog index: page summaries"]
    CatalogIndex -->|Selected page URLs| Pages["GET catalog pages"]
    Pages --> Summaries["Read items: leaf summaries"]
    Summaries --> Filter["Filter leaf commit timestamp"]
    LocalCursor["Local cursor"] -->|Minimum| Filter
    RegistrationCursor["Registration cursor"] -->|Maximum| Filter
    Filter --> Channel["Emit leaf summaries"]
    Channel --> IDs["Deduplicate package IDs"]
    ServiceIndex -->|Registration resource URL| Registration["GET package registration index"]
    IDs --> Registration
    Registration --> Files["Write current metadata JSON"]
    Summaries -. URL present but not fetched .-> Leaf["Individual catalog leaf document"]
```

BaGet deserializes an index item's `@id` into `CatalogPageItem.CatalogPageUrl`.
For a page item, it maps `@id` to `CatalogLeafItem.CatalogLeafUrl`,
`commitTimeStamp` to `CommitTimestamp`, `nuget:id` to `PackageId`, and
`nuget:version` to `PackageVersion` using JSON property attributes.
([BaGet page-summary model](https://github.com/loic-sharma/BaGet/blob/v0.3.0-preview4/src/BaGet.Protocol/Models/CatalogPageItem.cs#L14-L32),
[BaGet leaf-summary model](https://github.com/loic-sharma/BaGet/blob/v0.3.0-preview4/src/BaGet.Protocol/Models/CatalogLeafItem.cs#L14-L45))

In code, `CreateCatalogClient` and `GetIndexAsync` run at the beginning of
`ProduceAsync`. Selected pages are fetched by concurrent workers. Each worker walks
`page.Items`, keeps only `minCursor < CommitTimestamp <= maxCursor`, and writes those
`CatalogLeafItem` summaries to the bounded channel. The mapper uses only
`leaf.PackageId`; it does not branch on leaf type or fetch the leaf's `@id`. The
metadata worker subsequently fetches the package's registration index and any
linked registration pages. No catalog-leaf GET or package-binary download is part
of this flow.
([CatalogLeafItemProducer.cs:36-46](../src/nuget-mirror/CatalogLeafItemProducer.cs#L36-L46),
[CatalogLeafItemProducer.cs:74-88](../src/nuget-mirror/CatalogLeafItemProducer.cs#L74-L88),
[MirrorService.cs:106-127](../src/nuget-mirror/MirrorService.cs#L106-L127),
[PackageMetadataWorker.cs:185-216](../src/nuget-mirror/PackageMetadataWorker.cs#L185-L216))

## Component responsibilities

| Component | Responsibility | Evidence |
|---|---|---|
| `Program` | Defines the CLI argument, host, HTTP client, fixed service index, cursor path, and dependency-injection registrations. | [Program.cs:22-103](../src/nuget-mirror/Program.cs#L22-L103) |
| `MirrorService` | Owns the polling loop, bounded channels, concurrent pipeline, batch completion, cursor persistence, and sleep interval. | [MirrorService.cs:40-127](../src/nuget-mirror/MirrorService.cs#L40-L127) |
| `PackageMetadataCursor` | Discovers and caches the upstream registration cursor URL, then reads its timestamp. | [PackageMetadataCursor.cs:34-62](../src/nuget-mirror/PackageMetadataCursor.cs#L34-L62) |
| `CatalogLeafItemProducer` | Selects catalog pages within cursor bounds, fetches pages concurrently, filters leaves, and completes the leaf channel. | [CatalogLeafItemProducer.cs:30-109](../src/nuget-mirror/CatalogLeafItemProducer.cs#L30-L109) |
| Leaf-to-ID mapper | Deduplicates package IDs case-insensitively within the batch and writes distinct IDs to the worker channel. | [MirrorService.cs:106-127](../src/nuget-mirror/MirrorService.cs#L106-L127) |
| `PackageMetadataWorker` | Validates IDs, fetches and inlines registration metadata, serializes output files, and retries package processing. | [PackageMetadataWorker.cs:40-216](../src/nuget-mirror/PackageMetadataWorker.cs#L40-L216) |

## Entry point, hosting, and dependencies

The root command declares a positional `DirectoryInfo` argument named `path`. The
handler registers an assignment from `path.FullName` to `MirrorOptions.IndexPath`;
`ConfigureService` also binds the `NuGetMirror` configuration section. Effective
options precedence between those registrations is generic-host behavior and was not
verified from this repository.
([Program.cs:24-54](../src/nuget-mirror/Program.cs#L24-L54),
[Program.cs:65-67](../src/nuget-mirror/Program.cs#L65-L67))
Exact parser arity, validation text, and exit codes are System.CommandLine behavior
and are not defined in this repository.

Before starting the host, the process sets thread-pool minimums to 32 worker threads
and 4 completion-port threads, sets `ServicePointManager.DefaultConnectionLimit` to
32, and sets `MaxServicePointIdleTime` to 10,000 milliseconds. The effect of these
settings on the .NET 5 HTTP handler/runtime is not verified here. The host uses its
default configuration and logging behavior, then adds repository-specific services.
([Program.cs:35-58](../src/nuget-mirror/Program.cs#L35-L58))
`OperationCanceledException` is suppressed at the CLI boundary.
([Program.cs:54-61](../src/nuget-mirror/Program.cs#L54-L61))

The `NuGet` HTTP client enables gzip and deflate decompression. `NuGetClientFactory`
uses the fixed service index `https://api.nuget.org/v3/index.json`.
([Program.cs:69-87](../src/nuget-mirror/Program.cs#L69-L87))

## Configuration and operator contract

The host binds the `NuGetMirror` configuration section to `MirrorOptions`.
([Program.cs:65-67](../src/nuget-mirror/Program.cs#L65-L67))

| Setting | Repository file value / class default | Effect |
|---|---:|---|
| `IndexPath` | Assigned from CLI `path`; also participates in `NuGetMirror` binding | Root for `cursor.json` and the `metadata` directory. Effective precedence is unverified. |
| `DefaultMinCursor` | `DateTimeOffset.MinValue` | Used when `ICursor.GetAsync` returns `null`; BaGet's absent/corrupt-file semantics are unverified. |
| `SleepDurationSeconds` | `10` in `appsettings.json`; class default `30` | Delay after every completed poll cycle, including no-work cycles. Whether the file is loaded depends on the host content root and is unverified. |
| `MaxPages` | Not configured; class default `null` | When set, truncates the selected catalog-page list. |
| `ProducerWorkers` | `8` in `appsettings.json`; class default `32` | Maximum concurrent catalog-page workers, capped by selected page count. No positive-value validation is implemented. |
| `ConsumerWorkers` | `32` in `appsettings.json` and class default | Number of package-metadata consumers. No positive-value validation is implemented. |

Sources:
[MirrorOptions.cs:5-16](../src/nuget-mirror/MirrorOptions.cs#L5-L16),
[appsettings.json:1-17](../src/nuget-mirror/appsettings.json#L1-L17),
[nuget-mirror.csproj:21-24](../src/nuget-mirror/nuget-mirror.csproj#L21-L24),
[Program.cs:42-67](../src/nuget-mirror/Program.cs#L42-L67).

`appsettings.json` is copied to the output, while `Host.CreateDefaultBuilder(args)`
loads configuration through its host defaults. Whether that file is found for a
particular tool invocation depends on the content root; this runtime behavior was
not verified.
Operator-visible filesystem outputs are:

- `<IndexPath>\cursor.json`, implemented by the external BaGet `FileCursor`
  registration.
  ([Program.cs:89-97](../src/nuget-mirror/Program.cs#L89-L97))
- `<IndexPath>\metadata\<lowercase-package-id>.json`, written by metadata workers.
  ([PackageMetadataWorker.cs:44-58](../src/nuget-mirror/PackageMetadataWorker.cs#L44-L58),
  [PackageMetadataWorker.cs:88-132](../src/nuget-mirror/PackageMetadataWorker.cs#L88-L132))

The process requires outbound HTTPS access to nuget.org and permission to create and
overwrite files below `IndexPath`. The repository implements no application-level
authentication or authorization layer.

## Runtime architecture

For a concise operational trace, see
[Catalog-to-metadata runtime workflow](WORKFLOW.md#one-poll-cycle).

### Poll lifecycle and cursor states

At startup, the service reads the local cursor and falls back to
`DefaultMinCursor` when `ICursor.GetAsync` returns `null`. Whether a missing or
corrupt cursor file produces `null` is external BaGet behavior and is unverified.
([MirrorService.cs:40-43](../src/nuget-mirror/MirrorService.cs#L40-L43))
Each cycle obtains the upstream registration cursor as its maximum.
([MirrorService.cs:58-65](../src/nuget-mirror/MirrorService.cs#L58-L65))
Equal cursors produce a no-work result; otherwise the service starts the full
pipeline.

The local cursor advances only after the producer, mapper, and metadata workers all
finish normally. The persisted value is the cursor returned by the producer.
([MirrorService.cs:82-103](../src/nuget-mirror/MirrorService.cs#L82-L103))
This is the pipeline's commit boundary.

### Channels, concurrency, and backpressure

The leaf channel has capacity `1024`, multiple writers, one reader, and
`BoundedChannelFullMode.Wait`. The package-ID channel has capacity `128`, one writer,
multiple readers, and the same full mode.
([MirrorService.cs:67-80](../src/nuget-mirror/MirrorService.cs#L67-L80))

The catalog producer, leaf mapper, and metadata workers run concurrently.
([MirrorService.cs:82-91](../src/nuget-mirror/MirrorService.cs#L82-L91))
Within a cycle, the mapper deduplicates IDs with `StringComparer.OrdinalIgnoreCase`;
deduplication state is not retained across cycles.
([MirrorService.cs:106-124](../src/nuget-mirror/MirrorService.cs#L106-L124))

### Catalog bounds and ordering

The producer asks BaGet for pages within the current cursor bounds and optionally
applies `MaxPages`.
([CatalogLeafItemProducer.cs:30-46](../src/nuget-mirror/CatalogLeafItemProducer.cs#L30-L46))
It emits only leaves satisfying:

```text
minCursor < leaf.CommitTimestamp <= maxCursor
```

([CatalogLeafItemProducer.cs:77-88](../src/nuget-mirror/CatalogLeafItemProducer.cs#L77-L88))

On normal completion, the producer returns `pages.Last().CommitTimestamp`.
([CatalogLeafItemProducer.cs:103-109](../src/nuget-mirror/CatalogLeafItemProducer.cs#L103-L109))
BaGet `0.3.0-preview4` selects candidates with page timestamp strictly greater than
`minCursor`, sorts them by commit timestamp, and yields pages through the first
whose timestamp is strictly greater than `maxCursor`, when such a page exists.
([BaGet page selection](https://github.com/loic-sharma/BaGet/blob/v0.3.0-preview4/src/BaGet.Protocol/Extensions/CatalogModelExtensions.cs#L71-L97))

The returned cursor is not capped to `maxCursor`. If the crossing page remains
after `MaxPages` truncation, its timestamp is saved and becomes the next minimum,
although the producer excluded its leaves above the requested maximum. Once the
cursor is committed, excluded leaves with timestamps in `(maxCursor, saved cursor]`
are skipped by subsequent forward polls. Metadata for their package IDs may remain
stale or missing until a later processed leaf for the same package ID triggers a
refresh or a replay from an earlier cursor successfully processes that ID. Restarting
alone reloads the committed cursor; it does not rewind it. This is a mismatch
between the leaf filtering and cursor advancement, not an unverified ordering guarantee.

Only equality bypasses the pipeline; `minCursor > maxCursor` does not. In that state,
if any catalog page is newer than the minimum and `MaxPages` permits it, BaGet
selects the first such page and stops because it already exceeds the maximum.
No leaf can satisfy `(minCursor, maxCursor]`, but the producer still returns that
page's timestamp and the service can commit it. This can recur as the catalog gains
newer pages or the open page receives a newer timestamp, advancing the local cursor
without processing leaves while the registration cursor remains behind.
([MirrorService.cs:58-65](../src/nuget-mirror/MirrorService.cs#L58-L65),
[CatalogLeafItemProducer.cs:77-109](../src/nuget-mirror/CatalogLeafItemProducer.cs#L77-L109),
[BaGet page selection](https://github.com/loic-sharma/BaGet/blob/v0.3.0-preview4/src/BaGet.Protocol/Extensions/CatalogModelExtensions.cs#L71-L97))

If no pages remain after selection, or `MaxPages` truncates the list to zero pages,
the producer completes the leaf channel and returns `minCursor`. The cycle therefore
does not progress. `MaxPages` values of zero or less produce an empty selection.
([CatalogLeafItemProducer.cs:40-53](../src/nuget-mirror/CatalogLeafItemProducer.cs#L40-L53))

## Component design

### Upstream cursor discovery

`PackageMetadataCursor` lazily discovers the NuGet service index's
`RegistrationsBaseUrl`, appends `cursor.json`, and caches that URL for later polls.
It reads a JSON object containing `value`, parses it with culture-sensitive
`DateTime.Parse`, then marks the result as UTC using `DateTime.SpecifyKind`; the code
does not convert the parsed clock value to UTC. If the value includes `Z` or an
offset, `DateTime.Parse` normally converts it to the host's local time; `SpecifyKind`
then labels those clock fields as UTC without converting them. The resulting cursor
can therefore depend on the host time zone. The accepted upstream value format is
not verified here.
([PackageMetadataCursor.cs:34-62](../src/nuget-mirror/PackageMetadataCursor.cs#L34-L62))

### Catalog page production

Selected pages are placed in a `ConcurrentBag`. The number of producer tasks is the
smaller of `ProducerWorkers` and selected page count.
([CatalogLeafItemProducer.cs:48-66](../src/nuget-mirror/CatalogLeafItemProducer.cs#L48-L66))
Each task repeatedly takes a page, fetches it, filters its leaves, and writes them
through the bounded channel.
([CatalogLeafItemProducer.cs:67-99](../src/nuget-mirror/CatalogLeafItemProducer.cs#L67-L99))
The leaf channel is completed only on the normal completion paths.
([CatalogLeafItemProducer.cs:48-52](../src/nuget-mirror/CatalogLeafItemProducer.cs#L48-L52),
[CatalogLeafItemProducer.cs:103-109](../src/nuget-mirror/CatalogLeafItemProducer.cs#L103-L109))

### Leaf-to-package-ID mapping

The mapper consumes one leaf at a time, skips IDs already seen in the cycle, and
writes each distinct original ID to the package-ID channel. It completes that channel
after the leaf channel finishes.
([MirrorService.cs:106-127](../src/nuget-mirror/MirrorService.cs#L106-L127))

### Package-ID validation and path containment

Validation happens before registration metadata is requested:

- IDs must be nonempty and no longer than `100` UTF-16 code units.
- IDs must not contain control characters below U+0020 or `"<>|:*?\/`.
- The lowercased filename plus `.json` must not exceed `255` UTF-8 bytes.
- The normalized full output path must begin with the normalized metadata directory
  and a directory separator, using the platform-specific comparison.

([PackageMetadataWorker.cs:19-22](../src/nuget-mirror/PackageMetadataWorker.cs#L19-L22),
[PackageMetadataWorker.cs:44-49](../src/nuget-mirror/PackageMetadataWorker.cs#L44-L49),
[PackageMetadataWorker.cs:66-115](../src/nuget-mirror/PackageMetadataWorker.cs#L66-L115),
[PackageMetadataWorker.cs:150-183](../src/nuget-mirror/PackageMetadataWorker.cs#L150-L183))

The `Path.GetFullPath` and prefix check is lexical: it does not resolve or reject
symbolic links or junctions, including an existing linked output file. It does not
establish that filesystem targets stay within the metadata directory.

Rejected IDs are logged with a reason. The logged ID is truncated to `100` UTF-16
code units and JSON-escaped before interpolation.
([PackageMetadataWorker.cs:163-183](../src/nuget-mirror/PackageMetadataWorker.cs#L163-L183))

### Metadata retrieval and page inlining

The worker returns the registration index unchanged when it is absent or every page
already contains inline items.
([PackageMetadataWorker.cs:185-195](../src/nuget-mirror/PackageMetadataWorker.cs#L185-L195))
Otherwise it fetches pages whose `ItemsOrNull` is null and builds a new registration
response.
([PackageMetadataWorker.cs:197-216](../src/nuget-mirror/PackageMetadataWorker.cs#L197-L216))
As noted in [Current-state cautions](#current-state-cautions), this branch does not
copy already-inline pages into the reconstructed response.

### Persistence

Each accepted package ID maps to one lowercase `.json` file. `FileMode.Create`
creates a new file or truncates an existing one, after which Newtonsoft JSON
serializes the registration response.
([PackageMetadataWorker.cs:88-132](../src/nuget-mirror/PackageMetadataWorker.cs#L88-L132))
An absent registration index is serialized as JSON `null`. The worker marks the
item done before disposing the stream and writer; if disposal throws, it logs an
error labelled "Retrying" and waits five seconds, then exits the retry loop because
the done flag is already set. The file may be partial, and the worker task can still
complete normally so the cursor may advance.
([PackageMetadataWorker.cs:117-139](../src/nuget-mirror/PackageMetadataWorker.cs#L117-L139))

## Failure, retry, cancellation, and recovery semantics

| Operation | Current behavior | Cursor consequence | Evidence |
|---|---|---|---|
| Local or upstream cursor read | No repository-local retry. | An uncaught exception ends the `MirrorService` polling task; no further poll cycles run in that execution. Host/process behavior after the task faults is unverified. | [MirrorService.cs:40-51](../src/nuget-mirror/MirrorService.cs#L40-L51), [MirrorService.cs:58-65](../src/nuget-mirror/MirrorService.cs#L58-L65) |
| Catalog index read | No repository-local retry. If `GetIndexAsync` throws before producer channel completion, the producer faults without logging the failure. | Mapper and workers wait in token-aware channel reads, and `Task.WhenAll` cannot finish until cancellation releases those waits. The cursor is not committed; after cancellation, the poll task ends faulted. | [CatalogLeafItemProducer.cs:38-52](../src/nuget-mirror/CatalogLeafItemProducer.cs#L38-L52), [MirrorService.cs:87-95](../src/nuget-mirror/MirrorService.cs#L87-L95), [MirrorService.cs:110-123](../src/nuget-mirror/MirrorService.cs#L110-L123), [PackageMetadataWorker.cs:58-66](../src/nuget-mirror/PackageMetadataWorker.cs#L58-L66) |
| Worker setup: metadata-directory creation or negative `ConsumerWorkers` | No repository-local retry. The worker can fault before draining the package-ID channel. | If at most `128` IDs are produced, the other stages can finish and the poll task faults. If the channel fills, the mapper can remain blocked on its tokenless write, including after cancellation. The cursor is not committed. | [PackageMetadataWorker.cs:40-61](../src/nuget-mirror/PackageMetadataWorker.cs#L40-L61), [MirrorService.cs:67-95](../src/nuget-mirror/MirrorService.cs#L67-L95), [MirrorService.cs:120-123](../src/nuget-mirror/MirrorService.cs#L120-L123) |
| Negative `ProducerWorkers` with selected pages | Producer worker creation faults before emitting leaves or completing the leaf channel. | Mapper and consumers wait in token-aware channel reads until cancellation releases them; the poll task then ends faulted. The cursor is not committed. | [CatalogLeafItemProducer.cs:55-64](../src/nuget-mirror/CatalogLeafItemProducer.cs#L55-L64), [CatalogLeafItemProducer.cs:101-109](../src/nuget-mirror/CatalogLeafItemProducer.cs#L101-L109), [MirrorService.cs:87-95](../src/nuget-mirror/MirrorService.cs#L87-L95), [MirrorService.cs:110-118](../src/nuget-mirror/MirrorService.cs#L110-L118), [PackageMetadataWorker.cs:58-66](../src/nuget-mirror/PackageMetadataWorker.cs#L58-L66) |
| Catalog page fetch/process | Retries every five seconds until success or cancellation. | Batch and cursor commit remain blocked. | [CatalogLeafItemProducer.cs:67-99](../src/nuget-mirror/CatalogLeafItemProducer.cs#L67-L99) |
| Invalid package ID | Logs a warning and skips the ID. | Does not block successful batch completion. | [PackageMetadataWorker.cs:66-115](../src/nuget-mirror/PackageMetadataWorker.cs#L66-L115) |
| Metadata fetch, page fetch, file open, or serialization before `done = true` | Retries the package every five seconds until success or cancellation. | Batch and cursor commit remain blocked while retrying. | [PackageMetadataWorker.cs:117-139](../src/nuget-mirror/PackageMetadataWorker.cs#L117-L139) |
| Writer or stream disposal after `done = true` | Catch logs "Retrying" and delays five seconds, but the retry loop then exits. | A partial file may remain and the worker can complete, allowing cursor advancement. | [PackageMetadataWorker.cs:117-139](../src/nuget-mirror/PackageMetadataWorker.cs#L117-L139) |
| Cursor write or other uncaught poll-loop failure | No repository-local retry or outer loop catch. | The `MirrorService` polling task ends; no later cycles run in that execution. Host/process response is unverified. Cursor persistence outcome depends on external `FileCursor` behavior. | [MirrorService.cs:40-51](../src/nuget-mirror/MirrorService.cs#L40-L51), [MirrorService.cs:91-103](../src/nuget-mirror/MirrorService.cs#L91-L103) |

Cancellation reaches most network calls, channel reads, producer channel writes,
retry delays, and the poll sleep.
([MirrorService.cs:40-50](../src/nuget-mirror/MirrorService.cs#L40-L50),
[CatalogLeafItemProducer.cs:77-97](../src/nuget-mirror/CatalogLeafItemProducer.cs#L77-L97),
[PackageMetadataWorker.cs:66-137](../src/nuget-mirror/PackageMetadataWorker.cs#L66-L137))
The mapper fallback write is the documented exception.

Because channels are completed only on normal producer and mapper paths, a stage
fault can strand another stage waiting on an uncompleted channel. `Task.WhenAll`
does not necessarily reach a completed fault state. Cancellation can release
token-aware waits, but it cannot release the mapper's fallback package-ID write
because that call omits the token.
([CatalogLeafItemProducer.cs:38-52](../src/nuget-mirror/CatalogLeafItemProducer.cs#L38-L52),
[MirrorService.cs:87-95](../src/nuget-mirror/MirrorService.cs#L87-L95),
[MirrorService.cs:110-127](../src/nuget-mirror/MirrorService.cs#L110-L127))

There is no transaction spanning metadata files and the cursor. Partial metadata
output can survive a failed or cancelled cycle. Whether a restart repeats work
depends on the cursor value actually persisted by the external `FileCursor`.

An exception not caught within the retry loops can end the `MirrorService` execution
task, so its polling loop performs no further cycles in that execution. Exceptions
from local/upstream cursor reads, cursor persistence, and the poll delay are not
caught by an outer loop handler. A catalog-index read failure follows the distinct
silent-stall path described in the failure table: the poll task remains in
`Task.WhenAll` until cancellation releases the channel readers, then ends faulted.
The host's handling of a faulted hosted service, and whether the process exits or
remains running, are unverified external behavior.

## Operations and observability

The code emits structured informational logs for indexing start/end, cursor ranges,
page counts, elapsed minutes, sleep periods, and no-work cycles. Debug logs identify
individual pages and packages. Warnings identify skipped package IDs and reasons.
Errors report retrying pages or packages.
([MirrorService.cs:45-103](../src/nuget-mirror/MirrorService.cs#L45-L103),
[CatalogLeafItemProducer.cs:30-105](../src/nuget-mirror/CatalogLeafItemProducer.cs#L30-L105),
[PackageMetadataWorker.cs:52-145](../src/nuget-mirror/PackageMetadataWorker.cs#L52-L145))

The repository defines no health endpoint, metrics, alerts, retry limit, dead-letter
store, or operator remediation workflow. This document does not infer ownership or
service-level objectives.

## Compatibility and preserved contracts

The following current contracts are externally visible or operationally significant:

- Tool command name: `nuget-mirror`.
- Positional directory argument: `path`.
- Configuration section and property names under `NuGetMirror`.
- Fixed nuget.org service index.
- Local `cursor.json` and `metadata` directory layout.
- Lowercase invariant package filenames with `.json`.
- BaGet registration-model JSON serialization.

Sources:
[nuget-mirror.csproj:3-9](../src/nuget-mirror/nuget-mirror.csproj#L3-L9),
[Program.cs:22-103](../src/nuget-mirror/Program.cs#L22-L103),
[PackageMetadataWorker.cs:88-132](../src/nuget-mirror/PackageMetadataWorker.cs#L88-L132).

## Evidence, limitations, and source reading order

This document describes the clean inspected baseline identified in the document
control table. Repository source was inspected; the application was not executed to
author these documents.

External behavior not verified from source includes:

- BaGet `FileCursor` format, write atomicity, and error handling.
- Whether the unversioned registration cursor tracks the freshness of the distinct
  versioned registration resource used for metadata.
- NuGet registration model serialization details beyond repository usage.
- System.CommandLine parser behavior and generic-host configuration precedence.
- How the generic host handles a faulted hosted service and its stop/shutdown behavior.
- Which content root is used to locate the copied `appsettings.json`.
- Whether thread-pool and `ServicePointManager` tuning affects the .NET 5 HTTP handler/runtime.
- The expected format and timezone semantics of the nuget.org cursor `value`.

The README's statement that a full mirror completes in under 25 minutes is an
unverified author report, not a performance guarantee.
([readme.md:1-3](../readme.md#L1-L3))

Recommended source reading order:

1. [Program.cs:22-103](../src/nuget-mirror/Program.cs#L22-L103) — CLI, host, DI, and external endpoint.
2. [MirrorService.cs:40-127](../src/nuget-mirror/MirrorService.cs#L40-L127) — polling, channels, and cursor commit.
3. [PackageMetadataCursor.cs:34-62](../src/nuget-mirror/PackageMetadataCursor.cs#L34-L62) — upstream cursor.
4. [CatalogLeafItemProducer.cs:30-109](../src/nuget-mirror/CatalogLeafItemProducer.cs#L30-L109) — page and leaf production.
5. [PackageMetadataWorker.cs:40-216](../src/nuget-mirror/PackageMetadataWorker.cs#L40-L216) — validation, metadata, and persistence.
6. [MirrorOptions.cs:5-16](../src/nuget-mirror/MirrorOptions.cs#L5-L16) and [appsettings.json:1-17](../src/nuget-mirror/appsettings.json#L1-L17) — runtime controls.
7. [nuget-mirror.csproj:3-24](../src/nuget-mirror/nuget-mirror.csproj#L3-L24) — target framework and dependencies.

Documentation checks for this revision are source-citation review, terminology and
value parity between both files, relative-link inspection, and Mermaid syntax review.
No repository build or runtime test is required for this documentation-only change.

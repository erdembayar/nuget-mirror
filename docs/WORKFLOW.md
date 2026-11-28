# Catalog-to-metadata runtime workflow

| Field | Value |
|---|---|
| Document set | NuGet Mirror architecture documentation |
| Status | Ready for review |
| Revision | 6 |
| Revision date | 2026-11-27 |
| Inspected source baseline | `2d7bb4546c0b1b5cfafcbdf1cf1792d8a3a2408a` |

Canonical detail: [NuGet Mirror system design](DESIGN.md)

## Purpose

This page is the concise operational trace for one NuGet Mirror poll cycle. The
canonical contracts, evidence, and limitations are in
[DESIGN.md](DESIGN.md); this summary introduces no separate runtime behavior.

## Operator inputs and outputs

The `nuget-mirror` tool receives a directory argument named `path`. The handler
registers its full path as `IndexPath`, while the host also binds the `NuGetMirror`
configuration section; effective options precedence is unverified. The resolved
`IndexPath` contains `<IndexPath>\cursor.json` and
`<IndexPath>\metadata\<lowercase-package-id>.json`.
([Program.cs:24-54](../src/nuget-mirror/Program.cs#L24-L54),
[Program.cs:65-67](../src/nuget-mirror/Program.cs#L65-L67),
[Program.cs:89-97](../src/nuget-mirror/Program.cs#L89-L97),
[PackageMetadataWorker.cs:88-132](../src/nuget-mirror/PackageMetadataWorker.cs#L88-L132))

The process reads catalog, cursor, and registration resources from nuget.org through
the fixed service index `https://api.nuget.org/v3/index.json`.
([Program.cs:69-87](../src/nuget-mirror/Program.cs#L69-L87))
See [Configuration and operator contract](DESIGN.md#configuration-and-operator-contract)
for repository configuration values and class defaults. Whether the copied
`appsettings.json` is loaded depends on the host content root and is unverified.

## Where catalog leaves come from

The service index is a directory of APIs, not the catalog itself. BaGet discovers
`Catalog/3.0.0` in its `resources[]`, currently
`https://api.nuget.org/v3/catalog0/index.json`. The producer calls `GetIndexAsync`,
selects pages from the catalog index's `items[]`, then calls
`GetPageAsync(pageItem.CatalogPageUrl)` for each selected page.
([Program.cs:79-87](../src/nuget-mirror/Program.cs#L79-L87),
[CatalogLeafItemProducer.cs:36-46](../src/nuget-mirror/CatalogLeafItemProducer.cs#L36-L46),
[CatalogLeafItemProducer.cs:74-88](../src/nuget-mirror/CatalogLeafItemProducer.cs#L74-L88),
[live service index](https://api.nuget.org/v3/index.json))

| Step | Concrete URL or field |
|---|---|
| Discover the catalog | `GET https://api.nuget.org/v3/index.json` → `resources[]` entry with `@type: Catalog/3.0.0`. |
| Read page summaries | `GET https://api.nuget.org/v3/catalog0/index.json` → `items[].@id`. |
| Read leaf summaries | Follow a page URL, for example `https://api.nuget.org/v3/catalog0/page8600.json` → its `items[]`. |
| Locate the individual leaf document | A leaf summary's `@id`, for example `https://api.nuget.org/v3/catalog0/data/2019.07.11.01.00.43/amazon.cdk.aws.kinesisfirehose.0.12.0.json`. **The mirror does not fetch this URL.** |
| Fetch current metadata instead | Deduplicate the summaries' `nuget:id`, then fetch `https://api.nuget.org/v3/registration5-gz-semver2/<lowercase-id>/index.json` through BaGet and follow linked registration pages. |

The concrete page/leaf examples were checked on 2026-11-27; runtime URLs come from
the responses. The producer reads the summaries' `commitTimeStamp` for filtering,
and the mapper uses `nuget:id` (`CatalogLeafItem.PackageId`), not the version or
leaf document body. The upstream maximum comes from a separate cursor request:
`https://api.nuget.org/v3/registration5-semver1/cursor.json`, selected through the
unversioned registration resource rather than BaGet's preferred metadata resource.
Whether that cursor tracks the freshness of the separate metadata resource is
unverified; the code does not compare them.
See the canonical [API discovery and leaf-location trace](DESIGN.md#nuget-api-discovery-and-catalog-leaf-locations)
for resource-selection source, JSON fields, and the complete read path.
([MirrorService.cs:106-127](../src/nuget-mirror/MirrorService.cs#L106-L127),
[PackageMetadataCursor.cs:14-52](../src/nuget-mirror/PackageMetadataCursor.cs#L14-L52),
[PackageMetadataWorker.cs:185-216](../src/nuget-mirror/PackageMetadataWorker.cs#L185-L216))

## One poll cycle

```mermaid
flowchart TD
    Start[Read local minimum cursor once at startup] -->|Uncaught failure| PollEnds["MirrorService poll task ends; host response unverified"]
    Start --> Max[Read upstream maximum cursor]
    Max -->|Uncaught failure| PollEnds
    Max --> Equal{Minimum equals maximum?}
    Equal -- Yes --> NoWork[Log no pending work]
    Equal -- No --> Pipeline[Start producer, mapper, and metadata workers]

    Pipeline --> Producer["Read catalog index and selected pages"]
    Pipeline --> Mapper[Deduplicate package IDs within the cycle]
    Pipeline --> Workers[Metadata consumer tasks]
    Producer -->|Leaves| LeafChannel[Bounded leaf channel]
    LeafChannel --> Mapper
    Mapper -->|Package IDs| IdChannel[Bounded package-ID channel]
    IdChannel --> Workers
    Workers --> Validate["Validate ID and normalized full output path"]
    Validate -->|Invalid| Skip[Warn and skip ID]
    Validate -->|Valid| Fetch[Fetch and inline registration metadata]
    Fetch --> Write[Create or replace lowercase JSON file]

    Pipeline -. Stage faults before channel completion .-> Blocked["Stages may remain blocked; tokenless mapper writes can outlive cancellation"]
    Blocked -->|If waits end| PollEnds
    Producer -->|Completes| AllDone[Await normal completion of producer, mapper, and consumers]
    Mapper -->|Completes| AllDone
    Workers -->|Drained| AllDone
    Skip -->|After remaining IDs are drained| AllDone
    Write -->|After remaining IDs are drained| AllDone
    AllDone --> Commit[Persist cursor and keep it as next in-memory minimum]
    Commit --> Sleep[Sleep for configured interval]
    Commit -. Uncaught failure .-> PollEnds
    NoWork --> Sleep
    Sleep -->|Next cycle, in-memory minimum| Max
```

1. At startup only, the service reads the local cursor, using `DefaultMinCursor`
   when `ICursor.GetAsync` returns `null`. Later cycles use the in-memory cursor
   returned by the prior cycle; edits to the cursor file while running are not
   reloaded. BaGet's missing/corrupt-file behavior is unverified.
   ([MirrorService.cs:40-43](../src/nuget-mirror/MirrorService.cs#L40-L43))
2. It reads the upstream registration cursor. Equal cursors bypass the pipeline.
   Unequal cursors do not guarantee eligible leaves: `minCursor > maxCursor` still
   runs the pipeline, even though no leaf can satisfy its timestamp filter.
   ([MirrorService.cs:58-65](../src/nuget-mirror/MirrorService.cs#L58-L65))
3. Otherwise it starts three concurrent stages: catalog producer, leaf-to-ID mapper,
   and package-metadata consumers.
   ([MirrorService.cs:67-91](../src/nuget-mirror/MirrorService.cs#L67-L91))
4. The producer emits leaves in `(minCursor, maxCursor]` through a bounded
   `1024`-item channel. These are summaries from each fetched catalog page's
   `items[]`, not separately fetched catalog leaf documents.
   ([CatalogLeafItemProducer.cs:30-46](../src/nuget-mirror/CatalogLeafItemProducer.cs#L30-L46),
   [CatalogLeafItemProducer.cs:77-88](../src/nuget-mirror/CatalogLeafItemProducer.cs#L77-L88))
5. The mapper deduplicates IDs case-insensitively for this cycle and feeds a bounded
   `128`-item worker channel.
   ([MirrorService.cs:67-80](../src/nuget-mirror/MirrorService.cs#L67-L80),
   [MirrorService.cs:106-127](../src/nuget-mirror/MirrorService.cs#L106-L127))
6. Workers reject unsafe IDs, fetch registration metadata for accepted IDs, inline
   linked pages, and serialize one lowercase JSON file per package ID.
   ([PackageMetadataWorker.cs:66-132](../src/nuget-mirror/PackageMetadataWorker.cs#L66-L132),
   [PackageMetadataWorker.cs:185-216](../src/nuget-mirror/PackageMetadataWorker.cs#L185-L216))
7. Only normal completion of all three stages permits the producer cursor to be
   persisted. The service then sleeps before the next cycle. An uncaught exception
   outside the inner retry loops ends the `MirrorService` poll task; the host's
   response is unverified.
   ([MirrorService.cs:91-103](../src/nuget-mirror/MirrorService.cs#L91-L103),
   [MirrorService.cs:40-51](../src/nuget-mirror/MirrorService.cs#L40-L51),
   [MirrorService.cs:45-50](../src/nuget-mirror/MirrorService.cs#L45-L50))

## Commit, retry, and cancellation cautions

- Catalog-page failures and metadata failures before `done = true` retry every five
  seconds without a retry limit. If writer/stream disposal fails after `done` is set,
  the worker logs "Retrying" and delays, but then exits the retry loop; a partial
  file may remain while the cursor advances.
- Metadata files are written directly with `FileMode.Create`, so interruption can
  leave partial files.
- Invalid IDs are logged and skipped, so a successful cycle can advance past them.
- If the mapper is blocked on its fallback package-ID channel write, its execution
  task cannot complete because that write has no cancellation token. The effect on
  host or process shutdown depends on unverified generic-host stop behavior.
- A stage can fault before completing its output channel, leaving another stage
  blocked rather than reaching a clean failed-cycle result. Cancellation releases
  token-aware waits but not the mapper's tokenless fallback write.
- If catalog-index retrieval fails before the producer completes its channel, the
  producer faults without a repository log; the mapper and consumers wait in
  token-aware reads until cancellation. The poll task then ends faulted.
- Worker counts are not validated. Zero producers can advance the cursor without
  leaves; zero consumers can advance without metadata for batches that fit in the
  `128`-item package channel, or block when that channel fills. Negative counts fault
  worker setup; negative producer counts with selected pages leave the leaf channel
  incomplete. See the [current-state cautions](DESIGN.md#current-state-cautions)
  and [failure details](DESIGN.md#failure-retry-cancellation-and-recovery-semantics).
- An empty page selection returns the current minimum cursor, so the cycle makes no
  cursor progress. This includes `MaxPages` values of zero or less. For a nonempty
  selection, the saved cursor is the final selected page timestamp, not clamped to
  the upstream maximum. The pinned BaGet version includes the first page beyond
  that maximum, when present; if `MaxPages` does not remove it and the cycle commits,
  excluded leaves in `(maxCursor, saved cursor]` are skipped by subsequent forward
  polls. Their package metadata may remain stale or missing until a later processed
  leaf for the same package ID triggers a refresh or a replay from an earlier cursor
  successfully processes that ID. Restarting alone reloads the committed cursor;
  it does not rewind it. When `minCursor > maxCursor`, a page newer than the minimum
  can be selected and committed with every leaf filtered out. Subsequent cycles can
  repeat this zero-leaf cursor advancement as the catalog gains newer timestamps
  while the registration cursor remains behind.
- Uncaught failures such as cursor read/write errors can end the poll task. After
  channel-producing stages fault, peer stages may remain blocked; cancellation
  cannot release the mapper's tokenless fallback write. Host/process behavior is
  unverified.
- If any registration page is linked rather than inline, the reconstructed response
  contains only fetched linked pages; already-inline pages are omitted.

These behaviors and their source evidence are detailed in
[Failure, retry, cancellation, and recovery semantics](DESIGN.md#failure-retry-cancellation-and-recovery-semantics)
and [Current-state cautions](DESIGN.md#current-state-cautions).

## Evidence boundary

This workflow describes repository-observed behavior at the baseline shown above.
BaGet `FileCursor` internals, whether the unversioned registration cursor tracks
the distinct metadata resource's freshness, registration-model
serialization details, System.CommandLine parser behavior, generic-host fault and
shutdown behavior, and the nuget.org cursor value format were not verified from
their external implementations. The host content root used to find the copied
`appsettings.json` and the runtime effect of thread-pool/`ServicePointManager`
tuning are also unverified. See
[Evidence, limitations, and source reading order](DESIGN.md#evidence-limitations-and-source-reading-order).

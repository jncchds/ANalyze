# ANalyze — design notes

Authoritative description of how ANalyze works. Update it with every architectural or schema change.

## Shape

```
React SPA (static files in ASP.NET wwwroot — single container)
        ↕ REST /api/v1 + SignalR /hubs/jobs
ASP.NET Core 10 minimal APIs
        ↕ EF Core 10 (schema, CRUD) + ADO.NET DbConnection (bulk paths)
SQLite (WAL) in /data/analyze.db   — or —   PostgreSQL (ANalyze__Database__Provider=postgres)
```

| Project | Purpose |
|---|---|
| `ANalyze.Domain` | Entities, enums, rule model + `RuleEngine`, `Builtins` (seeded categories, rules, templates). No dependencies. |
| `ANalyze.Infrastructure` | `AnalyzeDbContext` + migrations (SQLite), `PostgresDbContext` + `PostgresMigrations`, `DbSetup` (provider, connection string, SQLite PRAGMAs, context factory), `SqlDialect` (the SQL that differs per provider), `SqliteImporter` (SQLite → PostgreSQL copy), `SettingsStore`, `SecretProtector`, `RootRegistry` (roots, writability probe, safe paths), `Native` (statx, link, realpath, lchown), `JobBoard`/`JobLock`, `Logging/ActivityLog` (in-memory activity log) + `Format`. |
| `ANalyze.Scanner` | `Walker` (incremental tree mirror), `Detector` (type by extension/magic), `Categorizer` (rules), `DuplicateFinder` + `Hashing`, `ScanService` (pipeline), `ScanQueue`/`ScanWorker`/`ScanScheduler`, `EntryMaintenance`. |
| `ANalyze.Preview` | Thumbnails (SkiaSharp, ffmpeg for video), paged text/hex reads, archive listing (SharpCompress), metadata (MetadataExtractor, TagLib). |
| `ANalyze.Actions` | `PlanBuilder` (manual/template/dedupe plans), `PathTemplate`, `DedupeSelector`, `PlanExecutor` + `PlanQueue`, `TrashService` + janitor. |
| `ANalyze.Ai` | `AiService` (classify, suggest rules), `Prompts` (every prompt and JSON schema), `IAiClientFactory` (OpenAI-compatible via Microsoft.Extensions.AI). |
| `ANalyze.Integrations` | Plugin contract `IIntegration`, `IntegrationHost` (settings with encrypted secrets, sync, auto-sync after scans), `Annotations` writer, `PathMatcher`, `IntegrationPaths` (configured + automatic mappings), shared HTTP clients, and `Items/` — the `ItemIntegration` base class with its shared endpoints. |
| `ANalyze.Integrations.Plex` | Plex plugin: `PlexClient`, `PlexIntegration`, `PlexEndpoints`. |
| `ANalyze.Integrations.Arr` | Sonarr, Radarr, Lidarr (`ArrIntegration` base). |
| `ANalyze.Integrations.Downloads` | qBittorrent, Transmission, SABnzbd (`DownloadIntegration` base). |
| `ANalyze.Integrations.Jellyfin` | Jellyfin and Emby (`MediaServerIntegration` base). |
| `ANalyze.Integrations.Photos` | Immich and PhotoPrism. |
| `ANalyze.Integrations.Backup` | Parent–child link between two ANalyze instances: `BackupExport` (parent API), `ParentClient`, `BackupSync` (comparison), `BackupAnnotations`, `ParentIntegration`, `BackupEndpoints`, and the per-file explanation `FileMap` / `BackupDiff` / `BackupCompare`. |
| `ANalyze.Integrations.Docker` | Docker: `DockerClient` (unix socket or TCP), `DockerState`, `DockerPaths` (`IPathMappingSource`), `MountMath`. |
| `ANalyze.Web` | `Program.cs`, `Endpoints/*`, `JobHub`, auth, SPA in `ClientApp/`. |
| `desktop/` (Node, not .NET) | Electron app that bundles the published server; see "Desktop app". |

## Data model

- **Entries** — one row per file or directory: `RootId`, `ParentId`, `RelPath` (relative to the root, `/`-separated, `""` = root dir), stat data
  (size, allocated size, mtime/atime/ctime, inode, device, link count), detection (`Ext`, `Mime`, `Kind`, `Detected`), category (`CategoryId`,
  `CategorySource` none/rule/ai/manual), rule tags (`|a|b|`), hashes (`QuickHash`, `FullHash`, `HashedAt` = when hashed or last verified, `CorruptAt` = when a re-read found other content with
  unchanged size and mtime; the walker clears all four when a file changes). Directories carry subtree aggregates
  (`TotalSize`, `TotalAlloc`, `FileCount`, `DirCount`); files have `TotalSize = Size`, `FileCount = 1`. `OtherFilesystem` marks a folder
  where another filesystem is mounted that the walk listed but did not enter (cross-filesystem scanning off); `Error` marks folders with
  an unreadable folder at or below them.
  - Subtree queries use the unique index `(RootId, RelPath)` with the range `RelPath >= 'p/' AND RelPath < 'p0'` (`'0'` follows `'/'`).
    Never use `LIKE 'p/%'` for this — it cannot use the index.
- **DirSizeHistory** — `(ScanId, EntryId)` sizes of directories up to `HistoryDepth` after each full scan → growth view and pinned deltas.
  `SizeHistory.Thin` runs after each snapshot, per root: every scan of the last 7 days stays, then the last of each day, after 90 days the last
  of each week; the newest two always stay, and at most 100 scans go per run.
- **Categories**, **Rules** (`Condition` and `Tags` stored as JSON), **ActionTemplates**.
- **ActionPlans** / **ActionItems** — every change to disk. `ActionPlans.UpdatedAt`: when items were last added, changed, included or left out. Items remember what they expect (size, mtime, hash) and where things went (`UndoPath`).
- **AiResults** (cache by content hash or path+size+mtime; unapplied rows = review queue), **AiRuleSuggestions**.
- **Annotations** — integration labels per entry (`Source`, `Kind`, `Label`, `State`, `Url`). Integrations replace their own rows on each sync.
- **PlexItems** — Plex media parts with the matched `EntryId` and `CheckedPath` (the Plex path after the path mappings: where ANalyze looked).
- **IntegrationItems** — files/folders known to every `ItemIntegration` plugin (`Source`, `Kind`, `ExternalId`, `Title`, `GroupKey`/`GroupTitle`,
  `ExternalPath`, `CheckedPath` (after the path mappings), `Size`, `IsDir`, `State`, `Detail`, `AddedAt`/`LastUsedAt`, `PlayCount`, `Url`, matched `EntryId` + `MatchedBy`). A plugin replaces
  its own rows on each sync.
- **BackupFiles** — written by the `parent` integration (the parent is this instance's backup server): one row per local file and folder inside
  the backed-up folders (`State`: files synced/corrupt/missing/unsynced, folders synced/unsynced; `IsDir`, `EntryId`, `LocalRootId`/`LocalRelPath`,
  `Size`, `ParentSize` and `ParentHash` when the parent has the path, `Verified` = equal content hashes, folders' `Children`/`SyncedChildren`).
  Replaced on each sync; file rows are re-checked in between as hashes arrive (`BackupRecheck`). `Settings["backup:parent"]` keeps the last
  `BackupSnapshot` (parent info, targets, mappings used, detected mappings, hash-feed cursors per parent root).
- **ArchiveListings** (key = the archive's `EntryId`; `Size`/`MTime` it was listed at, `Format`, `Streamed`, `Error`, `Files`, `FileBytes`),
  **ArchiveMembers** (`ArchiveId`, normalized `Path`, `Name`, `Size`, `Crc` = CRC32 or null) and **ArchiveExtractions** (`ArchiveId`, `State`
  complete/partial, `RootId` + `BaseRelPath` + `Strip` = archive path `p` is expected at `BaseRelPath/p` with `Strip` removed from its start,
  `FolderId`/`FolderRelPath` = deepest folder holding the matched files, counts `Matched`/`Missing`/`Smaller`/`Differs`, bytes, `Fingerprint`
  of the matched files' ids/sizes/mtimes, CRC check results `VerifiedAt`/`VerifiedOk`/`VerifiedBad`/`Unverified`/`BadPaths`). No foreign keys:
  stale rows are dropped by the archives phase, and readers join `Entries`. `ArchiveListings.TestedAt`/`BadMembers`/`BadMemberPaths`/`TestError`:
  the last time every file *in* the archive was read and compared with its CRC32 (cleared with the listing when the archive changes).
- **BackupOnlyFiles** — written by the parent sync: files the backup has inside a backed-up folder that are not here (at most 100,000).
- **Settings** — key/value JSON: `app` (`AppSettings`), `integration:<id>` (`IntegrationSettings`, secrets encrypted with data protection).

Times are unix seconds in Entries; `DateTimeOffset` columns are stored as binary longs (`DateTimeOffsetToBinaryConverter`, set globally) so
SQLite can sort them (PostgreSQL keeps the same encoding, so raw SQL is the same on both).

## Database providers

`AnalyzeOptions.Database` (`ANalyze__Database__Provider` = `sqlite` (default) | `postgres`, `__ConnectionString`, `__ImportFrom`) →
`DbSetup` (singleton): `Open()` gives a raw `DbConnection` (SQLite with the PRAGMAs, or Npgsql), `CreateOptions()`/`CreateContext()` the EF
context. `IDbContextFactory<AnalyzeDbContext>` (and the scoped `AnalyzeDbContext`) hand out an `AnalyzeDbContext` on SQLite and a
`PostgresDbContext` (a subclass) on PostgreSQL, so every consumer keeps using `AnalyzeDbContext`. PostgreSQL connection strings get
defaults when they leave them out: `Command Timeout=0` (aggregates may take minutes, as on SQLite), `Max Auto Prepare=64` (the walker's
per-row statements), `Application Name=ANalyze`.

- **Two migration sets, one model.** Every schema change needs both:
  `dotnet ef migrations add <Name> --context AnalyzeDbContext --project src/ANalyze.Infrastructure --startup-project src/ANalyze.Infrastructure --output-dir Data/Migrations`
  and `dotnet ef migrations add <Name> --context PostgresDbContext --project src/ANalyze.Infrastructure --startup-project src/ANalyze.Infrastructure --output-dir Data/PostgresMigrations`
  (no server needed). `PostgresDbContext.OnModelCreating` adapts the shared model: lower-case table and column names (unquoted
  identifiers in raw SQL fold to them), collation `"C"` on every text column (byte order like SQLite's BINARY: the `'p/'`…`'p0'` subtree
  ranges depend on it), `nocase` (an ICU collation that orders case-insensitively) for `Entries.Name`, real booleans, and the partial
  index filter in PostgreSQL syntax. A column added with a default only in a migration has no default on PostgreSQL's initial schema:
  raw INSERTs list every NOT NULL column.
- **Raw SQL is written once for both** (rules in `SqlDialect`'s summary): `@name` parameters; `TRUE`/`FALSE` for booleans, never 0/1 or
  arithmetic (`SUM(CASE WHEN … THEN 1 ELSE 0 END)`) — except where a WHERE must match the partial index's filter for SQLite (`c.Bool(false)`);
  `ON CONFLICT` instead of `INSERT OR IGNORE/REPLACE`; `RETURNING` instead of `last_insert_rowid()`; an alias on every subquery in FROM;
  aggregates, not output aliases, in HAVING and in ORDER BY expressions (wrap the query: `SELECT * FROM (…) g ORDER BY title COLLATE NOCASE`);
  unqualified temp tables with `c.IdKey()`, `c.Text()`, `BOOLEAN`, `BIGINT`; `CAST(@p AS TEXT) IS NULL` for a parameter that may be NULL
  with nothing else giving its type; `Convert.ToInt64` (not a cast) for `SUM()` scalars (numeric on PostgreSQL). The per-provider
  fragments: `c.NotIndexed()`, `c.IndexedBy(index)`, `c.Like()` (ILIKE), `c.GroupConcatDistinct(x)`, `c.Instr(a, b)`; `PRAGMA optimize` is
  skipped on PostgreSQL. EF queries that need case-insensitive LIKE lower both sides.
- **One command at a time per connection** on PostgreSQL (no MARS): read a reader to the end (or close it) before running another
  command on the same connection; long reads that write as they go use a second connection (`read`/`write` in the scanner phases).
- PostgreSQL text cannot hold NUL characters: archive member names are stripped of them; the importer strips them too.
- **SQLite → PostgreSQL** (`SqliteImporter`): brings the SQLite file up to date (its migrations), then copies every table of the model with
  binary COPY in one transaction, principals before dependents, values converted to the PostgreSQL column types, and moves each identity
  sequence past the copied ids; `ANALYZE` at the end. It refuses a PostgreSQL database that has entries or scans unless forced (`TRUNCATE …
  RESTART IDENTITY` first). Entry points: `ANalyze__Database__ImportFrom` (in `DatabaseInitializer`, after migrating, while the database has
  never been scanned) and `ANalyze.Web --import-sqlite <path> [--force]` (migrates, imports, exits).
- Tests: `ANALYZE_TEST_POSTGRES=<connection string without database>` runs the whole suite on PostgreSQL, one database per `TestApp`
  (`TestApp.UseSqlite` keeps one on SQLite, e.g. as the importer's source).

## Scan pipeline (`ScanService.RunAsync`)

One scan at a time (`ScanQueue` → `ScanWorker`). `JobLock` is a reader/writer lock over the index:

- **Exclusive** (`AcquireAsync`) — only work that changes the tree itself: a scan's walk (and its folder size history), applying a plan
  (`PlanWorker`; its rescans of the changed folders run inside that hold, `ScanService.RunAsync(lockHeld: true)`) and removing ignored
  folders (`PruneIgnored`). Exclusive requests win: while one runs or waits, no new shared holder starts.
- **Shared** (`AcquireSharedAsync` → `SharedLease`) — everything that only fills in or reads data about existing entries and runs side by
  side: the background processing after a walk (`ScanProcessor`), integration syncs, rule apply, extraction checks, AI (only while storing
  each answer, never while waiting for the model; it skips entries that vanished meanwhile) and the backup hash refresh. `IntegrationHost`
  holds the lease for a whole sync, unless `IIntegration.LocksIndexItself`: then the integration takes it only around the part that touches
  the index (the parent integration downloads the backup server's tree without it, so the download neither waits for a walk nor holds one up).
  Long shared work gives way between batches: `ScanContext.CheckYield` throws `YieldException` when `SharedLease.YieldWanted`, the
  processor releases its lease, waits for the exclusive job and starts over from the first unfinished phase. Shared work never keeps
  anything across a yield, and writes only rows that are still the same (`WHERE Id AND Size AND MTime`).
- Settings saves (`SettingsStore`, `IntegrationHost.SaveAsync`, ignore / enter-filesystem endpoints) apply in memory at once and persist
  through `JobLock.WriteAsync`: written immediately (shared) unless an exclusive job runs or waits, else kept per key (latest wins) and
  written when it is done; the endpoints return `savedLater` (the holder) so the UI can say so.

`ScanService.RunAsync` does step 1 (and step 7's history) under the exclusive lock, marks the `ScanRun` completed, raises `Completed`
(integrations re-sync at once) and hands steps 2–7 to `ScanProcessor.Request` (a `ProcessRequest`: scope, full, skip hashing, changed).
`ScanProcessor` (`ScanProcessorWorker`) runs one pass at a time as job kind `processing`; requests that arrive meanwhile are merged
(`ProcessRequest.Merge`: smallest common scope) and, at the next phase boundary, restart the pass. Every phase works from the state in the
index (`Detected = 0`, `FullHash IS NULL`, `HashedAt` older than…), so stopping at any batch loses nothing. After a pass it adds the hash
count to the scan's row and raises `Processed` (AI auto-classify; integrations with `IIntegration.SyncAfterProcessing`). At startup
without a startup scan it queues a pass over everything (no categorizing) that resumes unfinished detection and hashing.
`IHashListener`s are told the entry ids of every stored hash batch (the backup re-check). `GET /scan/status` says whether a scan walks
and whether processing runs; `/scan/cancel` stops both (`/jobs/{kind}/cancel` stops one, see below).

1. **Walk** (`Walker`): depth-first; per directory it loads existing children by `ParentId`, `lstat`s every name (`Native.LStat` → `statx`),
   inserts new rows, updates changed files (size/mtime/inode/type) and resets their detection and hashes, deletes vanished subtrees,
   and writes directory aggregates on the way back up. New files get `Kind`/`Mime` from the extension at insert (detection refines them).
   Directories with no known size (first scan) get running totals at every commit, from the walker's stack of open folders; rescans keep the
   previous complete size until the folder is done. Symlinks are recorded, never followed; other filesystems below a root are entered
   unless `CrossFilesystems` is off (default on); when off they are listed, flagged `OtherFilesystem` and logged (entries below such a
   folder left from an earlier scan are deleted). Unreadable directories keep their previous contents and are logged. Writes are batched:
   a commit every 5000 writes or 2 seconds, whichever comes first (the transaction also spans the disk I/O, so this bounds how long
   other writers wait and how stale readers' view is — WAL readers never block). A cancelled or failed scan ends with `RollupDirectories` (every folder of the
   scanned roots recomputed from its children, deepest first).
   Subtree scans (`ScanRequest.SubPath`) start at the deepest existing directory, create missing directory entries (`EnsureDirChain`) and
   then recompute the ancestors (`RecomputeAncestors`).
2. **Detect**: `FileTypes.FromExtension`, or magic bytes of the first 4 KB when the extension is unknown. Until a file is detected, the API reports its type
   from the extension (`EntryDto.From`).
3. **Categorize** (`Categorizer`): rules for the files in scope; precedence manual > rule > AI; tags always from rules. After a walk only the files it
   added or changed are evaluated, plus those that crossed the age of a "modified days" rule since the last pass (`RunIncremental`), as long as
   the root's mark says every other file is up to date: `Settings["categorized:<rootId>"]` = rules fingerprint (`RuleEngine.Fingerprint`) + time
   (`CategoryMarks`). The walker replaces the mark with a random `dirty:` one in the transaction of its first change and hands the changed ids over
   in `ProcessRequest.Touched`; without them (cancelled, crashed, folder scan) or with other rules the next full scan evaluates everything, as it
   always does when a rule uses the last access. **Code that changes facts of existing entries (size, times, name, category in bulk) outside the
   walker must call `CategoryMarks.Clear`.**
3b. **Archives** (`ArchiveIndexer`, with `FindExtractedArchives`): drops listings of archives that are gone or changed (with their members and
   extractions), then lists archives in scope without a current listing — `zip`/`zipx`/`rar`/`7z` by extension from their headers (CRC32 per
   file included), and with `ListStreamedArchives` also `tar`/`gz`/`tgz`/`bz2`/`xz`/`zst`… up to `StreamedArchiveMaxGb` by decompressing them
   once (`ReaderFactory`; CRC32 and size computed per file). Later volumes of multi-part rars, folders, links, `__MACOSX/`, `.DS_Store`,
   `Thumbs.db` and `..` paths are skipped; more than 100,000 files is an error.
3c. **Extractions** (`ExtractionMatcher`, all roots; after full scans, or when the walk or the archives phase changed something): per archive up to
   5 anchors (largest files, unique sizes first) are looked up by size + name (the covering size index); each hit gives a `(root, base, strip)`
   candidate (the longest tail of the archive path the found path ends with). Up to 8 candidates by votes are compared member by member through
   the unique `(RootId, RelPath)` index (NFC and NFD name forms both tried); extra files there do not matter. Kept: complete, or ≥ 2 matched
   files, or ≥ 1 MB matched. Rows keep their id and CRC check results for the same place while the fingerprint is unchanged.
4. **Hash all** (`ContentHasher.HashMissingAsync`, only with `AppSettings.HashAllFiles`): full + quick hash for every non-empty file without one
   (hard links read once). Needed for backup verification. Every file may therefore have a `FullHash`: code that looks for duplicates must require
   another file with the same hash and a different identity (`SearchFilter.Duplicates`, `PlanBuilder.CreateDedupeAsync`), never just `FullHash != null`.
5. **Duplicates** (`DuplicateFinder`, all roots): sizes with ≥ 2 distinct identities (`dev:inode`, or the row id where inodes are unavailable)
   → quick hash (XxHash3 of 3×64 KB + size) → full hash (XxHash128) only on quick-hash collisions; files ≤ 192 KB get the full hash directly.
   Hard-link siblings share one hash computation. The candidate sizes go into a temp table (`DupSizes`) once, without the sizes
   whose files all have a full hash (nothing left to do), and only rows whose hashes change are written, so a scan without changes reads and writes no file rows here; the size search reads only the
   covering index `(IsDir, Size, IsSymlink, Inode, Dev)`, and the "not hashed yet" counts here and in step 4 read only the partial index
   `IX_Entries_Unhashed` (`Size` where `IsDir = 0 AND IsSymlink = 0 AND FullHash IS NULL`, named with `INDEXED BY`). Never add a scan-wide
   query that reads `Entries` rows in size order: on a disk-backed database that is one random read per file (tens of minutes for millions).
   Hashing and duplicate phases are reported before their first query.
6. **Verify** (full scans with `VerifyAfterDays > 0`, `ContentHasher.VerifyAsync`): re-reads files with `HashedAt` older than that, oldest first, up to
   `VerifyMaxGb`; a different hash with unchanged size and mtime sets `CorruptAt` (insight "Possibly corrupted files", search `corrupt=true`;
   `DELETE /files/{id}/corrupt` accepts the new content). Files whose size/mtime differ from the index are skipped (the next walk resets them).
7. **History** snapshot (full scans, during the walk's exclusive hold); `PRAGMA optimize` at the end of processing.

Hash batches (`ContentHasher`, `DuplicateFinder`) are also stored once they hold 2 GB / 8 GB of files, so big files' hashes are saved as
they come. Phase names (`walking`, `detecting`, `categorizing`, `archives`, `extractions`, `hashing`, `duplicates`, `verifying`, `finishing`, and the
light jobs' `checking` and `pruning`) are explained in the UI by
`ClientApp/src/lib/phases.ts` — keep it in sync when adding a phase.

Light jobs share the scan queue (one at a time, same progress and cancel; no `ScanRun` row, no `Completed` event; pruning is exclusive, the check shared):
`ScanRequest.VerifyExtractions` (`ExtractionVerifier`: reads each matched file and compares its CRC32 with the archive's — the archive itself
is never read; files whose size/mtime differ from the index count as unverified; with `TestArchives`, `ArchiveTester` first reads every member
of the archives, phase `testing`), `ScanRequest.HashFiles` ("Hash now" on a folder comparison) and `ScanRequest.PruneIgnored` (`IgnorePruner`: walks the
`(RootId, RelPath)` index and deletes the outermost entries the ignore list covers, with `EntryMaintenance.DeleteEntry`). `POST /ignore`
and settings saves that add ignore patterns queue the prune, so ignored items leave every result list at once.

Priority (`AppSettings.Priority`, `PriorityApplier`): `background` sets every thread of the process to nice 10 and the idle I/O class
(`Native.SetBackgroundPriority`, Linux via `/proc/self/task`; new threads inherit it; elsewhere the process priority class), and
`AppSettings.WorkerThreads()` returns 1 instead of `HashThreads`; `full` restores normal priority (needs root or CAP_SYS_NICE on Linux,
otherwise a restart). In background mode the processor also watches the disks (`DiskLoad`, `/proc/diskstats` I/O time of the roots'
devices, or of every real disk when none matches, e.g. ZFS): at most every 5 s, between batches (none of its own I/O in flight), it measures
for 0.5 s and, while another process keeps a disk more than 50% busy, waits 10 s and measures again (the job shows "waiting: disks …
busy"); an exclusive job waiting ends the wait.

Progress is reported to `JobBoard` (kinds `scan` and `processing`), throttled, and pushed through SignalR (`progress` events). The UI refetches what is on
screen when a job ends or changes phase (close events are joined), and every 10 s while a scan walks and the tab is visible, never cancelling a
request still in flight (`cancelRefetch: false`). What is refetched when is decided by the first part of the query key (`refreshes` in
`hooks/useJobs.tsx`): during a walk only folders and their sizes; data read from the disk itself (folder listing, hex, metadata, archives) only when a
job ended; settings never. A new query that a walk should keep current must be added to `WALKED` there.

Every job kind can be stopped on its own: `POST /jobs/{kind}/cancel` (`scan` → `ScanQueue.Cancel`, also dropping queued scans; `processing` →
`ScanProcessor.Cancel`; `apply` → `PlanQueue`; `trash` → `TrashService`; `ai` → `AiService`; anything else → `JobCancels`), and
`POST /jobs/cancel` stops every running or queued one and answers `{stopped: [kinds]}`. `JobCancels` (singleton) holds a token source per kind
for the jobs with no queue of their own: integration syncs (`integration:{id}`, the token reaches the lock wait and `SyncAsync`; a stopped sync
reports `cancelled` and keeps the previous result) and applying rules (its own kind `rules`, no longer reported as `scan`; a second apply
while one runs gets 409; rules commit page by page, so a stop keeps what was done). The sidebar's Activity shows a ✕ per job and "Stop all"
once more than one runs or waits; `/scan/cancel` (walk and processing together) stays for API callers.

Whole-index aggregates (`/overview`, `/insights`, the sidebar's reclaimable space) go through `Caches` (singleton), stale-while-revalidate: a
phase change only marks values stale; the next request gets the old value at once and starts one background computation per key (at most
every 60 s, own connection / `DbContext`, not cancelled with the request), and when it is done SignalR sends `refreshed` with the key so the
UI refetches. Only the very first request for a key waits. `Caches.JsonAsync` (overview, insights, reclaimable space) also keeps the last value in
`<DataDir>/cache/<key>.json` (used only by the same app version and database), so a restart starts with it; `/summary` leaves `reclaimable` out until
it is known instead of making the sidebar wait. `/duplicates` without a filter
(`Caches.ArrayAsync`: the groups as raw numbers in `cache/*.bin`) and `/duplicates/folders` are cached with `fresh: true`: while no job runs, a value older
than the last job is recomputed at once and the request waits for it up to `FreshWait` (0.4 s), so a finished plan usually shows immediately; after that the
stale value is sent (`updating: true`) and "refreshed" follows. The files of the shown groups are always read live, at most 20 or as many as are shown
(`members`) per group; `/duplicates/{hash}/members` lists the rest. `RecentResults` keeps what the last searches found (ids and numbers, 32 MB, 2 min),
never stale: a job's step or end and every changing API request clear it. Insights are counted
in one pass too: `InsightEndpoints.Condition` writes the `SearchFilter` parts they use as SQL (a test compares every insight with its search). Search
(`Searcher`) reads the table once per filter, for the ids, sizes and dates of up to 100,000 matches, and keeps them in `RecentResults`: other pages and orders
then only read the rows they show. The table is read front to back when the filter needs every row (`SearchFilter.NeedsScan`). With more matches, or without a
filter, only the total is kept and a page comes from the index of the sort column when there are enough matches (`PageFromIndex`). The UI searches while
typing and aborts the request before; `SqlDialect.InterruptOn` makes that stop the read in SQLite too. The overview computes its breakdowns (totals,
category, kind, extension, age, size) in one grouped pass, and "heaviest folders" groups by `ParentId` before joining the top 25.

## Activity log

`ActivityLog` (Infrastructure) is an in-memory ring buffer of the last 20,000 lines (`LogLine`: id, time, level, source, message, detail) —
not stored in the database; the Serilog files in `<DataDir>/logs` keep the history. `ActivityLogSink` (Web, a Serilog sink) copies every
`ANalyze.*` log line plus warnings/errors from anything into it; the source is a `Source` log property (a logging scope, e.g.
`IntegrationHost` sets `integration:<id>` around a sync) or else the namespace (`scan`, `integrations`, `actions`, `ai`, `preview`, `system`).
`LogPusher` sends new lines to the UI as SignalR `logs` events (batched twice a second); `GET /api/v1/logs?before=&level=&source=&q=&limit=`
pages back, newest first; `GET /logs/sources`. Page: `pages/Logs.tsx`.

Verbosity: phases, per-top-level-folder results, a progress line about every 30 s, skipped/unreadable folders, and per-file problems up to
50 per phase (`ScanContext.Problem`; the rest are counted) — never one line per file. Scanner classes log through `ScanContext.Log`. On completion `ScanService.Completed`
fires: AI auto-classification and integration auto-sync subscribe to it.

## Actions

`PlanBuilder` creates drafts: manual selections (folders cover their contents — nested picks are dropped), filters (`/plans/from-filter`, same
`SearchFilter` as search and insights), templates (`PathTemplate` tokens `{name} {stem} {ext} {category} {kind} {relDir} {parent} {mtime:fmt} {size}`;
values are sanitized and `..` is rejected), and dedupe (`DedupeSelector`). Items on read-only roots are excluded at creation and re-checked at apply.

`PlanExecutor` (via `PlanQueue`/`PlanWorker`) verifies each item (exists, same type, size and mtime; duplicates are re-hashed together with the
kept copy), then:
- **Trash**: rename into `<root>/.analyze-trash/<planId>/<relPath>`; the scanner ignores that folder at depth 1.
- **Delete**: remove file or folder.
- **Move**: create parents (owner copied from the parent folder), `File.Move` (copy+delete across filesystems, owner restored), directory copy fallback.
  With the Overwrite policy and `keepOverwritten` (a `PathTemplate` on `POST /plans` and `/plans/from-filter`, expanded on the file at the
  destination by `KeepOverwrittenAt`, " (2)" on clashes), the item's `KeepPath` is where that file is set aside before the move (dropped
  from the index; its folder rescanned); undo moves the item back, then the kept file to the destination. Only a regular file on disk at
  planning can be kept; `KeepPath` is cleared at apply when nothing was there.
  `TargetRootId` moves to another root: copied to a temp name there, hashed on both sides, renamed into place, then the source is removed.
  `ReplaceTarget` (another version of a file wins in a folder merge): the file at the destination goes to the trash, or to `KeepPath`.
- **Removals an archive makes safe** (`ActionItem.ArchiveId` on Trash/Delete): an archive whose files stay extracted (`ArchiveId` = its own id), an
  extracted file that stays in the archive (`TargetPath` = its path there), or an archive another one contains. Right before the removal
  `CheckArchiveAsync` checks what makes it safe: CRC32 of the extracted files, or that the archive can really give the file back. What one item
  relies on cannot be removed by a later item of the same run (`relied`), and `MarkConflictsAsync` warns about such pairs in the review.
- **Hardlink**: `link(keep, tmp)` then atomic rename over the duplicate (same device only).
- **Restore**: replace a damaged file with the backup's copy through `Scanner.IBackupSource` (implemented by the parent integration,
  `BackupRestoreSource`: `FindAsync` from `BackupFiles`, `DamagedAsync` = corrupt there or `CorruptAt` set, `OpenAsync` streams the parent's
  `/backup/content`). The copy is downloaded to `.<name>.analyze-restore-<guid>` next to the file while hashing it (XxHash128), checked
  against the backup's size and `ParentHash`, given the replaced file's owner, mode and mtime; then the damaged file is renamed into the
  trash (like Trash) and the copy over its path. The entry gets the new size, identity, hashes and no `CorruptAt`
  (`EntryMaintenance.UpdateContent`), and the `IHashListener`s re-check it (the backup state becomes synced). Undo deletes the copy unless it
  was changed since (its mtime still equals the trashed file's), moves the damaged file back and clears its hash for re-hashing. Plans:
  `PlanBuilder` with `ActionOp.Restore` (folders stand for the damaged files inside; not damaged, identical, not on the backup → excluded
  with a warning; `TargetPath` = the copy's location for display), or `POST /plans/restore-damaged` for every damaged file (any `op`,
  restore by default). The request's `Destination` of a restore is a `PathTemplate` (e.g. `{relDir}/~{name}`) for keeping the damaged
  file instead of trashing it: expanded into `KeepPath` (same root, " (2)" on clashes with the disk or the plan); apply moves the file
  there (its folder is rescanned, nothing goes to the trash, so such items don't count for trash bins), undo moves it back and drops it
  from the index. Without `EntryId` it creates a file only the backup has (`BackupOnlyFiles`, `POST /plans/restore-missing {ids}`); undo deletes it.
- **Extract**: put an archive's file in place in an extraction (`ActionItem.ArchiveId` = the archive's entry, `TargetPath` = the member's
  path inside it, `SourcePath` = where it belongs on disk). With `EntryId` it replaces a damaged copy — like Restore: the new file gets
  the damaged one's owner, mode and mtime, the damaged file goes to the trash or to `KeepPath`, `UpdateContent` stores the new hash,
  undo is `UndoRestore` — and without one it creates a missing file (folders via `CreateDirectoryLikeParent`, the parent's owner, the
  archive's date; `ExpectedSize`/`ExpectedMTime` are set after apply, and undo deletes it only while they still match, pruning folders
  left empty). Before anything on disk changes, the bytes are checked against `ArchiveMembers` (size, CRC32 when listed). `Scanner.
  ArchiveExtractor` reads the members: zip/rar/7z through one `IArchive` kept open while items come from the same archive; streamed
  formats (tar, gz…) in one pass per plan run that writes every member the run announced (`Want`) to its temp file. Temp files live in
  `<root>/.analyze-trash/<planId>/.extracting/` (removed after the run). Plans: `POST /archives/extractions/repair {ids, damaged, missing,
  force, keep?, paths?, planId?}` → `PlanBuilder.PlanArchiveAsync(ArchivePick…)` (damaged = smaller, differs or in `BadPaths`; `force` also replaces files that look right; a folder or link
  in the file's place, or something now at a missing file's path, is excluded); the generic plan endpoints refuse `extract`. Trash bins
  and `undoable` count Extract items that replaced a file. UI: "Repair from archive…" and ticked files on `ExtractionPage`,
  "Repair…" in the list (`RepairDialog`). `POST /archives/{id}/extract {destination?, rootId?, members?}` plans extracting an archive, or some
  files of it, anywhere (`ExtractDialog`).

Draft plans grow and change through `PlanBuilder.AddAsync` / `AddDedupeAsync` (both via `MergeAsync`; `planId` on `POST /plans`,
`/plans/from-filter`, `/plans/restore-damaged`, `/plans/dedupe` and `/archives/extractions/plan`):
items are built like a new plan's (move targets with the plan's conflict policy, clashing with the plan's other targets), an entry the
plan has already gets the new item instead, a new folder replaces the items inside it, a new item inside a folder of the plan is
excluded with a warning. Merging also warns on a trash/delete item that takes away (or contains) the kept copy of a duplicate the plan
removes, and on that duplicate's item (`MarkKeptConflicts`); at apply, once a duplicate is trashed or deleted, later trash/delete items on
its kept copy are skipped ("Kept copy of a duplicate this plan removed"), and a duplicate whose kept copy is gone is skipped anyway — so
whichever runs second is skipped and one copy stays. `POST /plans/{id}/items/change {ids | filter, q, op, destination}` re-plans items from their entries the same
way. `GET /plans/{id}` adds `parents` (entry id → folder id) for Browse links; `GET /entries/{id}` adds `planned` (draft plans with
the entry). Where plans go by default is the setting `PlanTarget` (`newPlan` | `lastDraft` = the draft with the latest
`UpdatedAt ?? CreatedAt`), exposed as `planTarget` in `GET /config`; the client resolves it (`usePlanTarget`) and sends `planId`. UI:
`PlanDialog` (plan picker `usePlanChoice`, also in the dedupe wizard; `stay` keeps the file panel open; `ActionFields` + `useKeepLocal`,
the keep template remembered in localStorage), the Extracted archives buttons (no dialog: straight to the default target) and
`PlanPage` (`ChangeAction`).

The index is updated directly (`EntryMaintenance.DeleteEntry`, `UpdateIdentity`) and folders that received files are rescanned as subtrees.
Undo moves items back (trash, move, restore), prunes folders left empty, and drops the moved copies from the index.

Emptying a plan's trash (`DELETE /trash/{planId}`, `DELETE /trash`, and `TrashJanitor` once the retention period is over) only queues it:
`TrashService` keeps its own queue, and `TrashWorker` empties one plan at a time, file by file (post-order walk, links removed and never
followed), reporting the `trash` job (`RefId` = plan id, `Bytes`/`TotalBytes` = freed / the bin's planned size, `Done` = files deleted).
`POST /trash/cancel` stops it; what was deleted stays deleted and `TrashPurgedAt` is only set once every root's folder is gone. It takes no
`JobLock` (the scanner skips `.analyze-trash`), but apply and undo of a plan whose trash is pending return 409. Plan details carry
`summary.trashItems/trashBytes/trashPending`; the plan page and **Actions → Trash** show the progress (`TrashProgress`).

## Safety rules

- File content is read only through `RootRegistry.ResolveForRead` (realpath must stay inside the root) and only by entry id — never from a path in a request.
- `/files/{id}/content` serves HTML/SVG/JS as `text/plain` unless downloading.
- The container runs as root; `Native.SetOwner` gives created folders/copies the owner of their source/parent. Keep that behavior for any new write path.
- AI receives metadata only unless `AiPrivacy.TextSnippet` is chosen.

## Integrations (plugins)

`IIntegration` = id, name, description, icon, `Fields` (form schema: text/url/password/bool/number/mappings/select), `TestAsync`, `SyncAsync`,
`MapEndpoints` (mounted at `/api/v1/integrations/{id}`). `IntegrationHost` stores settings (`integration:<id>`), encrypts `password` fields,
seeds settings from `ANalyze:Integrations:<id>:*` configuration until the first save, runs syncs (job kind `integration:<id>`) and re-syncs enabled
integrations after each scan. Plugins write labels with `Annotations.Replace(conn, id, items)`.

Front end: `ClientApp/src/integrations/registry.tsx` maps an id to a lazy page; the settings form is generic (`pages/Integrations.tsx`).

Labels are clickable: a badge links to `/integrations/{source}?entry={entryId}` (never to the external app; those links stay inside the pages).
Extracted archives (`ArchiveEndpoints`): `GET /archives/extractions?state=complete|unverified|verified|partial|bad&rootId=&q=&sort=` (paged by archive
content — identical copies, same `FullHash`, are one group: `items` = `{archive, archiveSize, format, hash, copies[], extractions[]}` (`hash` null: not calculated, copies unknown), one
extraction per folder with `ids` = the extractions of every copy into it, filtered, complete first; `total` and `counts` count groups), `GET /archives/extractions/{id}?problems=&extras=&limit=` (every archive file as matched/missing/smaller/differs/corrupt, via
`ExtractionMatcher.Compare`, with the disk file's size and `diskMTime`; `crc` = match/differs/unchecked/none for matched files: match only when the stored counts of the last check leave no doubt;
`extras=true` adds `extra` rows — files on disk, by `ParentId`, in every disk folder holding one of the archive's files, that the archive does not have, at most 5000 from 2000 folders, `extrasCapped` —
for the comparison page `pages/ExtractionPage.tsx` at `/duplicates/archives/{id}`: archive folder tree with per-folder counts, client-side filters), `GET /archives/{entryId}/extractions`, `POST /archives/extractions/verify {ids | state, rootId}` (queues the
check) and `POST /archives/extractions/plan {ids, remove: archive|extracted, op}` (archives only for complete extractions; "extracted" = only
the matched files, never the rest of the folder). `SearchFilter.Extracted` (any/complete/verified/partial) needs `ArchiveExtractions` passed
to `Apply`; insights `extracted-verified`, `extracted`, `extracted-partial`. UI: Duplicates → Extracted archives (`components/ExtractedArchives.tsx`).
`GET /duplicates`: `wasted` (total and per group) is what the scope (`rootId`, `path`) can free: copies wholly inside it, less one when no copy is outside.
`GET /roots` gives each root's `disk` (`MountTable`: ZFS pool, device or share, else device number), so the UI adds up free space once per disk (`lib/disks.ts`).
Folder comparison (`DuplicateEndpoints`): `GET /duplicates/compare?a=&b=&hash=` (entry ids, a file standing for its folder): every non-symlink file below
each folder (subtree range, at most 50,000 each, `capped`), paired by relative path — `matched` (same size; `crc` match when both content hashes
agree, unchecked when one is missing), `corrupt` (same size, other hash), `differs`, `missing` (only in a), `extra` (only in b) — with both entry
ids and mtimes and `elsewhere` (a path on the other side with the same hash, for one-sided files); when one folder holds the other the outer
one leaves out the inner subtree; `a`/`b` carry `parentId` (one level up), `copies` the group's files with `hash`; `linked` marks two names of one file (hard links).
`POST /duplicates/compare/plan {keep, other, op: trash|delete|hardlink, moved, merge, dir?, paths?, planId?, name?}` plans what happens to `other`'s files from the
same comparison (400 when `capped`): `FolderPicks` turns each one whose content `keep` has (same content hash, at the same path or with `moved` anywhere in it)
into a removal, and with `merge` (also across roots) each file `keep` lacks into a move to the same path below it; hard links, empty copies, and
size-only matches stay. `differing` = leave (default)|keep|other|newer|larger|both decides about files at the same path with other content; `keepReplaced` is the template
for a version that is replaced. `POST /duplicates/compare/hash {a, b}` hashes the pairs only matched by size. `PlanBuilder.PlanFolderAsync(FolderPick…)` builds removals like dedupe items (`KeepPath`/`KeepRootId`, `ExpectedHash`, so apply hashes both
again) and moves with the Skip policy, then creates a draft or merges into `planId`. `lib/folderDedupe.ts` mirrors the rule to show the result beforehand (`FolderDedupeDialog`). UI `pages/FolderComparePage.tsx`
at `/duplicates/compare` (from a duplicate group's "Compare folders" and a similar-folder pair), built on `components/FolderCompare.tsx`, the
tree + file list shared with `ExtractionPage` and `ArchiveComparePage` (each page passes its words: filters, labels, column headings, footer;
`sources` = where a row's two contents come from, for "Compare"/"View"; `actions` = buttons for the ticked rows).
Archives against each other (`ArchiveCompareEndpoints`): `GET /archives/overlaps?contained=&id=&limit=` lists pairs sharing files by size + CRC32 whatever the path,
`GET /archives/compare?a=&b=` compares two by path (one wrapping folder ignored) and tells whether one contains the other (`aInB`, `bInA`),
`POST /archives/contained/plan {remove, keep, op}` removes the contained one, `POST /archives/test {ids}` tests archives. UI: Duplicates → Archives
sharing files (`ArchivePairs`), `/duplicates/archive-compare?a=&b=`, and the file panel's archive tab.
`GET /archives/{id}/member?path=&download=` serves one file from an archive (Range, same type downgrade as `/files/{id}/content`, at most 2 GB) out of
`MemberCache` (`DataDir/members`, 4 GB, least recently used go first).
`GET /duplicates/folders?sort=similar&min=&limit=` lists folder
pairs sharing files (by `ParentId`, each file counted once however many copies the other side has; the 1,000 pairs sharing the most are cached) with `ownFiles`/`ownBytes` per side (files directly
inside) and `similarity` = shared bytes / the larger side's own bytes; `sort` and `min` work on the cached pairs.

Browse also calls `GET /entries/{id}/disk` (the folder listed on disk now via `ResolveForRead`: names not in the index with lstat data and whether
they are ignored, plus the count of indexed children gone from disk; `?sub=a/b` lists a folder further down that is not in the index,
opened in place in Browse as `?disk=a/b`) and `POST /ignore {rootId, relPath, ignore}` / `POST /enter-filesystem`
(adds the full path to `IgnorePatterns` / `EnterFilesystems`; the latter also queues a subtree scan). A page reads the entry with `hooks/useLocate.ts`, which calls the plugin's `GET /integrations/{id}/locate?entryId=` and opens what it returns:
`ItemIntegration` and Plex return the title the entry belongs to (`key`, Plex also `type`) when the entry or folder holds exactly one, and the page
opens it through `groups?key=` / `top?key=`; the backup page gets `{rootId, path}` and opens its folder view there. `Db.EntryScope` + `Db.InScope`
give the "this entry or anything inside it" condition. A plugin without `locate` just opens its page.

To add one: new project `src/ANalyze.Integrations.<Name>` referencing `ANalyze.Integrations`, implement `IIntegration`, register with
`services.AddIntegration<T>()` in `Program.cs`, add the project to the Dockerfile restore list and the solution, optionally add a UI page to the registry.

Syncs record for every item where ANalyze looked (`PathMatcher.LocalPath`) and log a summary of the items not found with the reason
(`PathMatcher.WhyNotFound`: outside every root, or inside an `OtherFilesystem` folder). The item endpoints return `checkedPath` and the found
entry's full `localPath`.

Host paths (display only): `AppSettings.HostPaths` (ANalyze path → host path) followed by every `IHostPathSource` (the Docker plugin's
`DockerHostPaths`: ANalyze's own bind mounts), served at `GET /api/v1/host-paths`; the UI maps paths with `useToHostPath` / `<PathText>`.
The desktop app does not use them (it sees host paths).

`IIntegration.DockerHints` (image/name words) and `UrlField` let the Docker plugin find an app's container. `IntegrationPaths.ForAsync` returns the
configured `mappings` followed by automatic ones from every `IPathMappingSource` (`IntegrationPaths.Merge`: an automatic mapping at or below a
configured prefix is dropped; `MapPath` takes the longest prefix, the later mapping for equal prefixes); failures there are logged and ignored.
Then `PathAliases.Resolve` uses ANalyze's mounts (`IntegrationPaths.MountsAsync`: `AppSettings.HostPaths` + `IHostPathSource`, including mounts
at the same path) to move targets outside every root to the same host folder's path inside a root, and adds fallback mappings for ANalyze paths
or host paths outside every root that lead into one (never under an existing mapping's prefix). `GET /integrations` returns them as `auto` so the settings form shows them. Enabling an integration that has a UI page also shows
it in the sidebar (there is no separate visibility setting).

### ItemIntegration (shared base)

Plugins that list files from another app derive from `Items/ItemIntegration` and implement `FetchAsync` → `Snapshot(Items, Folders)`. The base
matches each `ExternalItem` with `PathMatcher` (files by path+size, folders by path or name+total size, `IsDir = null` tries both), stores
`IntegrationItems`, writes annotations (item label/badge/url, optional parent/grandparent folder labels, `root` annotations for `ExternalFolder.IsRoot`)
and maps the shared endpoints under `/integrations/{id}`: `summary`, `groups` (titles by size; filters `watchedOld`, `neverWatched`, `old`, `missing`;
`kind`, `state`, `q`, `sort`), `group?key=`, `unmatched`, `untracked?mode=files|top` (entries in root folders no item covers; `top` lists direct children
that are neither items nor containers of items/roots), `copies` (files outside the items with the same `FullHash`, different inode) and
`suggest-mappings`. `MapExtra` adds plugin-specific routes (`*arr`: `POST unmonitor {keys}` via the app's editor endpoint).

Badges `seeding` / `downloading` mark files a download client is using: `PlanBuilder` excludes trash/move/delete items that are, contain or sit inside
such an entry (hard links are allowed — the content stays).

- **Sonarr/Radarr/Lidarr** — `X-Api-Key`, `/api/v3` (`/api/v1` Lidarr). Items: episode/movie/track files (quality, monitored); folders: root folders
  (roots) and series/movie/artist folders.
- **qBittorrent** (cookie login, Referer header), **Transmission** (RPC with the 409 session-id handshake, basic auth), **SABnzbd** (`api?mode=`):
  items are torrents/downloads (`IsDir = null`), states seeding/downloading/completed/error/failed; roots are the default, incomplete and category folders.
- **Jellyfin/Emby** — `X-Emby-Token`; `/Users/{id}/Items` (Movie, Episode, Audio with MediaSources and the chosen user's UserData); library
  locations are roots. Emby uses the `/emby` prefix.
- **Immich** (`x-api-key`, `POST /api/search/metadata`, external library import paths as roots when the key is an admin's) and **PhotoPrism**
  (Bearer token, `/api/v1/photos?merged=true`, files relative to the configured originals folder).

### ANalyze parent (backups between instances)

A parent–child link: the **parent** is the ANalyze on the backup server, the **child** is the instance whose files are backed up there; the child
enables the `parent` integration (URL, the parent's `ANalyze__ApiToken`, mappings parent path → local path). The parent needs nothing but a token;
it always serves `GET /api/v1/backup/info` (version, hash algorithm, `HashAllFiles`, roots with file count and size read from each root folder's
totals — one row per root, no scan, so it answers quickly while the parent scans; `hashed` is no longer sent — and its clock `now`),
`GET /api/v1/backup/files?rootId=&after=&limit=` (files and folders of one root in `RelPath` order, keyset-paged on the unique index; short JSON
names `p s m h c d`) and `GET /api/v1/backup/hashes?rootId=&after=hashedAt:id&limit=` (the hash feed: files hashed or re-verified after the
cursor, oldest first, on the index `(RootId, HashedAt)` with `HashedAt >= cursor` so each page seeks instead of walking the root's index;
`cursor` = where the page ends). All are behind the normal auth policy and take no `JobLock`: the database is in WAL mode, so a scan on the
parent does not block them.

Rules (`BackupSync`, child side):
- a **file is synchronized** when the parent has a file at the mapped path;
- a **folder is synchronized** when at least 80% (`BackupStates.FolderThreshold`) of its direct files and sub-folders, by count, are synchronized,
  or when it is identical to the parent's folder (same entries, every file same size and hash; this is what makes an empty folder synchronized); a folder with no file below it that is
  not synchronized is neutral: it is left out of its parent's `Children`/`SyncedChildren` (identity still compares all entries);
- inside a synchronized folder (the file's direct parent), a file is **corrupt** when the parent's copy differs in size or — when both hashes are
  known — hash, and **missing** when the parent does not have it; elsewhere a file the parent lacks is **unsynced**.

Implementation: the parent's tree goes into a temp table at the local paths it maps to (`ParentStage`, indexed by path and parent path), with no
lock on the index (only the sample-path lookups read `Entries`); the shared lease is taken for the comparison, the `BackupFiles` rewrite and the
labels (`BackupSync.RunAsync(lockIndex, whileLocked)`), and the backed-up folders' entry ids are looked up under it. The
backed-up folders are the parent roots that map to a local folder, else each mapping that starts inside a root (the backup may live in a sub-folder
on the server). If fewer than a fifth of a root's first 200 files are found at the mapped path, a mapping is detected with `PathMatcher.Detect`
(name + size). Local entries in those folders (outermost only, no symlinks) are loaded with their parent counterpart and processed deepest first,
so each folder sees its children's results; then `BackupFiles` is replaced in one transaction. `BackupAnnotations` labels every folder (Synced /
Not synced · N%, `backup` kind), the backed-up folders (`backup-root`) and corrupt/missing files (at most 50k); other files are not labelled one by
one. `GET /entries/{id}` returns the entry's `backup` row.

Hashes need not exist when the sync runs (it compares sizes where a hash is missing) and are used as they arrive, without a new sync
(`BackupRecheck.Run`: equal hashes verify, a different size or hash inside a synchronized folder makes the file corrupt and labels it):
- hashed **here**: `BackupHashListener` (an `IHashListener`) re-checks every batch the background hashing stores;
- hashed on the **parent**: `BackupHashRefresh` reads the parent's hash feed every 15 minutes from the cursors the last sync saved (the
  parent's clock at the sync's start), stores `ParentHash`/`ParentSize` and re-checks those files; older parents without a feed are skipped.
The integration also syncs again after the processing that follows a scan (`SyncAfterProcessing`), which settles folder states.
**Not backups of each other**: the `notBackups` field (mappings-shaped pairs parent folder → local folder, also added by
`POST /integrations/parent/not-backup {parentPath, localPath}`, which saves the settings and starts a sync) is passed to `BackupSync`:
a parent entry whose path and mapped local path lie inside a pair is not staged (counted as unmapped), a backed-up folder inside one
is dropped, detected mappings inside one are discarded (also from `suggest-mappings`), and the sample check that triggers detection
ignores them (`BackupSync.IsNotBackup`). `folders` returns the folder's `localPath`/`parentPath`, `summary` the pairs. Plugin routes: `summary`, `folders?rootId&path` (the folder, its sub-folders, its direct
files by state), `files?state&rootId&path&direct&q&sort` (with the parent path, mapped back), `suggest-mappings`, `compare?entryId=` (POST start, GET poll, DELETE cancel). UI: `integrations/parent/BackupPage.tsx` (+ `ComparePanel.tsx`).

**Why a file differs** ("What happened?" on a corrupt file): `BackupCompare` (singleton, results in memory, last 100) reads the local copy
while the parent reads its copy through `GET /api/v1/backup/probe?rootId=&path=&block=&compare=`. Both build a `FileMap` in one sequential
read: XxHash3 per block from the start (`Head`) and from the end (`Tail`, so content shifted by an insertion still matches), all-zero flags
per head block, exact XxHash3 of the first and last `compare` bytes (the child sends its size; prefix/suffix are taken over the shorter
length), the full XxHash128 (same as `FullHash`) and the first 34 KB for `FileTypes.Sniff`. Block size: ≥ 64 KiB, ≤ ~4096 blocks
(`FileMap.ChooseBlock`); the parent clamps to ≤ 64k blocks and the child re-reads if the parent picked another size or its copy's size changed.
The probe answers NDJSON (`ProbeLine`: `waiting` / `read` progress each second, then `result` or `error`) so the 2-minute client timeout only
covers the headers; it reads one file at a time (`ProbeGate`), takes no `JobLock`, resolves via `ResolveForRead` and answers 404
`{"missing":true}` for a missing file (an older parent answers 404 without a body). `BackupDiff.Analyze` (pure, tested) gives a verdict
(`DiffVerdicts`): identical (an index is stale) → changing → truncated / appended (shorter = exact prefix; appended when the longer is newer)
→ zeros (≥ 80% of the differing bytes are zeros on one side) → for equal sizes: different (≥ 90% blocks), bitrot (same mtime ±2 s, ≤ 16
blocks or ≤ 5%; the side whose index has `CorruptAt` is the damaged one), header / trailer (differences only in the first or last
max(2 blocks, 10%)), edited; for other sizes: header / trailer / middle when equal start + end cover ≥ half the shorter copy, else
different. It also says which copy is newer and which is likely damaged, and lists the differing ranges (≤ 50).

**Side by side**: the parent serves `GET /api/v1/backup/content?rootId=&path=` (Range supported, always `application/octet-stream`,
404 `{"missing":true}`); the child proxies it as `GET /integrations/parent/content?entryId=` (`BackupCompare.LocateAsync` finds the
parent path, Range passed on, typed with the local entry's MIME with the same active-content downgrade as `/files/{id}/content`,
`nosniff`). UI: `components/ContentCompare.tsx` (any two URLs with Range support: backup copies, files in archives, two folders' files; `contentKind` by
extension), wrapped by `BackupCompareView.tsx` for the "Compare with backup" tab of `EntryDrawer` for files whose backup state is
synced or corrupt (the drawer widens). Text: first 1 MB of each, Myers line diff (`diffLines`, gives up past 2000 differing lines);
bytes: 4 KB pages of both via Range, next/previous difference scans 1 MB steps from both sides.

**Files on one side only**: the sync fills `BackupOnlyFiles` (`GET /integrations/parent/extras`, restored by `POST /plans/restore-missing`).
`POST /integrations/parent/send {entryIds | allMissing}` sends files the backup lacks (`BackupUpload`, its own job kind `upload`): `PUT
/backup/content?rootId&path&hash&mtime` per file, checked against the hash before it appears, then `POST /backup/received` has the parent scan
the folders. The parent refuses unless its `AppSettings.AcceptBackupUploads` is on (off by default), and never overwrites a file.

`EntryDrawer` takes `list` (ids in the page's order) + `onNavigate` for ‹ › and ← / → (ignored while an input or a media element has
the focus); the open tab stays while stepping.

### Docker

`DockerClient` talks to `unix:///var/run/docker.sock` (or `tcp://…`, e.g. a socket proxy) and only reads `/version` and `/containers/json`.
`DockerState` caches a snapshot for a minute and finds ANalyze's own container from the hostname (= short container id) or the configured name;
outside a container its mounts are `/ → /`. For another app's container (override `id=container`, else the URL host matching a container name,
compose service or IP, else a unique published port, else `DockerHints` in the image/name), `MountMath.Mappings` pairs mounts that overlap on the host:
other `/movies` ← host `/mnt/media/movies`, ours `/library` ← host `/mnt/media` ⇒ `/movies → /library/movies` (and the reverse case when our mount
is inside theirs). A folder we see through several mounts gives one candidate each, our most specific mount first; `MappingsFor` keeps the first
per prefix that reaches a scanned root. Sync labels local folders that other containers mount (`mount` annotations).
`GET /integrations/docker/containers` feeds the Docker page.

### Plex

`PlexClient` reads sections and media parts (movies `type=1`, episodes `type=4`, tracks `type=10`, paged). `PathMatcher` resolves Plex paths:
configured and Docker mappings → mappings detected by locating sample files by name+size and splitting at the common path suffix → per-file name+size
(+ parent folder name). Sync replaces `PlexItems` and the `plex` annotations: files (movie/episode/track + watched state + Plex Web link),
their parent/grandparent folders (movie, season/show, album/artist) and the library folders.

## Front end

React 19 + Vite + Tailwind 4 + TanStack Query, same shell and tokens as nopds (sidebar, cards, pills) with ANalyze's teal/cyan palette and amber
for reclaimable space (`src/index.css`). `useJobs` holds the single SignalR connection and invalidates queries when a job finishes; `useScope`
holds the selected root. Page state lives in the URL so Back/Forward, reloads and bookmarks work (`hooks/useUrlState.ts`): tabs, filters,
sort and pages (`useUrlParam`/`useUrlEnum`/`useUrlNumber`; choices push a history entry, typing replaces it; defaults are left out), and
overlays (`useUrlOverlay`: dialogs as `?edit=new|<id>`, `?plan=…`, `?title=<key>`; the file panel via `useEntryPreview` as `?file=<id>&fileTab=`,
dialogs use their own key such as `itemFile`). An overlay is pushed with a marker in the history state and closing it goes Back; opened from a
link it closes in place; navigating away from one (`leaveOverlay`) replaces its entry. `Modal` closes only through its `open` prop, and
integration labels' `?entry=` is turned into the page's own URL state once located. New UI state that a user would expect Back to undo
belongs in the URL the same way. Charts: labeled bar lists
(identity never by color alone) and an ECharts treemap. Category colors: the first eight built-ins use the validated categorical palette.

Release notes: `RELEASE_NOTES.md` is embedded into `ANalyze.Web` (`EmbeddedResource`, also copied in `docker/Dockerfile`), parsed by
`Infrastructure/ReleaseNotes.cs` (`## vX.Y.Z — date` headings, `- kind: text` bullets) and served at `GET /api/v1/release-notes`. The
`/release-notes` page renders it with credits (CHDS, Claude); the sidebar version pill links there and shows a dot until this browser has
opened the notes for the running version (`hooks/useWhatsNew.ts`, localStorage). Branding is "ANalyze by CHDS" (page title, sidebar, login).

## Desktop app (`desktop/`)

Electron shell around the unchanged server. `scripts/publish-server.mjs` builds the SPA into `wwwroot` (before publishing, like the Dockerfile —
`MapStaticAssets` only serves files known when the static-asset manifest is computed) and publishes `ANalyze.Web` self-contained into
`desktop/server/<arch>`; electron-builder copies that to `resources/server` (`scripts/dist.mjs` does both for one OS and several archs).

`main.js` starts the server on `127.0.0.1` with a port kept in `<userData>/desktop.json` (a stable origin keeps the UI's localStorage), sets
`ANalyze__DataDir=<userData>/data`, `ANalyze__Roots__N` from `desktop.json`, and a random `ANalyze__Password` + `ANalyze__ApiToken` per launch;
`session.webRequest` adds `Authorization: Bearer <token>` to the window's requests to that origin (including the SignalR WebSocket), so nothing else
on the machine can use the API. `preload.js` exposes `window.analyzeDesktop` (`addRoot`, `removeRoot`, `openDataFolder`; front end:
`src/lib/desktop.ts`): the Settings page shows Add/Remove for roots and hides Sign out. Changing roots rewrites `desktop.json` and restarts the
server (asks first when a job is running). Links to other origins open in the default browser.

Platform notes: paths stay `/`-separated in `Entries.RelPath` on every OS; `RootRegistry.IsUnder` uses the platform separator (case-insensitive on
Windows). Hard links remain Linux-only; elsewhere `Native` falls back to managed APIs (no inode/device, so duplicate identity uses row ids).

CI tests (`.github/workflows/docker.yml`): job `test` checks the UI (types, lint, vitest) and runs the suite on SQLite, `test-postgres` runs it on
PostgreSQL 17; images and desktop apps are built only when both pass.

CI (`.github/workflows/docker.yml`, job `desktop`): Linux x64+arm64 (AppImage, tar.gz), macOS arm64 (dmg, zip, ad-hoc signed), Windows x64 and
arm64 (one job each, so each gets its own NSIS installer and zip; arm64 is cross-built on the x64 runner) on every non-PR build, uploaded as artifacts named `ANalyze-*` (the release job downloads only those: the run also
holds Docker's build record, which is not a zip). Builds of `main` publish them as the GitHub release `v<VERSION>` (job `release`):
created with its tag when a new version first reaches main (notes = that version's `RELEASE_NOTES.md` section), files replaced by later builds of the same version.
The Docker image is built natively per platform, without QEMU (job `docker`: `linux/amd64` on `ubuntu-latest`, `linux/arm64` on
`ubuntu-24.04-arm`, each pushed by digest only with its own GHA cache scope); job `docker-merge` tags both as one multi-platform image
(`latest` on main, the version, `sha-…`) with `docker buildx imagetools create`. Under emulation the arm64 runtime stage's apt-get could
not resolve `ports.ubuntu.com`.
Builds of `main` also set the Docker Hub description (job `docker-merge`): `.github/scripts/dockerhub-readme.mjs` turns `README.md` into it (relative
links and images → GitHub URLs, `#section` links → the README on GitHub, GitHub alerts → bold labels, a repository link at
`<!-- dockerhub:github-link -->`, cut at 25,000 bytes) and `peter-evans/dockerhub-description` uploads it; `DOCKERHUB_TOKEN` needs the
"Read, Write, Delete" scope. **Development builds:** the tag `v<VERSION>-dev` on any commit, or running the workflow by hand on a branch other than
main, publishes the images `latest-dev` and `<VERSION>-dev` and a *draft* prerelease `v<VERSION>-dev` with the desktop apps, replaced by later ones of
the same version; `latest`, `<VERSION>` and real releases are not touched. The job `version` decides this and refuses `v*` tags that do not fit
`VERSION`; the file itself never gets the suffix, so the app shows the plain version. Keep README links relative (or absolute) and its images in the repository so both sites show them.

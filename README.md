<p align="center">
  <img src="desktop/build/icon.png" alt="ANalyze logo" width="96" height="96">
</p>

<h1 align="center">ANalyze</h1>

<p align="center">
  <b>See what takes space on your drives, find duplicates, and clean up safely.</b><br>
  One Docker container (or a desktop app) with a web UI — nothing on disk changes until you approve a plan.
</p>

<p align="center">
  <a href="https://hub.docker.com/r/jncchds/analyze"><img alt="Docker pulls" src="https://img.shields.io/docker/pulls/jncchds/analyze?logo=docker&logoColor=white&color=0f766e"></a>
  <a href="https://hub.docker.com/r/jncchds/analyze/tags"><img alt="Image size" src="https://img.shields.io/docker/image-size/jncchds/analyze/latest?logo=docker&logoColor=white&color=0f766e"></a>
  <a href="https://github.com/jncchds/ANalyze/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/jncchds/ANalyze?color=f5a524"></a>
  <a href="https://github.com/jncchds/ANalyze/actions/workflows/docker.yml"><img alt="Build" src="https://img.shields.io/github/actions/workflow/status/jncchds/ANalyze/docker.yml?branch=main"></a>
  <a href="LICENSE"><img alt="License: GPL v3" src="https://img.shields.io/badge/license-GPL--3.0-blue"></a>
</p>

<p align="center">
  <a href="#quick-start">Quick start</a> ·
  <a href="#desktop-app">Desktop app</a> ·
  <a href="#configuration">Configuration</a> ·
  <a href="#how-actions-stay-safe">Safety</a> ·
  <a href="#integrations">Integrations</a> ·
  <a href="#development">Development</a>
</p>

<!-- dockerhub:github-link -->

## Features

| | Feature | What it does |
|:-:|---|---|
| 📊 | **Overview** | Totals; size by category, type, extension, age and file size; largest files; "heaviest folders" (by files directly inside, so parents don't drown out the real culprits). |
| 🗂️ | **Browse** | The folder tree as a sized list or a treemap, with multi-select and integration labels (e.g. Plex titles). Compares each folder with the disk, so files that aren't scanned yet show up too. |
| 🔎 | **Search** | By name, path, category, type, extension, tag, size, age, folder name, duplicates, hard links, sparse files… Every result set can become a cleanup plan. |
| 👯 | **Duplicates** | Same size → quick hash → full hash (xxHash128). Hard links are recognized and never counted. *Similar folders* finds folder pairs that share many identical files (copied backups, extracted archives), with how alike they are ("92% alike"), ranked by shared space or by likeness and filtered down to near copies. **Compare folders** sets the folders two copies of a duplicate are in side by side, file by file (same, only in one, other size or content, moved), one level up at a click; **Dedupe or merge…** then plans removing one folder's copies of what the other has, or merging it into the other (the files only it has move there, and you choose which version wins where they differ). *Archives sharing files* compares archives with each other. |
| 💡 | **Insights** | Dependency folders (node_modules, venvs…), caches & temp files, incomplete downloads, OS/NAS junk, files named like copies, huge/stale files, empty files and folders, broken symlinks, growth since the previous scan. |
| 🏷️ | **Categories & rules** | ~35 built-in rules and 19 categories out of the box; edit them or add your own with a live preview of matching files; import/export as JSON. |
| ✨ | **AI** *(optional)* | Any OpenAI-compatible API (OpenAI, Ollama, LM Studio, vLLM, OpenRouter…) classifies files no rule recognizes and proposes new rules for you to accept. |
| 👁️ | **Preview** | Images, video, audio, PDF, text/code (highlighted), Markdown (rendered), archive listings, embedded metadata (EXIF, tags), and a hex viewer for everything else. |
| 🧹 | **Actions** | Trash, move (with path templates like `Sorted/{category}/{mtime:yyyy}/{name}`), delete, or replace duplicates with hard links. Every change is a **plan** you review first; trash and moves can be undone. |
| 🔌 | **Integrations** | **Plex**, **Jellyfin**, **Emby**, **Sonarr**, **Radarr**, **Lidarr**, **qBittorrent**, **Transmission**, **SABnzbd**, **Immich**, **PhotoPrism**, plus **Docker** (works out the path mappings between containers) and **ANalyze parent** (checks a backup kept on another ANalyze instance). |
| 🛡️ | **Integrity** *(optional)* | Hash every file and re-verify old hashes to catch bit rot: files whose content changed while size and date stayed the same are flagged as *possibly corrupted*. |
| 📜 | **Activity log** | What ANalyze is doing, step by step and live: scan phases with counts and times, skipped folders and why, unreadable files, integration syncs, plans and AI runs. Hover a step name in the sidebar for a short explanation. |
| 🔗 | **Links to every view** | Tabs, filters, pages, dialogs and the file panel are part of the URL: the browser's Back and Forward buttons work everywhere (Back closes a dialog first), and any view can be bookmarked or shared. |
| 📝 | **Release notes** | What changed in each version, right in the UI (click the version next to the logo). |

## Quick start

```yaml
services:
  analyze:
    image: jncchds/analyze:latest
    restart: unless-stopped
    ports:
      - "8080:8080"
    environment:
      ANalyze__Roots__0: /library
      # ANalyze__Password: "change-me"
    volumes:
      - analyze-data:/data
      - /srv/nas:/library          # read-write: actions enabled
      # - /srv/media:/media:ro     # read-only: analysis only (add ANalyze__Roots__1: /media)
volumes:
  analyze-data:
```

Open <http://localhost:8080> and press **Scan now** in the sidebar. With several roots, pick one in the scope selector to
get **Scan &lt;root&gt;** next to **Scan all**; Settings also has a scan button per root. The first scan reads every folder;
later scans only look at what changed (size, mtime, inode), so they are much faster. Schedule automatic scans in **Settings**.

> [!IMPORTANT]
> The container runs as **root** so it can read — and, when allowed, move or delete — files of every user on the share.
> Folders it creates (move targets, trash) take the owner of their parent folder. To guarantee nothing is ever changed,
> mount roots with `:ro` or set `ANalyze__ReadOnly=true`.

### Scanning

- **Live results** — results are stored while the scan runs (at least every 2 seconds), so Browse, Search and the
  integrations see folders as soon as they are walked.
- **Responsive while scanning** — Overview, Insights and the sidebar counters show their last numbers at once and update
  in the background (at most once a minute), so they stay usable on slow or busy disks.
- **Walk first, the rest in the background** — a scan only holds the index to itself while it walks the folders. File
  types, categories, archives, hashes, duplicates and re-verification then run in the background (*Processing* in the
  sidebar), next to integration syncs and the AI, and step aside whenever the next scan or a plan needs the index;
  they carry on afterwards where they were. The **✕** next to *Processing* in the sidebar stops them; the next scan
  picks the work up again.
- **Stop any job** — every job in the sidebar's Activity (a scan, processing, a plan being applied, emptying the
  trash, an integration sync, applying rules, an AI run) has its own **✕**; **Stop all** appears when more than one
  runs or waits.
- **Other filesystems** — disks, shares, ZFS datasets or btrfs subvolumes mounted *below* a root are entered unless
  *Descend into other filesystems* is turned off in **Settings → Scanning**. Then they are marked "not scanned" in Browse
  and listed in the activity log, and you choose the ones to enter under *Other filesystems to enter* (e.g.
  `/mnt/main/media`, which also covers the datasets below it) or with **Enter this filesystem** in Browse.
- **Ignoring** — skip folders with *Ignore* in Settings (names like `.snapshot`, paths from the root like
  `Media/Cache/**`, or full paths like `/mnt/main/backups`) or with **Ignore** in Browse. What you ignore leaves the
  index at once, so it disappears from duplicates, search and insights without waiting for a scan (stop ignoring it and
  scan its folder to bring it back).
- **Priority** — **Settings → Scanning → Priority**: *Full speed*, or *Background*: ANalyze runs at low CPU priority and
  gets disk time only when nothing else wants it, with one worker thread, so the server's other services stay
  responsive while it scans and hashes (it takes longer). In background mode the hashing and the other background work
  also check how busy the disks are: while something else keeps them more than half busy, they wait.
- **Not scanned yet** — Browse compares each folder with the disk: what is there but not scanned yet, or ignored, is
  listed under the folder with buttons to scan the folder or (stop) ignoring an item. Folders in that list open, as deep
  as they go, read live from the disk.

## Desktop app

ANalyze also runs as a desktop app for Windows, macOS and Linux: the same server and UI in a window, for analyzing the
disks of the computer it runs on. Download it from the [GitHub releases](https://github.com/jncchds/ANalyze/releases)
— each version that reaches `main` gets a release `v<VERSION>` automatically.

| OS | Files |
|---|---|
| 🪟 Windows (x64 / arm64) | `ANalyze-<version>-win-x64.exe` / `-win-arm64.exe` (installer), or `.zip` |
| 🍎 macOS (Apple Silicon) | `ANalyze-<version>-mac-arm64.dmg`, or `.zip` |
| 🐧 Linux (x64 / arm64) | `ANalyze-<version>-linux-x86_64.AppImage` / `-arm64.AppImage`, or `.tar.gz` |

On first start, pick the folders or drives to analyze; add or remove them later in **Settings → Roots** or with
**File → Add folder…**. The app's data (index, thumbnails, logs) is in its user-data folder (**File → Open data folder**).
Video thumbnails need `ffmpeg` on the `PATH` (on macOS, Homebrew's is found too). Hard-link dedupe is only available on Linux.

> [!NOTE]
> The apps are not code-signed: Windows SmartScreen asks to confirm (*More info → Run anyway*); on macOS, if the app is
> reported as damaged, run `xattr -cr /Applications/ANalyze.app`.

The bundled server listens on `127.0.0.1` only and accepts only requests from the app's window (a random token per launch).

Build it yourself (needs .NET 10 and Node 22): `cd desktop && npm ci && npm run dist` → `desktop/dist/`.
For development: `npm run server` once (publishes the server into `desktop/server/<arch>`), then `npm start`.

## Configuration

| Variable | Default | Meaning |
|---|---|---|
| `ANalyze__Roots__0`, `__1`, … | `/library` if it exists | Folders to analyze (one per mount). |
| `ANalyze__ReadOnly` | `false` | Analysis only; no actions even on writable mounts. |
| `ANalyze__Password` | — | Protects the UI and API. **Set it** if the port is reachable by others. |
| `ANalyze__ApiToken` | — | Token for scripts: `Authorization: Bearer <token>`. |
| `ANalyze__DataDir` | `/data` | Database (`analyze.db`, SQLite), thumbnails, last summaries (`cache`), logs, encryption keys. Keep it on a volume (also with PostgreSQL: the keys decrypt saved secrets). |
| `ANalyze__Database__Provider` | `sqlite` | `sqlite` or `postgres` (see [PostgreSQL](#postgresql)). |
| `ANalyze__Database__ConnectionString` | — | PostgreSQL: required, e.g. `Host=db;Database=analyze;Username=analyze;Password=…`. SQLite: optional, overrides the file in the data folder. |
| `ANalyze__Database__ImportFrom` | — | PostgreSQL: a SQLite `analyze.db` to copy over at startup while the PostgreSQL database has never been scanned. |
| `ANalyze__Integrations__<id>__<field>` | — | Seeds an integration's settings until they are saved in the UI (see [Plex](#plex)). |
| `TZ` | `UTC` | Time zone for schedules and dates. |

Everything else (scan schedule, ignore patterns, duplicate search, hashing threads, hashing every file and re-verifying
hashes, trash retention, AI) is set in **Settings**.

Build without ffmpeg (no video thumbnails, smaller image): `docker build -f docker/Dockerfile --build-arg FFMPEG=false .`

### PostgreSQL

The index lives in SQLite (`/data/analyze.db`) unless you choose PostgreSQL — worth it for very large libraries, when the data
volume sits on a slow disk, or if you already run a PostgreSQL server. Everything works the same on both.

```bash
docker compose -f docker-compose.yml -f docker-compose.postgres.yml up -d   # ANalyze + a PostgreSQL 17 container
```

or point ANalyze at your own server (PostgreSQL 12 or newer, built with ICU like the official images; the user needs to be
able to create tables in the database):

```yaml
      ANalyze__Database__Provider: postgres
      ANalyze__Database__ConnectionString: "Host=db;Database=analyze;Username=analyze;Password=change-me"
```

The tables are created on first start. Keep the `/data` volume: thumbnails, logs and the keys that decrypt saved
integration secrets stay there.

**Moving an existing SQLite index to PostgreSQL** (scans, hashes, rules, plans, settings — everything):

- At startup: also set `ANalyze__Database__ImportFrom: /data/analyze.db`. While the PostgreSQL database has never been scanned,
  ANalyze copies the SQLite database into it before it starts (the log says how many rows); afterwards the setting is ignored,
  so it can stay. The SQLite file is left in place (brought up to date first) — delete it once you are happy.
- Or as a one-off command, with ANalyze stopped: `docker compose run --rm analyze --import-sqlite /data/analyze.db`
  (outside Docker: `ANalyze.Web --import-sqlite path/to/analyze.db`). It refuses to overwrite a PostgreSQL database that
  holds scans unless you add `--force`, which replaces its contents.

To go back to SQLite, remove the two `ANalyze__Database__…` variables (the old `analyze.db` is used again as it was).

## How actions stay safe

1. Selecting files and choosing **Clean up…** creates a **draft plan** — nothing changes yet. The dialog can also add the
   selection to an existing draft plan; a file the plan already has gets the new action. **Settings → Duplicates & safety →
   Plan buttons add to** picks the default for every plan button and dialog (Clean up…, dedupe, extracted archives): a new
   draft plan, or the draft plan changed last.
   From the file panel the panel stays open, so you can go through files one by one (‹ › or ← →) and plan each; the panel
   says which draft plan has the file.
2. The review page lists every item with its target; untick anything to keep, change an item's action (or the action of
   every item shown), and **Show** opens the file in Browse. Conflicts (destination exists) are resolved by the chosen
   policy (rename/skip/overwrite); with *overwrite* the file being replaced is kept renamed (`{relDir}/~{name}` by
   default, any path template) unless you choose to lose it, and undo puts it back. Items on read-only roots are excluded.
3. **Apply** re-checks each item right before it runs: still there, same size and mtime. Duplicate removals also re-hash
   both copies, so a file that changed since the scan is skipped. When one plan both removes a duplicate and trashes the
   copy it keeps, the review warns about both and applying skips whichever comes second, so one copy always stays.
4. **Trash** moves items to `<root>/.analyze-trash/<plan>/…` (an instant rename on the same disk). It is emptied after
   the retention period (Settings), from **Actions → Trash** or with **Empty trash** on the plan's page; emptying runs in the
   background with its progress (file being deleted, space freed) shown on both pages, and can be stopped. **Undo** restores trashed and moved items, and files replaced with the backup's copy.

## Duplicates

Files are grouped by size; a quick hash (first/middle/last 64 KB) filters candidates, and only colliding files get a full
xxHash128. Hashes are cached and recomputed only for changed files. The dedupe wizard keeps the oldest, newest,
shortest-path, deepest-path, or a copy inside preferred folders, and trashes, deletes or **hard-links** the others
(hard links keep every path working while storing the data once).

**Compare folders → Dedupe…** does this for two whole folders (or a subfolder chosen in the comparison): pick the folder that keeps its files, and
their copies in the other one are trashed, hard-linked or deleted — also those kept under another name, if you like. Files that differ, exist
only there or have no content hash yet stay (**Hash now** reads the missing ones). **Merge** also moves over what only the other folder has,
to another root too, and for files that differ you choose: leave both, the newer, the larger, one folder's version, or keep both. Tick files
in the comparison to do any of this for those only, or to plan another action. **Compare** on a file shows both versions side by side (images,
video, audio, PDF, text or bytes). In a duplicate group, **Keep this** keeps exactly that copy. Like everything else it becomes a plan you review first.

### Extracted archives

Scans list the files inside zip, rar and 7z archives (from their headers, a small read) and look on every root for
folders that hold them — same relative paths and sizes, also when the archive's top folder was not kept, and whatever
else the folder contains. **Duplicates → Extracted archives** lists each archive once — identical copies of it together —
with every folder it was found extracted to under it, and shows:

- **complete** extractions (every file there) and **partial** ones, with the files that are missing or *cut short*
  (smaller than in the archive — an interrupted extraction);
- **Compare with archive** opens a page that sets the archive beside the extracted folder: the archive's folders as a
  tree, each with how much of it is extracted and how many files are missing, cut short, of another size, with another
  CRC32 or *only on disk* (in the archive's folders but not in the archive — added or renamed after extracting), and the
  files of the chosen folder with their size in the archive and size and date on disk (click one to open it);
- **Check against archive**: reads the extracted files and compares each with the CRC32 the archive stores for it, so
  you know the copy is intact without reading the archive; files that differ are listed;
- **Check both sides** also reads every file inside the archive, so you know it can still be extracted before you rely on it;
- plans to remove the archive (complete extractions only) or the extracted copy (only the files that came from the archive);
  what replaces a removed file is checked once more right before it goes;
- **Repair from archive…** on the comparison page: extracts the damaged files again (cut short, another size, or another
  CRC32 once checked) and the missing ones (with any missing folders), into a draft plan for review. Like replacing a
  damaged file with the backup's copy, the damaged file goes to the trash or is kept (as `~name` by default); each file is
  checked against the archive's size and CRC32 before it takes its place, and undo removes the created files and puts the
  damaged ones back. A tar or `.gz` is read once for all the files a plan takes from it. Tick files to replace just those
  with the archive's version, or to trash, move or delete them on disk.

Any file in an archive can be looked at without extracting it, alone or next to the copy on disk: click it in the archive's
listing, or **Compare** on the comparison page. (It is unpacked into the data folder's `members` cache, at most 4 GB.)
**Extract…** on an archive plans extracting all of it, wherever you want.

**Duplicates → Archives sharing files** finds archives with the same files in them, by size and CRC32: packed twice, older
versions, or one inside another. **Compare** shows what each has that the other lacks; when one holds everything the other
does, the contained one can be removed.

tar, tar.gz, .gz, .xz, .zst… have no file index: turn on *Also list tar and compressed files* in **Settings → Archives**
to decompress each one once (CRC32s are computed on the way; there is a size limit). Insights and the Search filter
*Archives* list them too.

## Rules and categories

Rules run top to bottom on every file. Conditions combine with *all*/*any* and can test name, path, extension, MIME type,
kind, size (`100MB`), days since modified/accessed, any parent folder name (`node_modules`) or depth, with operators
equals / contains / starts / ends / glob / regex / one of / greater / less, optionally negated. The first rule that sets
a category wins; tags from all matching rules add up. A category you set by hand (on a file or a whole folder) always
wins; AI only fills gaps.

## AI

**Settings → AI**: base URL, key and model of any OpenAI-compatible server (e.g. `http://ollama:11434/v1` with `qwen2.5`).
By default only paths, names, sizes, types and dates are sent; optionally the first 2 KB of text files.

- **Classify uncategorized** sends the largest unexplained files in batches. Answers above the confidence threshold are
  applied (and cached by content hash); the rest wait in **AI → Review**.
- **Suggest rules** summarizes uncategorized files by extension and folder and asks for reusable rules; each suggestion
  shows how many files it would match before you add it.

## Integrations

Integrations are plugins with their own settings form, sync job, API and page. They label files and folders, and the
labels appear in Browse and Search; click a label to open that integration's page at the title or folder it belongs to.
Turn one on under **Integrations**: enabling it also adds its page to the sidebar, and disabling it hides it again.

| Integration | What it adds |
|---|---|
| **Plex**, **Jellyfin**, **Emby** | Movies, shows and music labelled in Browse; titles ranked by size and watch state (*watched long ago*, *never watched*); media in library folders the server does not know. |
| **Sonarr**, **Radarr**, **Lidarr** | Managed files labelled with quality; **files the app does not track** in its root folders (old upgrades, extras, failed imports); **orphan folders**; **Unmonitor** a title before cleaning it up so it is not downloaded again. |
| **qBittorrent**, **Transmission**, **SABnzbd** | Seeding and downloading items are **protected** — cleanup plans skip them; finished downloads ranked by size and age; files in the download folders the client **no longer knows**; library files **copied instead of hard-linked** (fix them in Duplicates → Dedupe with *hard link*). |
| **Immich**, **PhotoPrism** | Library photos and videos labelled; **copies outside the library** (exports, old backups, phone dumps); files in the library folders that were never indexed. |
| **ANalyze parent** | Which files and folders are **synchronized** to your backup server (when it runs ANalyze too), and which files in synchronized folders are **corrupted** (other size or hash there) or **missing** there — per folder in Browse and on the Backup page. |
| **Docker** | Finds each app's container and turns the volume mounts into path mappings for the integrations above, so `/movies` in Radarr is matched to `/library/movies` here without typing anything. Labels folders that other containers mount. |

### Path mappings

Apps in other containers see the same files under other paths. Each integration tries, in order:

1. mappings you entered,
2. mappings from **Docker**,
3. mappings detected from sample files (name + size),
4. file name + size per file.

A mapping you entered covers everything below its prefix (Docker never overrides part of it); for the same prefix the
last one in the list wins. When ANalyze sees one host folder under two paths (`/mnt/main` mounted at `/mnt/main`, and its
dataset `/mnt/main/media` again at `/mnt/media`), a mapping that leads to the path that is not scanned is followed through
ANalyze's own mounts to the one that is — so `/downloads → /mnt/main/media` works with only `/mnt/media` as a root.

To use Docker, mount the socket read-only and enable **Integrations → Docker**:

```yaml
    volumes:
      - /var/run/docker.sock:/var/run/docker.sock:ro
```

> [!TIP]
> ANalyze only reads the container list (`/containers/json`). For tighter control, point it at a
> [docker-socket-proxy](https://github.com/Tecnativa/docker-socket-proxy) with `CONTAINERS=1` (`tcp://docker-proxy:2375`).

The app's container is found from the integration's URL (container name, compose service or IP), a published port, or
its image name; name it explicitly under *Container per app* (`radarr=radarr-4k`) when several match.

The integration pages show each file three ways: the app's path, the path ANalyze looked at (after the mappings) and the
file it found. Items not found are summed up in the activity log with the reason (e.g. inside a folder on another filesystem).
**Settings → Host paths** (Docker only) tells ANalyze where its folders are on the host (`/library` → `/mnt/media`), so paths
are shown with their host path too; with the Docker integration on, ANalyze's own mounts fill this in automatically.

### Backups between two ANalyze instances

When your NAS is backed up to another NAS and both run ANalyze, the instance being backed up (the *child*) can check its
backup on the other one (the *parent*, the backup server):

1. On the **backup server**, set `ANalyze__ApiToken` (and `ANalyze__Password` if the port is reachable by others).
2. On **both**, turn on **Settings → Integrity & backups → Hash every file** (and, to catch bit rot, *Re-verify hashes
   after N days*). Without hashes, corrupted files are found by size only.
3. On the **child**, open **Integrations → ANalyze parent**: the backup server's URL (`http://backup-nas:8080`), its token,
   and path mappings when the backup lives under another path there (`/backup/nas1` → `/library`; leave empty to detect
   it from sample files, or press **Suggest**). **Test**, enable, **Sync now**.

How it decides:

- a **file is synchronized** when the backup has a file at the same path;
- a **folder is synchronized** when at least 80% of what is directly inside it (files and sub-folders, by count) is
  synchronized, or when it is identical to the backup's folder (so an empty folder that exists empty on the backup counts too); an empty folder that is not synchronized (only empty folders
  below it, missing or different on the backup) is left out of its parent's share, so it does not make the parent look less synchronized;
- in a synchronized folder, a file is **corrupted** when the backup's copy has another size or content hash, and
  **missing** when the backup does not have it. Files outside synchronized folders are just *not synchronized*.

The **Backup** page shows how much is on the backup, corrupted and missing files, and a folder view with each folder's
share; Browse labels every folder (*Synced*, *Not synced · 40%*) and each corrupted or missing file. The comparison runs
after each scan of the child; the backup server only answers read-only requests (unless it accepts files, below), also while it scans. Downloading the
backup server's file list doesn't wait for a scan on the child, and doesn't hold one up either.

Hashing a large library takes a long time, so the comparison doesn't wait for it: it compares sizes where a hash is
still missing and uses each hash as soon as it exists. Files hashed on the child are checked against the backup batch
by batch, and every 15 minutes the child fetches the hashes the backup server computed since then (backup server
0.1.10 or newer).

**What happened?** Next to each corrupted file, this button reads both copies completely, the child's here and the
backup server's there, at the same time. No file content crosses the network, only a hash per block. It then tells you
how they differ and which copy is likely the bad one:

| Verdict | Meaning |
|---|---|
| Identical now | Same content: an index was out of date (rescan) |
| Cut off / Grew since the backup | One copy is exactly the start of the other: an interrupted copy, or data appended later (the newer one is longer) |
| Zeros instead of data | Where they differ, one copy holds only zeros: a copy that stopped while writing, or lost data |
| Silent corruption | A few blocks differ although size and date are the same: bit rot, a failing disk or RAM. If either instance had noticed the change while re-verifying, that copy is named |
| Header / tags changed, End changed, Middle changed | The rest is identical, also when the size changed (e.g. a tagger rewrote audio or video metadata) |
| Edited / Different file | Scattered changes, or nothing in common (replaced, re-encoded, downloaded again); the newer copy is named |

The page also shows sizes, dates, the type each copy looks like, the first bytes, zero areas, and a bar of where the
differences are. Both sides read one file at a time. The backup server must run 0.1.12 or newer.

**Compare with backup** is a tab in the file panel, for every file the backup has. It shows both copies side by side,
streamed from the backup server through this instance:
- images: side by side, *Flip* (both at the same place, click or auto-switch), or *Difference* (changed pixels in red)
- video and audio: linked playback (play, pause, seek and speed follow each other); you hear one copy, which you pick
- PDFs: side by side
- text: a line diff
- any file, under *Bytes*: both hex dumps with differing bytes marked, next/previous difference, and shortcuts to the
  ranges *What happened?* found

The file panel also has **‹ ›** buttons (and the ← → keys) to step through the files of the list it was opened from.

**Replace with the backup's copy** repairs damaged files: *Replace all with the backup's copy…* on the Backup page's
*Corrupted* tab, the link next to a corrupted file in the file panel, or the action of that name in **Clean up…** (for a
selection, a search such as *Possibly corrupted*, or folders, which stand for the damaged files inside them). It is a plan
like any other: each file's copy is downloaded from the backup server next to it and checked against the backup's size
and content hash, keeps the owner, permissions and date of the file it replaces, and the damaged file goes to the trash
— or, with *Keep the local file as* `{relDir}/~{name}` (any path template), is kept next to it "just in case" — so
**Undo** puts it back. Files that are not damaged, identical or not on the backup are listed but left out. Damaged files
can get any other action too (*Another action for all…*, or *another action…* in the file panel).

**Only on the backup** lists files the backup still has that are gone here; tick them to plan bringing them back. **Send … to
the backup** on the *Missing* tab copies files the backup lacks to it, once *Settings → Integrity & backups → Accept files from
other ANalyze instances* is on there (off by default). The backup server only adds files, checked against their content hash; it
never replaces or deletes one.

**Not a backup of this**: when the comparison matched folders that are not backups of each other (a wrong detected
mapping, or a backed-up folder that only looks alike), press *Not a backup of this* next to the backed-up folder, the
folder in the folder view, or *Wrong match* next to a detected mapping. The pair is stored with the integration
(*Not backups of each other* on the Integrations page, where it can be removed) and nothing below one folder is ever
compared with anything below the other; the comparison runs again at once.

### Plex

**Integrations → Plex**: server URL, `X-Plex-Token`, enable, **Sync now** (and after every scan if enabled).

- Browse shows which folders are Plex libraries and which files/folders are a movie, show, season, album or track (with
  watched state and a link to Plex Web).
- The **Plex** page ranks movies, shows and artists by size, filters *watched long ago*, *never watched*, *several
  versions* and *files not found*, lists media files inside library folders that Plex does not know, and turns any
  title into a cleanup plan.
- **Plex in another container** usually sees the same files under different paths (`/data/movies` vs `/library/Movies`).
  Leave *Path mappings* empty to let ANalyze detect them from sample files, press **Suggest from files**, or add them by
  hand. Files that still don't match are found by name and size.

Environment seeding example (works the same for every integration id: `sonarr`, `qbittorrent`, `docker`, …):

```bash
ANalyze__Integrations__plex__Enabled=true
ANalyze__Integrations__plex__url=http://192.168.1.10:32400
ANalyze__Integrations__plex__token=xxxxxxxx
ANalyze__Integrations__plex__mappings=/data/movies=/library/Movies;/data/tv=/library/TV
```

## Development

```bash
dotnet build                                   # backend (warnings are errors)
dotnet test tests/ANalyze.Tests                # unit + integration tests (temp folders, real SQLite)
ANALYZE_TEST_POSTGRES="Host=127.0.0.1;Username=postgres;Password=…" dotnet test tests/ANalyze.Tests   # the same against PostgreSQL
cd src/ANalyze.Web/ClientApp && npm ci && npm run typecheck && npm run lint && npm run build
docker compose -f docker-compose.dev.yml up --build
```

To try a branch before it is merged, tag it for a development build. The same command again moves the tag to a newer commit:

```bash
git tag -f "v$(cat VERSION)-dev" && git push -f origin "v$(cat VERSION)-dev"
```

It publishes the images `jncchds/analyze:latest-dev` and `:<VERSION>-dev`, and the desktop apps as a draft release `v<VERSION>-dev` (visible only to
those who can write to the repository). `latest` and the real releases stay as they are. Running the workflow by hand on a branch does the same.
Use a separate data folder to try one: it may change the database in a way the released version cannot read.

Front-end hot reload: `npm run dev` in `ClientApp` proxies `/api` and `/hubs` to `http://127.0.0.1:5199`.
The design and its rules are described in [AGENTS.md](AGENTS.md); changes per version are in [RELEASE_NOTES.md](RELEASE_NOTES.md).

## Credits

**ANalyze by CHDS** — created and maintained by [CHDS](https://github.com/jncchds), built together with
[Claude](https://claude.com/claude-code) by Anthropic.

Licensed under the [GNU GPL v3](LICENSE).

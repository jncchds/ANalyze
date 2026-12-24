# Release Notes

## v0.1.18 — 2026-12-25

- fix: with a root selected, "Wasted space" on Duplicates (the total, each group and the order) counts only what removing copies in that root can free; it also counted the copies in other roots
- fix: "Free space" on the Overview adds up the disks of all roots, each disk or ZFS pool once, instead of showing the first root's
- fix: the folder size history no longer grows forever: every scan of the last week is kept, then one per day, and after three months one per week

## v0.1.17 — 2026-12-24

- feat: Search looks for the name while you type; a search you typed past is stopped, on the server too
- feat: other orders and further pages of a search come from memory instead of reading the whole index again, and more results load by themselves when you scroll to the end
- feat: Duplicates opens without waiting for a recount (it follows by itself), also after a restart; pages of a filtered list come from memory, and the next page is fetched when the pointer is on the button
- feat: a duplicate group shows its first 8 copies and "Show all" for the rest, so small files with thousands of copies no longer slow the page down
- feat: "Compare folders" can deduplicate the two folders: choose which one keeps its files, and their copies in the other (or in one subfolder) are trashed, hard-linked or deleted through a plan you review, or merge them: the files only the other folder has also move into the kept one; files that differ or are not hashed yet stay
- fix: Duplicates could wait 5 seconds after a scan and still show the old list
- fix: "Similar folders" could take minutes when one file had thousands of copies
- fix: file names in "Compare folders" and "Compare with archive" are no longer cut to a few letters
- fix: the filter boxes on the Search page could appear several times
- fix: every job in the sidebar's Activity can be stopped on its own with its ✕ — a scan, processing, a plan being applied, emptying the trash, an integration sync, applying rules and an AI run; before, the only button stopped the scan and the processing together, a plan or the trash could only be stopped from their own pages, and integration syncs and applying rules could not be stopped at all. "Stop all" stops everything listed once more than one job runs or waits
- fix: applying rules shows as its own job ("Applying rules") instead of taking the scan's place in the sidebar, and pressing it again while it runs is refused instead of starting a second pass
- feat: Duplicates → Similar folders says how alike each pair is ("92% alike": shared bytes of the larger folder's own files) with each folder's file count and size, sorts by most shared space or most alike, and filters to pairs at least half the same, near copies (90%+) or the same files
- fix: Similar folders no longer counts a file twice when the other folder holds several copies of it
- feat: "Repair from archive…" on an extracted archive's comparison page extracts files again from the archive into a draft plan: damaged copies (cut short, another size, or another CRC32 after "Check against archive") and missing files (with any missing folders). Like replacing damaged files with the backup's copy, the damaged file goes to the trash or is kept (as `~name` by default, any path template); every file is checked against the archive's size and CRC32 before it takes its place, and undo removes the created files and puts the damaged ones back. A tar or .gz is decompressed once for all the files a plan takes from it
- feat: a move that overwrites (policy "Overwrite") keeps the file it replaces, renamed as `{relDir}/~{name}` by default (any path template, " (2)" when the name is taken), instead of losing it; "Overwrite it: the old file is lost" is still a choice. The review shows where the old file goes, and undo moves the item back and returns the old file to its place
- feat: files inside archives can be opened without extracting them, and compared side by side with the copy on disk (images, video, audio, PDF, text, bytes); so can any two files of "Compare folders" and of two archives
- feat: files can be ticked in "Compare folders" and "Compare with archive": replace just those with the archive's version (keeping the old ones if you like), dedupe or merge just those, or trash, move or delete them
- feat: "Compare folders" lets you choose the version to keep where files differ (newer, larger, one folder's, or both), merges folders on different roots, and "Hash now" reads files that are only known to have the same size
- feat: Duplicates → Archives sharing files finds archives holding the same files, compares two of them, and removes one that another contains
- feat: "Extract…" on an archive plans extracting all of it to a folder you choose; "Repair…" is also in the list of extracted archives, and copies can be deleted instead of trashed
- feat: "Check both sides" (or "Test" on an archive) reads every file inside the archive too, so you know it can still be extracted
- feat: "Keep this" on a copy in a duplicate group keeps exactly that one; similar folders can be deduped without opening the comparison
- feat: the Backup page lists files that are only on the backup and restores them, acts on several ticked files, and sends missing files to the backup when that instance accepts them (new setting, off by default)
- fix: removing an extracted copy no longer takes files whose CRC32 check failed, and right before a file is removed its counterpart is checked: the archive must really give it back, or the extracted files must match
- fix: a plan can no longer remove both an archive and its extracted files; the review warns, and the second one is skipped
- feat: development builds of a branch: the tag `v<VERSION>-dev` publishes the images `latest-dev` and `<VERSION>-dev` and a draft release with the desktop apps

## v0.1.16 — 2026-12-23

- feat: search is much faster on large indexes: the first page comes straight from the size or date index or from one read of the table, "Load more" no longer counts all matches again, and the last results stay on screen while a changed filter or sort loads
- feat: Duplicates and "Similar folders" are kept in memory between visits, so other pages and orders open at once; Insights are counted in one pass over the index instead of about twenty
- feat: the sidebar no longer waits for the reclaimable space after a restart ("Calculating…" meanwhile), and Overview, Insights and reclaimable space start with their last values
- fix: a scan no longer stores the hashes of every duplicate again (and has the backup comparison check them again) when nothing changed; only sizes with a file not hashed yet are looked at
- feat: scans apply the rules only to new and changed files (and those that reach the age of a "modified days" rule); all files are done again when the rules change
- fix: while a scan runs the page no longer reads the open folder, hex view, metadata or archive from the disk again every 10 seconds; only folders and their sizes are refreshed, and nothing in a hidden tab
- feat: folder lists load 1,000 items at a time and keep the rows while another order loads; the chart library is only loaded for the map view, so the Overview opens faster
- fix: thumbnails made before are shown without touching the original file, so its disk can stay asleep
- fix: the log no longer gets four lines for every web request (`Serilog__MinimumLevel__Override__Microsoft.AspNetCore=Information` brings them back)

## v0.1.15 — 2026-11-23

- feat: emptying a plan's trash runs in the background and shows its progress like applying a plan: the file being deleted, space freed of the bin's size and files deleted, with Stop — on the plan's page (new "Empty trash" button), in Actions → Trash (each bin, "Waiting…" while queued) and in the sidebar's Activity; apply, undo and delete wait while a plan's trash is being emptied
- feat: the file panel opens on Hex, now its first tab, so an image or video is loaded only when Preview is clicked; for an empty file Hex says "Empty file." and Preview is disabled
- fix: filter boxes (Duplicates, Extracted archives, a plan's paths, Rules, Plex, the item integrations, Backup files) wait until typing pauses before filtering, and keep the last results on screen while the new ones load, so typing no longer freezes the page or loses the focus
- feat: "identical" always says what it rests on: the file panel shows the content hash (or that it was not calculated, so copies are not known) and "N identical copies · same content hash"; Backup says "same size and same content hash", "another content hash" or which side has not calculated it (then only the size was compared); Extracted archives says "same content hash …" for copies of an archive (or that it was not calculated), and each extracted file says "same size, same CRC32", "CRC32 not checked" or "no CRC32 in the archive"
- feat: "Compare with archive" on a partial extraction (also "Compare…" on complete ones) opens its own page: the archive's folders as a tree with how much of each is extracted and what went wrong there, and the files of the chosen folder side by side — size in the archive, size and date on disk, status — filtered by missing, cut short, other size, CRC32 differs, extracted or "only on disk" (files in the archive's folders that the archive does not have); a disk file opens in the file panel, and the page has the check, remove and open buttons
- feat: Duplicates → "Compare folders" on a group (and "Compare" on a similar-folder pair) opens the folders two copies are in, compared file by file with the archive comparison's view: same content, only in A, only in B, other size or other content, per folder in a tree; a file found only on one side names the path in the other folder with the same content (moved or renamed). "↑ One level up" compares the parent folders, "⇄ Swap" turns A and B round, and for a group of three or more copies each side can be switched to another copy's folder

## v0.1.14 — 2026-11-20

- feat: Extracted archives groups by archive: an archive found extracted in several folders is listed once, with each folder under it (its own state, check and "Remove this copy…"), plus "Check all" and one "Remove archive…"; pages, totals and the counters at the top count archives, not archive/folder pairs
- feat: identical copies of an archive (same content) are one group in Extracted archives, each folder listed once; "Remove all N archives…" plans every copy
- feat: Settings → Duplicates & safety → "Plan buttons add to": a new draft plan (default) or the draft plan changed last, for every plan button and dialog — Clean up…, the dedupe wizard (also "Dedupe all duplicates") and the Extracted archives buttons; a file the plan already has gets the new action. Replaces the per-tab memory of the last plan used
- feat: the dedupe wizard can add to an existing draft plan
- feat: a plan that removes a duplicate and also trashes or deletes the copy it keeps (or a folder holding it) warns about both items in the review, and applying skips whichever runs second, so one copy always stays

## v0.1.13 — 2026-11-16

- fix: backup sync: an empty folder that is missing (or different) on the backup no longer lowers its parent folder's synchronized share; one that exists empty on the backup still counts as synchronized
- fix: folder lists no longer overlap rows when a file or folder has many integration labels: they stay on one line, the first two are shown and the rest collapse into a "+N" pill (hover lists them); on phones only a count is shown, the file count is hidden and "not scanned: other filesystem" is shortened, so the name keeps its room

## v0.1.12 — 2026-11-14

- feat: choose where the index is stored: SQLite (default, as before) or PostgreSQL (`ANalyze__Database__Provider=postgres` and `ANalyze__Database__ConnectionString`; `docker-compose.postgres.yml` adds a PostgreSQL 17 container). Settings → Roots shows which one is in use
- feat: move an existing SQLite index to PostgreSQL with everything in it (scans, hashes, rules, plans, settings): automatically at startup with `ANalyze__Database__ImportFrom=/data/analyze.db` while the PostgreSQL database has never been scanned, or once with `--import-sqlite /data/analyze.db` (`--force` replaces a database that already has scans)
- feat: add a selection to an existing draft plan from the Clean up… dialog, next to creating a new one (the last plan used is preselected); a file the plan already has gets the new action
- feat: planning from the file panel keeps the panel open, so damaged files can be compared and planned one by one (‹ › or ← →); the panel shows which draft plan has the file and its planned action, with Change…
- feat: "Replace with the backup's copy" can keep the local file instead of trashing it, as `{relDir}/~{name}` by default (any path template; the choice is remembered); undo puts it back
- feat: damaged files can get any action, not just the backup's copy: "Another action for all…" on the Backup page's Corrupted tab, "another action…" in the file panel
- feat: change the action of a plan item, or of every item shown, on the plan's review page; "Show" opens each item's file in Browse
- feat: "Not a backup of this" on the Backup page (backed-up folders, the folder view, "Wrong match" on detected mappings): the folders are never matched again (listed as "Not backups of each other" in the integration's settings) and the comparison runs again

- feat: "Replace with the backup's copy" repairs damaged files from the backup server: on the Backup page's Corrupted tab (all of them), next to a corrupted file in the file panel, or as an action in Clean up… (selections, searches, folders). Each copy is downloaded next to the file and checked against the backup's size and content hash, keeps the owner, permissions and date of the file it replaces, and the damaged file goes to the trash, so the plan can be undone
- feat: every view has its own URL, so the browser's Back and Forward buttons work everywhere: tabs, filters, sorting, pages, the map/list view, opened titles and dialogs (cleanup, dedupe, rule/category/template editors), the file panel with its tab, the Backup folder you are in and opened comparisons. Back closes a dialog or the file panel instead of leaving the page, and a reload or bookmark reopens the same view
- feat: "What happened?" on corrupted backup files: both instances read their copy (only block hashes cross the network, new parent endpoint `GET /backup/probe`) and the Backup page explains the difference — identical now (outdated index), cut off or grown, zeros instead of data, silent corruption (naming the side that noticed it), header/tags or end rewritten, edited in place, or a different file — with sizes, dates, detected types, first bytes and a bar of where the copies differ
- feat: "Compare with backup" tab in the file panel for files on the backup: both copies side by side — images (side by side, flip, pixel difference), video and audio with linked playback, PDFs, a line diff for text, and a byte view with differences marked and next/previous difference (new parent endpoint `GET /backup/content`)
- feat: previous/next buttons (and ← → keys) in the file panel step through the files of the list it was opened from
- fix: the Docker image build no longer fails with "Unable to locate package fontconfig" when the Ubuntu mirror cannot be reached for a moment (seen in the arm64 build): fetching the package lists now fails loudly and is retried up to 5 times
- fix: the arm64 Docker image is built on a native arm64 runner instead of under emulation, where its package downloads could not resolve the Ubuntu mirror; both images are then joined under the usual tags

## v0.1.11 — 2026-11-06

- fix: `GET /backup/info` answers at once, also while the backup server scans: file counts and sizes come from each root's folder totals instead of counting every file (the hash count is no longer sent; "Test connection" no longer shows it)
- fix: the backup hash feed (`GET /backup/hashes`) seeks to its cursor instead of reading each root's hashes from the start on every page
- fix: a backup sync downloads the backup server's file list without locking the index, so it no longer waits for a scan's walk here nor holds the next scan up; only the comparison and the writes take the lock
- fix: Overview, Insights and the sidebar stay usable while a scan loads the disks: they show their last numbers at once and recompute in the background (one at a time, at most once a minute), then refresh on screen; the 10-second live refresh no longer cancels and resends slow requests
- fix: Overview and the reclaimable-space counter read the index front to back instead of fetching every file in index order (several times faster on spinning or busy disks), and the overview's breakdowns come from one pass instead of six

## v0.1.10 — 2026-10-30

- feat: scans hold the index to themselves only while they walk the folders: file types, categories, archives, hashing, duplicates and re-verification follow in the background ("Processing"), next to integration syncs, rule apply and the AI, and step aside between batches whenever the next scan, a plan or ignored-folder pruning needs the index, then carry on; integrations re-sync right after the walk, the AI runs once types are known, and unfinished hashing resumes after a restart
- feat: backup comparison no longer waits for hashes: the parent's hashes are kept, files hashed here are checked against the backup batch by batch, and every 15 minutes the child reads the hashes the backup server computed since the last sync (new hash feed `GET /backup/hashes`)
- feat: background priority also watches the disks: while other work keeps the roots' disks more than half busy, hashing and the other background work wait
- fix: lowering thread priority no longer reports a failure when a thread ends meanwhile
- feat: desktop app for Windows on ARM (`win-arm64` installer and zip); the macOS app is Apple Silicon only (no more Intel build)

## v0.1.9 — 2026-10-29

- feat: extracted archives: scans list zip, rar and 7z archives (and, when enabled, tar/tar.gz/.gz/.xz/.zst by decompressing them once) and find, on all roots, the folders that hold their files — with the same paths and sizes, even when the archive's top folder was dropped and when the folder holds other files too. Duplicates → Extracted archives shows complete and partial extractions (missing files, files cut short), checks the extracted files against the CRC32s stored in the archive without reading the archive, and creates plans to remove the archive or the extracted copy; insights and the search filter "extracted" list them
- feat: ignoring a folder (Browse or the ignore list in Settings) removes it from the index at once, so its files leave duplicates, search and insights without waiting for the next scan
- feat: priority setting: full speed, or background mode (low CPU priority, idle disk priority and one worker thread) so the server's other services come first

## v0.1.8 — 2026-10-29

- fix: scans no longer seem stuck on "categorizing" for many minutes on large libraries: the duplicate search (and "hash all files") now shows its step at once, finds files of equal size from an index instead of reading every file record in size order (one random disk read per file), and does that search once instead of twice; the database gets two new indexes on first start
- feat: Browse opens folders that are not scanned yet (or ignored), as deep as they go: their files and subfolders are read live from the disk, with a path back up and Ignore on every item
- feat: the Docker Hub page shows the README (links point to GitHub, plus a link to the repository), updated with every image built from main; the README got a clearer layout

## v0.1.7 — 2026-10-29

- fix: path mappings follow ANalyze's own mounts: when one host folder is visible under two paths (e.g. /mnt/main and its ZFS dataset /mnt/main/media mounted again at /mnt/media), an app path that leads to /mnt/main/media/… finds the file under whichever path is scanned — for Docker mappings, manual mappings that point at a host path, and subfolders
- fix: a manual mapping now covers its whole prefix: Docker's mappings never override any part of it (e.g. a Docker /downloads/movies no longer beats a manual /downloads), and for the same prefix the mapping added last wins
- fix: integration syncs wait for a running scan, plan, AI run or another sync and run one after the other (shown as "Queued"), instead of fighting over the database; settings saves take effect at once and are written to the database as soon as the running job has finished
- feat: Browse compares a folder with the disk: files and folders that are there but not scanned yet, or ignored, are listed with buttons to scan the folder or ignore/stop ignoring them; "Ignore this folder" and "Scan this folder" in the header
- feat: other filesystems can be chosen one by one: with "Descend into other filesystems" off, "Other filesystems to enter" (Settings) or "Enter this filesystem" (Browse) scans just those datasets — no need to mount a dataset separately to scan it
- feat: ignore patterns accept full paths (/mnt/main/backups)
- feat: scan a single root from the sidebar ("Scan <root>" next to "Scan all") or from the roots list in Settings

## v0.1.6 — 2026-10-29

- feat: Activity log page — what ANalyze is doing step by step: each scan phase with counts and times, folders it skipped and why, unreadable files, integration syncs (mappings used, items not found and why), plans and AI runs; follows live, filters by level, area and text. Kept in memory (last 20,000 lines); the log files keep the full history
- feat: hovering a scan or sync step (walking, detecting, hashing…) explains what it does
- feat: integration pages show the app's path, where ANalyze looked for it and the file it found; with host paths (Settings, or ANalyze's own Docker mounts) the host path is shown too, also in file details and roots
- fix: folders on another filesystem (separate disk, share, dataset, subvolume) below a root are scanned by default; when that setting is off they are marked "not scanned" in Browse and logged, instead of silently looking empty and hiding files from integrations
- fix: scans store their results at least every 2 seconds and hashes of big files as they come, and open pages refresh while a scan runs, so folders no longer look empty until the scan ends
- fix: the GitHub release step no longer fails on Docker's build record artifact

## v0.1.5 — 2026-10-28

- feat: desktop app for Windows, macOS and Linux (Electron, server bundled): pick folders to analyze with the system folder picker, add or remove them in Settings; built by the same CI pipeline as the Docker image and published as the GitHub release for each version (from VERSION, no tag needed)
- fix: root and path checks work with Windows paths, and ffmpeg is found on Windows

## v0.1.4 — 2026-10-28

- feat: "ANalyze parent" integration links two ANalyze instances when one NAS is backed up to another: shows which files and folders are synchronized to the backup server (a folder counts at 80% of its direct content, or when identical) and which files in synchronized folders are corrupted (other size or hash there) or missing there — per folder in Browse and on a Backup page
- feat: optional hashing of every file and periodic re-verification that flags files whose content changed while size and date stayed the same (possible corruption) — new insight, search filter and a notice in the file details
- feat: integration labels in Browse, Search and the file details are clickable: they open the integration's page at that title (Plex, Jellyfin, *arr, download clients, photos) or folder (backup)
- fix: with every file hashed, "Has duplicates" search and dedupe plans still only consider files that have another copy

## v0.1.3 — 2026-10-28

- fix: folders no longer show 0 bytes during a first scan (running totals) or after a scan that stopped or failed (sizes are recomputed)
- fix: a folder on another filesystem that is not scanned drops entries left from an earlier scan instead of showing them under a 0-byte folder
- fix: previews work as soon as a file is found: the file type comes from the extension right away instead of only after the whole scan

## v0.1.2 — 2026-10-28

- fix: the Docker image build includes RELEASE_NOTES.md (the 0.1.1 image failed to build)

## v0.1.1 — 2026-10-28

- feat: release notes page in the UI (linked from the version pill, which marks versions you haven't read yet)
- feat: "ANalyze by CHDS" title and credits to CHDS and Claude
- feat: Sonarr, Radarr and Lidarr integrations — managed files labelled, files and folders they don't track, unmonitor before cleanup
- feat: qBittorrent, Transmission and SABnzbd integrations — seeding/downloading files are protected from cleanup plans, finished downloads, orphans in download folders, copies that should be hard links
- feat: Jellyfin and Emby integrations — titles by size and watch state, media the server doesn't know
- feat: Immich and PhotoPrism integrations — copies of library photos elsewhere on disk, files never indexed
- feat: Docker integration — finds each app's container and turns its volume mounts into path mappings automatically (also used by Plex)
- feat: disabled integrations collapse on the Integrations page; enabling one adds its page to the sidebar
- fix: every build of main publishes the `latest` Docker image tag

## v0.1.0 — 2026-10-28

- feat: incremental scanner (statx metadata, inode-aware, cross-filesystem guard, ignore globs, scheduled and per-folder rescans) storing everything in SQLite
- feat: overview with size by category, type, extension, age and file size, largest files and heaviest folders; folder browser with list and treemap
- feat: search across all files by name, path, category, type, extension, tag, size, age, folder name, duplicates, hard links, sparse files and broken links
- feat: 19 built-in categories and ~35 built-in rules (media, documents, dev junk, caches, incomplete downloads, NAS/OS metadata, backups, logs, screenshots, copies…), fully editable with live preview, import and export
- feat: duplicate finder (size → quick hash → xxHash128, hard links recognized), similar-folder pairs and a dedupe wizard (keep oldest/newest/shortest/deepest/preferred folder; trash, delete or hard-link the rest)
- feat: insights for reclaimable space and growth since the previous scan
- feat: previews for images, video, audio, PDF, text/code, Markdown, archives, metadata and a hex viewer
- feat: plan → review → apply actions (trash, move with path templates, delete, hard link) with per-item verification, trash with retention, and undo
- feat: optional OpenAI-compatible AI to classify uncategorized files and suggest rules
- feat: integration plugin framework with Plex as the first plugin (labels in the browser, titles ranked by size and watch state, automatic path-mapping detection)
- feat: optional password and API token, read-only mode, Docker image running as root with owner-preserving writes

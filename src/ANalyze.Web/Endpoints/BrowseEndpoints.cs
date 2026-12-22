using ANalyze.Domain;
using ANalyze.Infrastructure;
using ANalyze.Infrastructure.Data;
using ANalyze.Infrastructure.Jobs;
using ANalyze.Infrastructure.Roots;
using ANalyze.Infrastructure.Settings;
using ANalyze.Scanner;
using ANalyze.Web.Api;
using ANalyze.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace ANalyze.Web.Endpoints;

public static class BrowseEndpoints
{
    public sealed record TreeNode(long Id, string Name, long Size, bool IsDir, int? CategoryId, long Files, List<TreeNode>? Children, bool Other = false);

    public sealed record CategoryBody(int? CategoryId);

    public sealed record IgnoreBody(int RootId, string RelPath, bool Ignore = true);

    public static void MapBrowseEndpoints(this RouteGroupBuilder api)
    {
        // Totals and breakdowns for everything, one root, or one folder.
        api.MapGet("/overview", async (int? rootId, string? path, DbSetup database, Caches caches) =>
            string.IsNullOrEmpty(path)
                ? await caches.JsonAsync($"overview:{rootId}", () => Task.FromResult(Overview(database, rootId, null)))
                : await caches.GetAsync($"overview:{rootId}:{path}", () => Task.FromResult(Overview(database, rootId, path))));

        api.MapGet("/entries/{id:long}", async (long id, AnalyzeDbContext db, RootRegistry roots, CancellationToken ct) =>
        {
            var e = await db.Entries.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (e is null)
            {
                return Results.NotFound();
            }

            var crumbs = new List<object>();
            var root = roots.Get(e.RootId);
            var parts = e.RelPath.Length == 0 ? [] : e.RelPath.Split('/');
            var paths = Enumerable.Range(0, parts.Length + 1).Select(i => string.Join('/', parts.Take(i))).ToList();
            var ancestors = await db.Entries.AsNoTracking().Where(x => x.RootId == e.RootId && paths.Contains(x.RelPath))
                .Select(x => new { x.Id, x.Name, x.RelPath }).ToListAsync(ct);
            foreach (var a in ancestors.OrderBy(a => a.RelPath.Length))
            {
                crumbs.Add(new { a.Id, Name = a.RelPath.Length == 0 ? root?.Name ?? a.Name : a.Name });
            }

            var copies = e.FullHash is null ? 0 : await db.Entries.CountAsync(x => x.FullHash == e.FullHash && x.Id != e.Id, ct);
            var ai = await db.AiResults.AsNoTracking().Where(r => r.EntryId == id).OrderByDescending(r => r.Id).FirstOrDefaultAsync(ct);
            // How this file compares with the parent ANalyze, when this instance is its backup.
            var backup = await db.BackupFiles.AsNoTracking().Where(b => b.EntryId == id).FirstOrDefaultAsync(ct);
            // Draft plans that already have this entry, with the action they plan for it.
            var planned = await (from i in db.ActionItems.AsNoTracking()
                                 join p in db.ActionPlans.AsNoTracking() on i.PlanId equals p.Id
                                 where i.EntryId == id && p.Status == PlanStatus.Draft
                                 orderby p.Id descending
                                 select new { planId = p.Id, planName = p.Name, itemId = i.Id, op = i.Op, i.Included, i.TargetPath, i.KeepPath, i.Warning })
                .Take(10).ToListAsync(ct);
            return Results.Ok(new
            {
                entry = EntryDto.From(e),
                root = root is null ? null : new { root.Id, root.Name, root.Path, root.ReadOnly },
                fullPath = root is null ? null : RootRegistry.Combine(root.Path, e.RelPath),
                breadcrumbs = crumbs,
                copies,
                linkTarget = e.LinkTarget,
                ai = ai is null ? null : new { ai.Id, ai.Category, ai.Tags, ai.Confidence, ai.Reason, ai.Applied, ai.Model },
                backup = backup is null ? null : new
                {
                    backup.State, backup.IsDir, backup.ParentSize, backup.Verified, backup.Children, backup.SyncedChildren,
                    HashCheck = backup.IsDir ? null : ANalyze.Integrations.Backup.BackupSync.HashCheck(e.FullHash, backup.ParentHash),
                },
                annotations = (await AnnotationsFor(db, [id], ct)).GetValueOrDefault(id) ?? [],
                planned,
            });
        });

        api.MapGet("/entries/{id:long}/children", async (long id, string? sort, bool? asc, int? offset, int? limit, AnalyzeDbContext db, CancellationToken ct) =>
        {
            var q = db.Entries.AsNoTracking().Where(e => e.ParentId == id);
            var total = await q.CountAsync(ct);
            var desc = asc != true;
            q = (sort ?? "size") switch
            {
                "name" => desc ? q.OrderByDescending(e => e.IsDir).ThenByDescending(e => e.Name) : q.OrderByDescending(e => e.IsDir).ThenBy(e => e.Name),
                "mtime" => desc ? q.OrderByDescending(e => e.MTime) : q.OrderBy(e => e.MTime),
                "files" => desc ? q.OrderByDescending(e => e.FileCount) : q.OrderBy(e => e.FileCount),
                "kind" => desc ? q.OrderByDescending(e => e.Kind).ThenByDescending(e => e.TotalSize) : q.OrderBy(e => e.Kind).ThenByDescending(e => e.TotalSize),
                _ => desc ? q.OrderByDescending(e => e.TotalSize) : q.OrderBy(e => e.TotalSize),
            };
            // The id last: pages of equal sizes or dates must not overlap.
            var items = await ((IOrderedQueryable<Entry>)q).ThenBy(e => e.Id).Skip(Math.Max(0, offset ?? 0)).Take(Math.Clamp(limit ?? 500, 1, 5000)).ToListAsync(ct);
            var ids = items.Select(i => i.Id).ToList();
            var notes = await AnnotationsFor(db, ids, ct);
            return new { items = items.Select(EntryDto.From).ToList(), total, annotations = notes };
        });

        // The folder as it is on disk now, compared with the index: what is there but not indexed (new since the last scan,
        // ignored, or never entered) and how many indexed children are gone. Only names and lstat data, never content.
        // `sub` lists a folder further down that is not in the index (a path below this folder, e.g. "new/2024"): all of it is unindexed.
        api.MapGet("/entries/{id:long}/disk", async (long id, string? sub, AnalyzeDbContext db, RootRegistry roots, SettingsStore settings, CancellationToken ct) =>
        {
            var e = await db.Entries.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.IsDir, ct);
            sub = sub?.Trim('/') ?? "";
            if (e is null || roots.Get(e.RootId) is not { } root || sub.Split('/').Any(p => p is ".." or "."))
            {
                return Results.NotFound();
            }

            var baseRel = sub.Length == 0 ? e.RelPath : e.RelPath.Length == 0 ? sub : e.RelPath + "/" + sub;
            var baseDepth = e.Depth + (sub.Length == 0 ? 0 : sub.Split('/').Length);
            string dir;
            List<string> names;
            try
            {
                dir = roots.ResolveForRead(e.RootId, baseRel);
                names = Directory.EnumerateFileSystemEntries(dir, "*", new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0 })
                    .Select(Path.GetFileName).OfType<string>().ToList();
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException)
            {
                return Results.Ok(new { readable = false, error = x.Message, items = Array.Empty<object>(), gone = 0, truncated = false });
            }

            var known = sub.Length > 0
                ? new HashSet<string>(StringComparer.Ordinal)
                : (await db.Entries.AsNoTracking().Where(x => x.ParentId == id).Select(x => x.Name).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            var ignore = new IgnoreMatcher(settings.Current.IgnorePatterns, root.Path);
            var onDisk = names.ToHashSet(StringComparer.Ordinal);
            const int max = 2000;
            var extra = names.Where(n => !known.Contains(n)).Order(StringComparer.OrdinalIgnoreCase).ToList();
            var items = extra.Take(max).Select(n =>
            {
                var rel = baseRel.Length == 0 ? n : baseRel + "/" + n;
                var st = Native.LStat(Path.Combine(dir, n));
                return new
                {
                    name = n,
                    relPath = rel,
                    fullPath = RootRegistry.Combine(root.Path, rel),
                    isDir = st.IsDir,
                    isSymlink = st.IsSymlink,
                    size = st.IsDir ? 0 : st.Size,
                    mTime = st.MTime,
                    ignored = ignore.IsIgnored(rel, n, baseDepth + 1),
                };
            }).ToList();
            return Results.Ok(new { readable = true, error = (string?)null, items, gone = known.Count(k => !onDisk.Contains(k)), truncated = extra.Count > max });
        });

        // Adds or removes the full path of a folder or file in the ignore list (settings). Ignoring also queues a prune job that drops it
        // from the index right away (so it leaves duplicates, search and insights); un-ignoring needs a scan of its folder to bring it back.
        api.MapPost("/ignore", async (IgnoreBody body, RootRegistry roots, SettingsStore settings, JobLock jobLock, ScanQueue queue, CancellationToken ct) =>
        {
            if (roots.Get(body.RootId) is not { } root || body.RelPath.Split('/').Any(p => p is ".." or "."))
            {
                return Results.NotFound();
            }

            var full = RootRegistry.Combine(root.Path, body.RelPath.Trim('/'));
            if (body.RelPath.Trim('/').Length == 0)
            {
                return Results.Problem("A root cannot be ignored; remove it from the roots instead.", statusCode: 400);
            }

            var s = settings.Current;
            var rest = s.IgnorePatterns.Where(p => p.Trim().TrimEnd('/') != full).ToList();
            var next = s with { IgnorePatterns = body.Ignore ? [.. rest, full] : rest };
            var written = await settings.SaveAsync(next, ct);
            if (body.Ignore)
            {
                queue.Enqueue(new ScanRequest(Reason: "Ignored " + full) { PruneIgnored = true });
            }

            return Results.Ok(new { pattern = full, ignored = body.Ignore, savedLater = written ? null : jobLock.Holder ?? "the running job" });
        });

        // Enters another filesystem mounted at this folder from now on (cross-filesystem scanning off) and scans it.
        api.MapPost("/enter-filesystem", async (IgnoreBody body, RootRegistry roots, SettingsStore settings, ScanQueue queue, JobLock jobLock, CancellationToken ct) =>
        {
            if (roots.Get(body.RootId) is not { } root || body.RelPath.Split('/').Any(p => p is ".." or "."))
            {
                return Results.NotFound();
            }

            var rel = body.RelPath.Trim('/');
            var full = RootRegistry.Combine(root.Path, rel);
            var s = settings.Current;
            var written = true;
            if (!s.EnterFilesystems.Any(p => RootRegistry.IsUnder(p.Trim().TrimEnd('/'), full)))
            {
                written = await settings.SaveAsync(s with { EnterFilesystems = [.. s.EnterFilesystems.Where(p => p.Trim().Length > 0), full] }, ct);
            }

            queue.Enqueue(new ScanRequest(root.Id, rel, Reason: $"Entering the filesystem at {full}"));
            return Results.Ok(new { path = full, savedLater = written ? null : jobLock.Holder ?? "the running job" });
        });

        // Nested sizes for the treemap/sunburst; small children are folded into "other".
        api.MapGet("/entries/{id:long}/tree", (long id, int? depth, int? maxChildren, DbSetup database) =>
        {
            using var c = database.Open();
            var top = Sql.Query(c, "SELECT Id, Name, TotalSize, IsDir, CategoryId, FileCount FROM Entries WHERE Id = @id",
                r => new TreeNode(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetBoolean(3), r.NullableInt(4), r.GetInt64(5), null), ("@id", id)).FirstOrDefault();
            if (top is null)
            {
                return Results.NotFound();
            }

            return Results.Ok(Expand(c, top, Math.Clamp(depth ?? 2, 1, 4), Math.Clamp(maxChildren ?? 30, 5, 200)));
        });

        api.MapGet("/entries/{id:long}/history", async (long id, AnalyzeDbContext db, CancellationToken ct) =>
            await db.DirSizeHistory.AsNoTracking().Where(h => h.EntryId == id).OrderBy(h => h.ScanId)
                .Select(h => new { h.ScanId, h.At, h.TotalSize, h.FileCount }).ToListAsync(ct));

        api.MapPut("/entries/{id:long}/category", async (long id, CategoryBody body, AnalyzeDbContext db, Categorizer categorizer, CancellationToken ct) =>
        {
            var e = await db.Entries.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (e is null)
            {
                return Results.NotFound();
            }

            // On a folder this applies to every file inside it.
            var q = e.IsDir
                ? db.Entries.Where(x => x.RootId == e.RootId && !x.IsDir && string.Compare(x.RelPath, e.RelPath + "/") >= 0 && string.Compare(x.RelPath, e.RelPath + "0") < 0)
                : db.Entries.Where(x => x.Id == id);
            if (e.IsDir && e.RelPath.Length == 0)
            {
                q = db.Entries.Where(x => x.RootId == e.RootId && !x.IsDir);
            }

            if (body.CategoryId is { } cat)
            {
                await q.ExecuteUpdateAsync(u => u.SetProperty(x => x.CategoryId, cat).SetProperty(x => x.CategorySource, CategorySource.Manual), ct);
            }
            else
            {
                // Back to automatic: forget the manual choice and let the rules decide again.
                await q.ExecuteUpdateAsync(u => u.SetProperty(x => x.CategoryId, (int?)null).SetProperty(x => x.CategorySource, CategorySource.None), ct);
                await categorizer.RunAsync(new Scope(e.RootId, e.RelPath), null, ct);
            }

            return Results.NoContent();
        });

        api.MapPost("/entries/{id:long}/rescan", async (long id, AnalyzeDbContext db, ScanQueue queue, CancellationToken ct) =>
        {
            var e = await db.Entries.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (e is null)
            {
                return Results.NotFound();
            }

            var dir = e.IsDir ? e.RelPath : (e.RelPath.LastIndexOf('/') is var i and > 0 ? e.RelPath[..i] : "");
            queue.Enqueue(new ScanRequest(e.RootId, dir, Reason: "Folder rescan"));
            return Results.Accepted();
        });

        api.MapGet("/search", async ([AsParameters] SearchQuery query, AnalyzeDbContext db, CancellationToken ct) =>
        {
            var (items, total, totalSize) = await FindAsync(db, query.Filter, query.Offset, query.Limit, query.KnownTotal, ct);
            return new { items = items.Select(EntryDto.From).ToList(), total, totalSize, annotations = await AnnotationsFor(db, items.Select(i => i.Id).ToList(), ct) };
        });

        api.MapPost("/search", async (SearchFilter filter, int? offset, int? limit, AnalyzeDbContext db, CancellationToken ct) =>
        {
            var (items, total, totalSize) = await FindAsync(db, filter, offset, limit, null, ct);
            return new Page<EntryDto>(items.Select(EntryDto.From).ToList(), total, totalSize ?? 0);
        });
    }

    public sealed class SearchQuery
    {
        public string? Q { get; init; }
        public int? RootId { get; init; }
        public string? Path { get; init; }
        public int? CategoryId { get; init; }
        public bool? Uncategorized { get; init; }
        public string? Kind { get; init; }
        public string? Ext { get; init; }
        public string? Tag { get; init; }
        public long? MinSize { get; init; }
        public long? MaxSize { get; init; }
        public int? OlderThanDays { get; init; }
        public int? NewerThanDays { get; init; }
        public int? NotAccessedDays { get; init; }
        public bool? Duplicates { get; init; }
        public bool? Dirs { get; init; }
        public bool? EmptyDirs { get; init; }
        public bool? BrokenLinks { get; init; }
        public bool? Sparse { get; init; }
        public bool? Hardlinked { get; init; }
        public bool? Corrupt { get; init; }
        public string? Extracted { get; init; }
        public string? Segment { get; init; }
        public string? Sort { get; init; }
        public bool? Asc { get; init; }
        public int? Offset { get; init; }
        public int? Limit { get; init; }

        /// <summary>The total the first page returned: further pages are then not counted again (no <c>totalSize</c>).</summary>
        public long? KnownTotal { get; init; }

        public SearchFilter Filter => new()
        {
            Q = Q, RootId = RootId, Path = Path, CategoryId = CategoryId, Uncategorized = Uncategorized, Kind = Enum.TryParse<FileKind>(Kind, ignoreCase: true, out var k) ? k : null, Ext = Ext, Tag = Tag,
            MinSize = MinSize, MaxSize = MaxSize, OlderThanDays = OlderThanDays, NewerThanDays = NewerThanDays, NotAccessedDays = NotAccessedDays,
            Duplicates = Duplicates, Dirs = Dirs, EmptyDirs = EmptyDirs, BrokenLinks = BrokenLinks, Sparse = Sparse, Hardlinked = Hardlinked, Corrupt = Corrupt, Extracted = Extracted,
            Segment = Segment, Sort = Sort, Asc = Asc,
        };
    }

    /// <summary>Integration labels (Plex title, library…) for a set of entries, grouped by entry id.</summary>
    public static async Task<Dictionary<long, List<AnnotationDto>>> AnnotationsFor(AnalyzeDbContext db, List<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var rows = await db.Annotations.AsNoTracking().Where(a => ids.Contains(a.EntryId))
            .Select(a => new AnnotationDto(a.EntryId, a.Source, a.Kind, a.Label, a.Detail, a.State, a.Url)).ToListAsync(ct);
        return rows.GroupBy(r => r.EntryId).ToDictionary(g => g.Key, g => g.ToList());
    }

    public sealed record AnnotationDto(long EntryId, string Source, string Kind, string Label, string? Detail, string? State, string? Url);

    /// <summary>
    /// One page of matches with the total. How the table is read matters more than anything else here (SQLite): most filters need
    /// every row, which is a sequential read; walking an index for them fetches each row from somewhere else on the disk. Only with
    /// enough matches does the index in sort order find a page after a few rows (see <see cref="SearchFilter.PageFromIndex"/>).
    /// </summary>
    private static async Task<(List<Entry> Items, long Total, long? TotalSize)> FindAsync(AnalyzeDbContext db, SearchFilter filter, int? offset, int? limit, long? knownTotal, CancellationToken ct)
    {
        var all = db.Entries.AsNoTracking();
        var extractions = db.ArchiveExtractions.AsNoTracking();
        var scan = filter.NeedsScan && db.Database.IsSqlite() ? db.Entries.FromSqlRaw("SELECT * FROM Entries NOT INDEXED").AsNoTracking() : all;
        var (skip, take) = (Math.Max(0, offset ?? 0), Math.Clamp(limit ?? 100, 1, 1000));
        long total;
        long? size = null;
        if (knownTotal is { } known)
        {
            total = known;
        }
        else
        {
            (total, size) = await CountAsync(filter.Apply(scan, extractions, all), filter, ct);
        }

        if (total <= skip)
        {
            return ([], total, size);
        }

        var sorted = filter.PageFromIndex(total, skip + take);
        var items = await filter.Order(filter.Apply(sorted ? all : scan, extractions, all), sorted).Skip(skip).Take(take).ToListAsync(ct);
        return (items, total, size);
    }

    private static async Task<(long Count, long Size)> CountAsync(IQueryable<Entry> q, SearchFilter f, CancellationToken ct)
    {
        var dirs = f.Dirs == true || f.EmptyDirs == true;
        var agg = await q.GroupBy(_ => 1)
            .Select(g => new { Count = g.LongCount(), Size = dirs ? g.Sum(e => e.TotalSize) : g.Sum(e => e.Size) })
            .FirstOrDefaultAsync(ct);
        return (agg?.Count ?? 0, agg?.Size ?? 0);
    }

    private static TreeNode Expand(System.Data.Common.DbConnection c, TreeNode node, int depth, int maxChildren)
    {
        if (!node.IsDir || depth == 0)
        {
            return node;
        }

        var children = Sql.Query(c, $"SELECT Id, Name, TotalSize, IsDir, CategoryId, FileCount FROM Entries WHERE ParentId = @id ORDER BY TotalSize DESC LIMIT {maxChildren + 1}",
            r => new TreeNode(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetBoolean(3), r.NullableInt(4), r.GetInt64(5), null), ("@id", node.Id));
        var list = new List<TreeNode>();
        long shown = 0;
        foreach (var ch in children.Take(maxChildren))
        {
            // Tiny slivers are unreadable in a treemap.
            if (node.Size > 0 && ch.Size < node.Size / 1000 && list.Count >= 5)
            {
                break;
            }

            list.Add(Expand(c, ch, depth - 1, maxChildren));
            shown += ch.Size;
        }

        var rest = node.Size - shown;
        if (rest > 0 && rest > node.Size / 500)
        {
            list.Add(new TreeNode(-node.Id, "(other)", rest, false, null, 0, null, Other: true));
        }

        return node with { Children = list };
    }

    private static object Overview(DbSetup database, int? rootId, string? path)
    {
        using var c = database.Open();
        var (scope, args) = Sql.ScopeOf(rootId, path);
        // Everything or a whole root: read the table front to back. Left to itself SQLite walks an index (size, category, parent…)
        // and fetches each file's row from wherever it lies, which is many times slower on spinning or busy disks.
        // A folder keeps the (RootId, RelPath) range index.
        var files = string.IsNullOrEmpty(path?.Trim('/')) ? Sql.FullScan(c) : "Entries e";
        // One pass over the files for all breakdowns (each used to read the whole index again: slow on a busy disk).
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var groups = Sql.Query(c, $"""
            SELECT e.CategoryId, e.Kind, COALESCE(e.Ext, ''),
                CASE
                    WHEN @now - e.MTime < 2592000 THEN 0
                    WHEN @now - e.MTime < 31536000 THEN 1
                    WHEN @now - e.MTime < 94608000 THEN 2
                    WHEN @now - e.MTime < 157680000 THEN 3
                    WHEN @now - e.MTime < 315360000 THEN 4
                    ELSE 5 END,
                CASE
                    WHEN e.Size < 1048576 THEN 0
                    WHEN e.Size < 104857600 THEN 1
                    WHEN e.Size < 1073741824 THEN 2
                    WHEN e.Size < 10737418240 THEN 3
                    ELSE 4 END,
                COUNT(*), SUM(e.Size), SUM(e.AllocSize)
            FROM {files} WHERE e.IsDir = FALSE {scope} GROUP BY 1, 2, 3, 4, 5
            """, r => (Category: r.NullableInt(0), Kind: (FileKind)r.GetInt32(1), Ext: r.GetString(2), Age: r.GetInt32(3), SizeBucket: r.GetInt32(4),
                Files: r.GetInt64(5), Size: r.GetInt64(6), Alloc: r.GetInt64(7)), [.. args, ("@now", now)]);
        var totals = new { files = groups.Sum(g => g.Files), size = groups.Sum(g => g.Size), alloc = groups.Sum(g => g.Alloc) };
        var dirs = Sql.Scalar<long>(c, $"SELECT COUNT(*) FROM Entries e WHERE IsDir = TRUE {scope}", args);
        var byCategory = groups.GroupBy(g => g.Category).Select(x => new { categoryId = x.Key, files = x.Sum(g => g.Files), size = x.Sum(g => g.Size) })
            .OrderByDescending(x => x.size).ToList();
        var byKind = groups.GroupBy(g => g.Kind).Select(x => new { kind = x.Key, files = x.Sum(g => g.Files), size = x.Sum(g => g.Size) })
            .OrderByDescending(x => x.size).ToList();
        var byExt = groups.GroupBy(g => g.Ext).Select(x => new { ext = x.Key, files = x.Sum(g => g.Files), size = x.Sum(g => g.Size) })
            .OrderByDescending(x => x.size).Take(25).ToList();
        var age = groups.GroupBy(g => g.Age).OrderBy(x => x.Key).Select(x => new { bucket = x.Key, files = x.Sum(g => g.Files), size = x.Sum(g => g.Size) }).ToList();
        var bySize = groups.GroupBy(g => g.SizeBucket).OrderBy(x => x.Key).Select(x => new { bucket = x.Key, files = x.Sum(g => g.Files), size = x.Sum(g => g.Size) }).ToList();
        string[] ageLabels = ["< 1 month", "1-12 months", "1-3 years", "3-5 years", "5-10 years", "10+ years"];
        string[] sizeLabels = ["< 1 MB", "1-100 MB", "100 MB-1 GB", "1-10 GB", "10+ GB"];

        var largestFiles = Sql.Query(c, $"""
            SELECT e.Id, e.RootId, e.Name, e.RelPath, e.Size, e.CategoryId, e.Kind, e.MTime FROM Entries e
            WHERE e.IsDir = FALSE {scope} ORDER BY e.Size DESC LIMIT 25
            """, r => new { id = r.GetInt64(0), rootId = r.GetInt32(1), name = r.GetString(2), relPath = r.GetString(3), size = r.GetInt64(4), categoryId = r.NullableInt(5), kind = (FileKind)r.GetInt32(6), mtime = r.GetInt64(7) }, args);

        // "Heaviest folders": by bytes of the files directly inside them, so parents do not drown out the real culprits.
        // Grouped by ParentId first, so only the top 25 folders are looked up (not one parent row per file).
        var heaviest = Sql.Query(c, $"""
            SELECT p.Id, p.RootId, p.Name, p.RelPath, x.direct, x.n, p.TotalSize FROM (
                SELECT e.ParentId AS pid, SUM(e.Size) AS direct, COUNT(*) AS n FROM {files}
                WHERE e.IsDir = FALSE {scope} GROUP BY e.ParentId ORDER BY direct DESC LIMIT 25) x
            JOIN Entries p ON p.Id = x.pid ORDER BY x.direct DESC
            """, r => new { id = r.GetInt64(0), rootId = r.GetInt32(1), name = r.GetString(2), relPath = r.GetString(3), direct = r.GetInt64(4), files = r.GetInt64(5), total = r.GetInt64(6) }, args);

        return new
        {
            totals = new { totals.files, dirs, totals.size, totals.alloc },
            byCategory,
            byKind,
            byExtension = byExt,
            largestFiles,
            heaviestFolders = heaviest,
            byAge = age.Select(a => new { label = ageLabels[a.bucket], a.files, a.size }),
            bySize = bySize.Select(a => new { label = sizeLabels[a.bucket], a.files, a.size }),
        };
    }
}

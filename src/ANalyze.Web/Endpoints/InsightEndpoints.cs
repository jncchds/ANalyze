using ANalyze.Domain;
using ANalyze.Infrastructure.Data;
using ANalyze.Web.Api;
using ANalyze.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace ANalyze.Web.Endpoints;

/// <summary>
/// Ready-made findings. Each insight carries the <see cref="SearchFilter"/> that lists its items,
/// so the UI can open it in Search and turn it into a plan with one click.
/// </summary>
public static class InsightEndpoints
{
    public sealed record Insight(string Key, string Title, string Description, string Severity, long Count, long Bytes, SearchFilter Filter, ActionOp? SuggestedOp);

    public static void MapInsightEndpoints(this RouteGroupBuilder api)
    {
        // Computed in the background (see Caches): with its own context, and not cancelled with the request.
        api.MapGet("/insights", async (int? rootId, IDbContextFactory<AnalyzeDbContext> dbf, DbSetup database, Caches caches) =>
            await caches.JsonAsync($"insights:{rootId}", async () =>
            {
                await using var db = await dbf.CreateDbContextAsync();
                return await BuildAsync(db, database, rootId, CancellationToken.None);
            }));

        // Folders that grew the most between the last two full scans.
        api.MapGet("/insights/growth", (int? rootId, int? limit, DbSetup database) =>
        {
            using var c = database.Open();
            var scans = Sql.Query(c, "SELECT DISTINCT ScanId FROM DirSizeHistory" + (rootId is null ? "" : " WHERE RootId = @r") + " ORDER BY ScanId DESC LIMIT 2",
                r => r.GetInt64(0), ("@r", rootId));
            if (scans.Count < 2)
            {
                return Results.Ok(new { from = (DateTimeOffset?)null, to = (DateTimeOffset?)null, items = Array.Empty<object>() });
            }

            var items = Sql.Query(c, $"""
                SELECT n.EntryId, n.RootId, n.RelPath, n.TotalSize, COALESCE(o.TotalSize, 0), n.FileCount - COALESCE(o.FileCount, 0)
                FROM DirSizeHistory n LEFT JOIN DirSizeHistory o ON o.EntryId = n.EntryId AND o.ScanId = @old
                WHERE n.ScanId = @new AND n.RelPath <> ''
                ORDER BY ABS(n.TotalSize - COALESCE(o.TotalSize, 0)) DESC LIMIT {Math.Clamp(limit ?? 30, 1, 200)}
                """, r => new { id = r.GetInt64(0), rootId = r.GetInt32(1), relPath = r.GetString(2), size = r.GetInt64(3), previous = r.GetInt64(4), delta = r.GetInt64(3) - r.GetInt64(4), filesDelta = r.GetInt64(5) },
                ("@new", scans[0]), ("@old", scans[1]));
            var at = Sql.Query(c, "SELECT ScanId, MAX(At) FROM DirSizeHistory WHERE ScanId IN (@a, @b) GROUP BY ScanId", r => (r.GetInt64(0), r.GetInt64(1)), ("@a", scans[0]), ("@b", scans[1]))
                .ToDictionary(x => x.Item1, x => x.Item2);
            var conv = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.DateTimeOffsetToBinaryConverter();
            return Results.Ok(new
            {
                from = at.TryGetValue(scans[1], out var f) ? (DateTimeOffset?)conv.ConvertFromProvider(f) : null,
                to = at.TryGetValue(scans[0], out var t) ? (DateTimeOffset?)conv.ConvertFromProvider(t) : null,
                items,
            });
        });
    }

    private static async Task<List<Insight>> BuildAsync(AnalyzeDbContext db, DbSetup database, int? rootId, CancellationToken ct)
    {
        var cats = await db.Categories.AsNoTracking().ToDictionaryAsync(c => c.Name, c => c.Id, ct);
        var list = new List<Insight>();

        void Add(string key, string title, string description, string severity, SearchFilter filter, ActionOp? op) =>
            list.Add(new Insight(key, title, description, severity, 0, 0, filter with { RootId = rootId }, op));

        void AddCategory(string key, string category, string title, string description, string severity, ActionOp op)
        {
            if (cats.TryGetValue(category, out var id))
            {
                Add(key, title, description, severity, new SearchFilter { CategoryId = id }, op);
            }
        }

        Add("node_modules", "Dependency folders", "node_modules, virtualenvs, package caches — restorable with an install command.", "high",
            new SearchFilter { Dirs = true, Segment = "node_modules,.venv,venv,__pycache__,.gradle,.m2,.nuget,.pnpm-store,bower_components" }, ActionOp.Trash);
        AddCategory("devjunk", "Dev junk", "Dev junk", "All files in dependency and build-output folders (obj, .next, node_modules, *.pyc…).", "medium", ActionOp.Trash);
        AddCategory("caches", "Caches & temp", "Caches & temporary files", "Application caches, thumbnails, swap and temp files.", "high", ActionOp.Trash);
        AddCategory("incomplete", "Incomplete downloads", "Incomplete downloads", "Partial downloads and torrent leftovers.", "high", ActionOp.Trash);
        AddCategory("system", "System files", "OS & NAS metadata", "Thumbs.db, .DS_Store, @eaDir and recycle bins.", "low", ActionOp.Trash);
        Add("corrupt", "Possibly corrupted files", "Content changed although size and modification time did not (found when hashes were verified) — bit rot, or a program that restores timestamps. Compare with a backup.", "high",
            new SearchFilter { Corrupt = true }, null);
        Add("extracted-verified", "Archives already extracted (checked)",
            "Every file of the archive is extracted and matches the archive's CRC32: the archive, or the extracted copy, can go. See Duplicates → Extracted archives.", "medium",
            new SearchFilter { Extracted = "verified" }, ActionOp.Trash);
        Add("extracted", "Archives already extracted",
            "Every file of the archive was found extracted with the same size. Check them against the archive in Duplicates → Extracted archives before removing either copy.", "info",
            new SearchFilter { Extracted = "complete" }, null);
        Add("extracted-partial", "Partially extracted archives",
            "Some of the archive's files were found extracted, others are missing or smaller (an interrupted or selective extraction).", "info",
            new SearchFilter { Extracted = "partial" }, null);
        Add("copynames", "Files named like copies", "'file (1).jpg', 'report - Copy.docx' — often accidental duplicates.", "medium", new SearchFilter { Tag = "copy-name" }, ActionOp.Trash);
        Add("huge", "Huge files", "Single files over 4 GB.", "info", new SearchFilter { MinSize = 4L << 30 }, null);
        Add("stale", "Untouched for 5+ years", "Files not modified in five years — archive candidates.", "info", new SearchFilter { OlderThanDays = 1825, MinSize = 1 << 20 }, ActionOp.Move);
        Add("diskimages", "Disk images", "ISO and VM disks — often downloaded once and forgotten.", "info", new SearchFilter { Kind = FileKind.DiskImage }, null);
        Add("installers", "Installers", "Setup files and packages.", "low", new SearchFilter { Kind = FileKind.Executable, Ext = "exe,msi,dmg,pkg,deb,rpm,apk,appimage" }, ActionOp.Trash);
        Add("emptyfiles", "Empty files", "Zero-byte files.", "low", new SearchFilter { MaxSize = 0 }, ActionOp.Delete);
        Add("emptydirs", "Empty folders", "Folders with nothing inside.", "low", new SearchFilter { EmptyDirs = true }, ActionOp.Delete);
        Add("brokenlinks", "Broken symlinks", "Links whose target does not exist.", "low", new SearchFilter { BrokenLinks = true }, ActionOp.Delete);
        Add("sparse", "Sparse files", "Files that use much less disk than their size (VM disks, databases).", "info", new SearchFilter { Sparse = true }, null);
        Add("hardlinked", "Hard-linked files", "Files with several names sharing one copy on disk (already deduplicated).", "info", new SearchFilter { Hardlinked = true }, null);
        Add("uncategorized", "Uncategorized", "Files no rule recognizes — try AI classification or add a rule.", "info", new SearchFilter { Uncategorized = true }, null);

        // Everything in one read of the table; only the archive findings, which start from a small table of their own, are asked separately.
        var sums = new Dictionary<string, (long Count, long Bytes)>();
        var scanned = list.Where(i => i.Filter.Extracted is null).ToList();
        using (var c = database.Open())
        {
            using var cmd = c.CreateCommand();
            var columns = scanned.Select(i =>
            {
                var when = Condition(c, cmd, i.Filter);
                var bytes = i.Filter.Dirs == true || i.Filter.EmptyDirs == true ? "e.TotalSize" : "e.Size";
                return $"SUM(CASE WHEN {when} THEN 1 ELSE 0 END), SUM(CASE WHEN {when} THEN {bytes} ELSE 0 END)";
            }).ToList();
            var root = "";
            if (rootId is { } r)
            {
                root = " AND e.RootId = @root";
                cmd.Parameters.AddWithValue("@root", r);
            }

            cmd.CommandText = $"SELECT {string.Join(",\n", columns)} FROM {Sql.FullScan(c)} WHERE e.RelPath <> ''{root}";
            using var row = cmd.ExecuteReader();
            row.Read();
            for (var i = 0; i < scanned.Count; i++)
            {
                // SUM() is NULL without rows, and numeric on PostgreSQL.
                long At(int n) => row.IsDBNull(n) ? 0 : Convert.ToInt64(row.GetValue(n), System.Globalization.CultureInfo.InvariantCulture);
                sums[scanned[i].Key] = (At(i * 2), At((i * 2) + 1));
            }
        }

        foreach (var i in list.Where(i => i.Filter.Extracted is not null))
        {
            var agg = await i.Filter.Apply(db.Entries.AsNoTracking(), db.ArchiveExtractions.AsNoTracking())
                .GroupBy(_ => 1).Select(g => new { N = g.LongCount(), B = g.Sum(e => e.Size) }).FirstOrDefaultAsync(ct);
            sums[i.Key] = (agg?.N ?? 0, agg?.B ?? 0);
        }

        return [.. list.Select(i => i with { Count = sums[i.Key].Count, Bytes = sums[i.Key].Bytes }).Where(i => i.Count > 0)];
    }

    /// <summary>
    /// The parts of <see cref="SearchFilter"/> the insights use, as a condition on <c>Entries e</c>: it must select what
    /// <see cref="SearchFilter.Apply"/> does (InsightTests compares the two). An unknown part is an error, not ignored.
    /// </summary>
    private static string Condition(System.Data.Common.DbConnection c, System.Data.Common.DbCommand cmd, SearchFilter f)
    {
        var dirs = f.Dirs == true || f.EmptyDirs == true;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string P(object value)
        {
            var name = "@p" + cmd.Parameters.Count;
            cmd.Parameters.AddWithValue(name, value);
            return name;
        }

        var parts = new List<string> { dirs ? "e.IsDir = TRUE" : "e.IsDir = FALSE" };
        void When(bool on, Func<string> sql)
        {
            if (on)
            {
                parts.Add(sql());
            }
        }

        When(f.CategoryId is not null, () => $"e.CategoryId = {P(f.CategoryId!.Value)}");
        When(f.Uncategorized == true, () => "e.CategoryId IS NULL");
        When(f.Kind is not null, () => $"e.Kind = {(int)f.Kind!.Value}");
        When(f.Ext is not null, () => $"e.Ext IN ({string.Join(",", RuleEngine.SplitList(f.Ext!).Select(P))})");
        When(f.Tag is not null, () => $"e.Tags IS NOT NULL AND {c.Instr("e.Tags", P("|" + f.Tag + "|"))} > 0");
        When(f.MinSize is not null, () => $"e.Size >= {P(f.MinSize!.Value)}");
        When(f.MaxSize is not null, () => $"e.Size <= {P(f.MaxSize!.Value)}");
        When(f.OlderThanDays is not null, () => $"e.MTime < {P(now - (f.OlderThanDays!.Value * 86400L))}");
        When(f.Corrupt == true, () => "e.CorruptAt IS NOT NULL");
        When(f.EmptyDirs == true, () => "e.FileCount = 0 AND e.DirCount = 0");
        When(f.BrokenLinks == true, () => "e.BrokenLink = TRUE");
        When(f.Sparse == true, () => "e.Size > 1048576 AND e.AllocSize * 2 < e.Size");
        When(f.Hardlinked == true, () => "e.NLink > 1");
        When(f.Segment is not null && dirs, () =>
        {
            var names = RuleEngine.SplitList(f.Segment!).ToList();
            return $"e.Name IN ({string.Join(",", names.Select(P))})" + string.Concat(names.Select(n =>
                $" AND {c.Instr("'/' || e.RelPath", P("/" + n + "/"))} = 0"));
        });
        if (f != new SearchFilter
        {
            CategoryId = f.CategoryId, Uncategorized = f.Uncategorized, Kind = f.Kind, Ext = f.Ext, Tag = f.Tag, MinSize = f.MinSize, MaxSize = f.MaxSize,
            OlderThanDays = f.OlderThanDays, Corrupt = f.Corrupt, EmptyDirs = f.EmptyDirs, BrokenLinks = f.BrokenLinks, Sparse = f.Sparse,
            Hardlinked = f.Hardlinked, Dirs = f.Dirs, Segment = dirs ? f.Segment : null, RootId = f.RootId,
        })
        {
            throw new InvalidOperationException("An insight uses a filter that has no SQL condition here: " + f);
        }

        return string.Join(" AND ", parts);
    }
}

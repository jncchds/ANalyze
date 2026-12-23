using ANalyze.Domain;
using ANalyze.Infrastructure.Data;
using ANalyze.Infrastructure.Roots;
using ANalyze.Web.Api;
using ANalyze.Web.Infrastructure;

namespace ANalyze.Web.Endpoints;

public static class DuplicateEndpoints
{
    public sealed record Member(long Id, int RootId, string RootName, string RelPath, long MTime, int NLink, string Identity);

    /// <param name="Members">The oldest ones (of a large group: any); <paramref name="Copies"/> or more names exist.</param>
    /// <param name="Compare">Two copies in different folders, for comparing these.</param>
    public sealed record Group(string Hash, long Size, int Copies, long Wasted, List<Member> Members, bool More, long[]? Compare);

    /// <summary>Copies read per group at least, to see whether it still is one and to find two folders to compare.</summary>
    private const int Probe = 20;

    public static void MapDuplicateEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/duplicates", async (int? rootId, string? path, long? minSize, string? sort, string? q, int? offset, int? limit, int? members, DbSetup database, RootRegistry roots, Caches caches, RecentResults recent, CancellationToken ct) =>
        {
            // The groups are found once: kept for good for the unfiltered list, for a while for a filter. Pages and orders come from memory.
            var key = $"duplicates:{rootId}";
            var filtered = !string.IsNullOrWhiteSpace(q) || !string.IsNullOrWhiteSpace(path) || minSize > 0;
            var all = !filtered
                ? await caches.ArrayAsync(key, () => FindGroups(database, rootId, null, 0, null, CancellationToken.None), fresh: true)
                : await recent.GetAsync(("duplicates", rootId, path, minSize, q), () =>
                {
                    var found = FindGroups(database, rootId, path, minSize ?? 0, q, ct);
                    return Task.FromResult((found, found.Length * 32L));
                });
            var ordered = sort switch
            {
                "size" => all.OrderByDescending(g => g.Size).ThenBy(g => g.Hash),
                "copies" => all.OrderByDescending(g => g.Copies).ThenByDescending(g => g.Size).ThenBy(g => g.Hash),
                _ => all.OrderByDescending(g => (g.Copies - 1) * g.Size).ThenBy(g => g.Hash),
            };
            var page = ordered.Skip(Math.Max(0, offset ?? 0)).Take(Math.Clamp(limit ?? 50, 1, 500)).ToList();
            using var c = database.Open();
            var groups = ReadGroups(c, page, Math.Clamp(members ?? 200, 1, 1000), roots);
            // `updating`: the list may still hold groups a job has just resolved; "refreshed" follows.
            return new { groups, total = (long)all.Length, wasted = all.Sum(g => (g.Copies - 1) * g.Size), updating = !filtered && caches.IsRefreshing(key) };
        });

        // Every copy of one group.
        api.MapGet("/duplicates/{hash}/members", (string hash, DbSetup database, RootRegistry roots) =>
        {
            using var c = database.Open();
            return Sql.Query(c, $"SELECT {MemberColumns} FROM Entries WHERE FullHash = @h AND IsDir = FALSE AND IsSymlink = FALSE ORDER BY MTime, Id LIMIT 1000", r => ReadMember(r, roots).Member, ("@h", hash));
        });

        // Pairs of folders that share many identical files: usually a copied backup or an extracted archive.
        api.MapGet("/duplicates/folders", async (int? limit, DbSetup database, RootRegistry roots, Caches caches) =>
        {
            var n = Math.Clamp(limit ?? 30, 1, 200);
            return await caches.JsonAsync($"duplicate-folders:{n}", () => Task.FromResult<object>(SimilarFolders(database, roots, n)), fresh: true);
        });

        // Two folders compared file by file, by path below each (the comparison view of extracted archives): usually the parent folders of
        // two copies of a duplicate. a and b are entry ids, a file standing for its folder; with hash, `copies` lists that group's files.
        api.MapGet("/duplicates/compare", (long a, long b, string? hash, DbSetup database, RootRegistry roots) =>
        {
            using var c = database.Open();
            var (fa, fb) = (FolderOf(c, a, roots), FolderOf(c, b, roots));
            if (fa is null || fb is null)
            {
                return Results.NotFound();
            }

            if (fa.Id == fb.Id)
            {
                return Results.Problem("Both copies are in the same folder.", statusCode: 400);
            }

            var (files, capped) = Compare(c, fa, fb);
            var copies = string.IsNullOrEmpty(hash) ? null : Sql.Query(c, "SELECT Id, RootId, RelPath, ParentId FROM Entries WHERE FullHash = @h AND IsDir = FALSE AND IsSymlink = FALSE ORDER BY RootId, RelPath LIMIT 200",
                r => new { id = r.GetInt64(0), rootId = r.GetInt32(1), root = roots.Get(r.GetInt32(1))?.Name, relPath = r.GetString(2), parentId = r.NullableLong(3) }, ("@h", hash));
            return Results.Ok(new { a = fa, b = fb, files, capped, copies });
        });

        // A dedupe plan from that comparison: the duplicates in one folder go (or become hard links), the other folder keeps its files.
        // Only files with the same content hash; `moved` includes those at another path in the kept folder, `dir` limits it to a subfolder.
        api.MapPost("/plans/dedupe-folders", async (FolderDedupeBody b, DbSetup database, RootRegistry roots, ANalyze.Actions.PlanBuilder builder, CancellationToken ct) =>
        {
            List<(long, long)> pairs;
            string name;
            using (var c = database.Open())
            {
                var (fa, fb) = (FolderOf(c, b.Keep, roots), FolderOf(c, b.Remove, roots));
                if (fa is null || fb is null)
                {
                    return Results.NotFound();
                }

                if (fa.Id == fb.Id)
                {
                    return Results.Problem("Both are the same folder.", statusCode: 400);
                }

                pairs = Pairs(Compare(c, fa, fb).Files, b.Dir, b.Moved);
                name = $"Dedupe {Name(fb)}, keep {Name(fa)}";
            }

            if (pairs.Count == 0)
            {
                return Results.Problem("No files with the same content hash in both folders.", statusCode: 400);
            }

            var req = new ANalyze.Actions.DedupePairsRequest(b.Name ?? name, b.Op, pairs);
            return await PlanEndpoints.Run(b.PlanId, () => builder.CreatePairsAsync(req, ct), id => builder.AddPairsAsync(id, req, ct));
        });
    }

    /// <param name="Keep">The folder that keeps its files (entry id).</param>
    /// <param name="Remove">The folder whose duplicates go.</param>
    public sealed record FolderDedupeBody(long Keep, long Remove, ActionOp Op, string? Dir, bool Moved = true, string? Name = null, int? PlanId = null);

    private static string Name(CompareSide s) => $"{s.Root}/{s.RelPath}".TrimEnd('/');

    /// <summary>The files of b to remove, each with a's file that is kept (comparison of the kept folder a with b).</summary>
    private static List<(long Remove, long Keep)> Pairs(List<CompareFile> files, string? dir, bool moved)
    {
        var below = string.IsNullOrEmpty(dir?.Trim('/')) ? "" : dir.Trim('/') + "/";
        var pairs = new List<(long, long)>();
        foreach (var f in files.Where(f => f.EntryId is not null && !f.Linked && f.Size > 0 && f.Path.StartsWith(below, StringComparison.Ordinal)))
        {
            if (f is { State: "matched", Crc: "match", SourceId: { } same })
            {
                pairs.Add((f.EntryId!.Value, same));
            }
            else if (moved && f is { State: "extra", ElsewhereId: { } other })
            {
                pairs.Add((f.EntryId!.Value, other));
            }
        }

        return pairs;
    }

    /// <summary>A set of identical files; the hash as a number, because there can be hundreds of thousands in memory.</summary>
    private readonly record struct Found(UInt128 Hash, long Size, int Copies);

    private const string MemberColumns = $"Id, RootId, RelPath, MTime, NLink, {Sql.Identity}, FullHash, Size, ParentId";

    private static (string Hash, long Size, long? Folder, Member Member) ReadMember(System.Data.Common.DbDataReader r, RootRegistry roots) =>
        (r.GetString(6), r.GetInt64(7), r.NullableLong(8), new Member(r.GetInt64(0), r.GetInt32(1), roots.Get(r.GetInt32(1))?.Name ?? "?", r.GetString(2), r.GetInt64(3), r.GetInt32(4), r.GetString(5)));

    /// <summary>
    /// The groups with their files as of now: one that lost its copies since the groups were found is left out. Of a group with more
    /// copies than are shown only some are read; it may have many thousands.
    /// </summary>
    private static List<Group> ReadGroups(System.Data.Common.DbConnection c, List<Found> found, int shown, RootRegistry roots)
    {
        var most = Math.Max(shown, Probe);
        var small = found.Where(f => f.Copies <= most).Select(f => f.Hash.ToString("x32")).ToList();
        var rows = small.Count == 0 ? [] : Sql.Query(c, $"""
            SELECT {MemberColumns} FROM Entries
            WHERE FullHash IN ({string.Join(",", small.Select((_, i) => "@h" + i))}) AND IsDir = FALSE AND IsSymlink = FALSE
            """, r => ReadMember(r, roots), small.Select((h, i) => ("@h" + i, (object?)h)).ToArray());
        foreach (var f in found.Where(f => f.Copies > most))
        {
            rows.AddRange(Sql.Query(c, $"SELECT {MemberColumns} FROM Entries WHERE FullHash = @h AND IsDir = FALSE AND IsSymlink = FALSE LIMIT {most}", r => ReadMember(r, roots), ("@h", f.Hash.ToString("x32"))));
        }

        var byHash = rows.GroupBy(m => m.Hash).ToDictionary(g => g.Key, g => g.OrderBy(m => m.Member.MTime).ThenBy(m => m.Member.Id).ToList());
        var groups = new List<Group>();
        foreach (var f in found)
        {
            var hash = f.Hash.ToString("x32");
            if (!byHash.TryGetValue(hash, out var g))
            {
                continue;
            }

            var large = f.Copies > most;
            var copies = large ? f.Copies : g.Select(m => m.Member.Identity).Distinct().Count();
            if (copies < 2)
            {
                continue;
            }

            var size = g.Max(m => m.Size);
            var other = g.FirstOrDefault(m => m.Folder != g[0].Folder).Member;
            groups.Add(new Group(hash, size, copies, (copies - 1) * size, [.. g.Take(shown).Select(m => m.Member)], large || g.Count > shown, other is null ? null : [g[0].Member.Id, other.Id]));
        }

        return groups;
    }

    /// <summary>Every group with at least one copy in the scope.</summary>
    private static Found[] FindGroups(DbSetup database, int? rootId, string? path, long minSize, string? name, CancellationToken ct)
    {
        using var c = database.Open();
        using var stop = c.InterruptOn(ct);
        var (scope, args) = Sql.ScopeOf(rootId, path, "s");
        var filter = scope;
        if (!string.IsNullOrWhiteSpace(name))
        {
            filter += $" AND s.Name {c.Like()} @q ESCAPE '\\'";
            args = [.. args, ("@q", "%" + name.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%")];
        }

        if (minSize > 0)
        {
            filter += " AND s.Size >= @min";
            args = [.. args, ("@min", minSize)];
        }

        var inScope = filter.Length == 0 ? "" : $" AND FullHash IN (SELECT s.FullHash FROM Entries s{(string.IsNullOrWhiteSpace(path) ? c.NotIndexed() : "")} WHERE s.FullHash IS NOT NULL AND s.IsDir = FALSE{filter})";
        // A name or a folder has few matches: start from those. Otherwise read the table once, front to back.
        var (from, repeated) = !string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(path) ? ("Entries", "FullHash IS NOT NULL")
            : ("Entries" + c.NotIndexed(), $"FullHash IN ({Sql.RepeatedHashes})");
        try
        {
            return [.. Sql.Query(c, $"""
            SELECT FullHash, MAX(Size), COUNT(DISTINCT {Sql.Identity}) FROM {from}
            WHERE {repeated}{inScope} AND IsDir = FALSE AND IsSymlink = FALSE
            GROUP BY FullHash HAVING COUNT(DISTINCT {Sql.Identity}) > 1
            """, r => new Found(UInt128.Parse(r.GetString(0), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture), r.GetInt64(1), r.GetInt32(2)), args)];
        }
        catch (System.Data.Common.DbException e) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException("The search was cancelled", e, ct);
        }
    }

    /// <summary>Copies of one content paired with each other at most: pairs grow with the square, and a file found everywhere says little about two folders.</summary>
    private const int MaxPaired = 200;

    private static List<object> SimilarFolders(DbSetup database, RootRegistry roots, int limit)
    {
        using var c = database.Open();
        // Paired here rather than by a self-join, which looks up every copy once per copy, all over the disk.
        var copies = new Dictionary<UInt128, List<(long Folder, long Size, long Inode, long Dev)>>();
        Sql.Query(c, $"SELECT FullHash, ParentId, Size, Inode, Dev FROM Entries{c.NotIndexed()} WHERE FullHash IN ({Sql.RepeatedHashes}) AND IsDir = FALSE AND Size > 0 AND ParentId IS NOT NULL", r =>
        {
            var hash = UInt128.Parse(r.GetString(0), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
            if (!copies.TryGetValue(hash, out var list))
            {
                copies[hash] = list = [];
            }

            if (list.Count < MaxPaired)
            {
                list.Add((r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4)));
            }

            return false;
        });
        var pairs = new Dictionary<(long A, long B), (long Files, long Bytes)>();
        foreach (var list in copies.Values)
        {
            for (var i = 0; i < list.Count; i++)
            {
                for (var k = i + 1; k < list.Count; k++)
                {
                    var (x, y) = (list[i], list[k]);
                    if (x.Folder == y.Folder || (x.Inode != 0 && x.Inode == y.Inode && x.Dev == y.Dev))
                    {
                        continue;
                    }

                    ref var p = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(pairs, (Math.Min(x.Folder, y.Folder), Math.Max(x.Folder, y.Folder)), out _);
                    p = (p.Files + 1, p.Bytes + x.Size);
                }
            }
        }

        var rows = pairs.OrderByDescending(p => p.Value.Bytes).ThenBy(p => p.Key).Take(limit).Select(p => (p.Key.A, p.Key.B, p.Value.Files, p.Value.Bytes)).ToList();
        var ids = rows.SelectMany(r => new[] { r.A, r.B }).Distinct().ToList();
        var info = ids.Count == 0 ? [] : Sql.Query(c, $"SELECT Id, RootId, RelPath, FileCount, TotalSize FROM Entries WHERE Id IN ({string.Join(",", ids)})",
            r => (Id: r.GetInt64(0), RootId: r.GetInt32(1), RelPath: r.GetString(2), Files: r.GetInt64(3), Size: r.GetInt64(4))).ToDictionary(x => x.Id);
        object Dir(long id) => info.TryGetValue(id, out var d)
            ? new { id, d.RootId, root = roots.Get(d.RootId)?.Name, d.RelPath, d.Files, d.Size }
            : new { id, RootId = 0, root = (string?)null, RelPath = "?", Files = 0L, Size = 0L };
        return [.. rows.Select(r => new { a = Dir(r.A), b = Dir(r.B), sharedFiles = r.Files, sharedBytes = r.Bytes })];
    }

    /// <summary>A folder of a comparison: <see cref="ParentId"/> for going one level up, <see cref="Files"/> and <see cref="Size"/> of its whole subtree.</summary>
    public sealed record CompareSide(long Id, int RootId, string? Root, string RelPath, long? ParentId, long Files, long Size);

    /// <summary>
    /// One path below the two folders. State: <c>matched</c> (same size: <c>crc</c> = match when both have the same content hash,
    /// unchecked when one has none), <c>corrupt</c> (same size, other content hash), <c>differs</c> (other size), <c>missing</c> (only in a),
    /// <c>extra</c> (only in b; <c>size</c> is b's). <c>entryId</c>/<c>diskSize</c>/<c>diskMTime</c>/<c>target</c> are b's file, <c>sourceId</c>/<c>sourceMTime</c>
    /// a's; <c>elsewhere</c> (<c>elsewhereId</c>) is a path in the other folder with the same content, for a file found only on one side.
    /// <c>linked</c>: both are hard links to one file, so there is nothing to save.
    /// </summary>
    public sealed record CompareFile(string Path, long Size, string State, string? Target, long? EntryId, long? DiskSize, bool Checkable, string? Crc, long? DiskMTime,
        long? SourceId, long? SourceMTime, string? Elsewhere, long? ElsewhereId = null, bool Linked = false);

    /// <summary>Files read per folder at most.</summary>
    private const int MaxCompareFiles = 50_000;

    private sealed record FileAt(long Id, string Path, string RelPath, long Size, long MTime, string? Hash, string Identity);

    private static CompareSide? FolderOf(System.Data.Common.DbConnection c, long id, RootRegistry roots)
    {
        var e = Sql.Query(c, "SELECT IsDir, ParentId FROM Entries WHERE Id = @id", r => (IsDir: r.GetBoolean(0), ParentId: r.NullableLong(1)), ("@id", id)).FirstOrDefault();
        if (e == default)
        {
            return null;
        }

        var dirId = e.IsDir ? id : e.ParentId;
        return dirId is null ? null : Sql.Query(c, "SELECT Id, RootId, RelPath, ParentId, FileCount, TotalSize FROM Entries WHERE Id = @id AND IsDir = TRUE",
            r => new CompareSide(r.GetInt64(0), r.GetInt32(1), roots.Get(r.GetInt32(1))?.Name, r.GetString(2), r.NullableLong(3), r.GetInt64(4), r.GetInt64(5)), ("@id", dirId)).FirstOrDefault();
    }

    /// <summary>The relative path of <paramref name="inner"/> below <paramref name="outer"/>, when it is inside it.</summary>
    private static string? Inner(CompareSide outer, CompareSide inner) =>
        inner.RootId == outer.RootId && (outer.RelPath.Length == 0 ? inner.RelPath.Length > 0 : inner.RelPath.StartsWith(outer.RelPath + "/", StringComparison.Ordinal))
            ? inner.RelPath[(outer.RelPath.Length == 0 ? 0 : outer.RelPath.Length + 1)..]
            : null;

    /// <summary>Every file below a folder (not symlinks), with its path relative to it, leaving out the subtree <paramref name="skip"/>.</summary>
    private static (List<FileAt> Files, bool Capped) FilesBelow(System.Data.Common.DbConnection c, CompareSide f, string? skip)
    {
        var (range, args) = Sql.ScopeOf(f.RootId, f.RelPath, "e");
        var cut = f.RelPath.Length == 0 ? 0 : f.RelPath.Length + 1;
        var list = Sql.Query(c, $"SELECT Id, RelPath, Size, MTime, FullHash, {Sql.Identity} FROM Entries e WHERE e.IsDir = FALSE AND e.IsSymlink = FALSE{range} LIMIT {MaxCompareFiles + 1}",
            r => new FileAt(r.GetInt64(0), r.GetString(1)[cut..], r.GetString(1), r.GetInt64(2), r.GetInt64(3), r.NullableString(4), r.GetString(5)), args);
        if (skip is not null)
        {
            list.RemoveAll(x => x.Path.StartsWith(skip + "/", StringComparison.Ordinal));
        }

        var capped = list.Count > MaxCompareFiles;
        return (capped ? list.GetRange(0, MaxCompareFiles) : list, capped);
    }

    /// <summary>When one folder holds the other, the outer one is compared without the inner one's files.</summary>
    private static (List<CompareFile> Files, bool Capped) Compare(System.Data.Common.DbConnection c, CompareSide a, CompareSide b)
    {
        var (la, capA) = FilesBelow(c, a, Inner(a, b));
        var (lb, capB) = FilesBelow(c, b, Inner(b, a));
        return (CompareFolders(la, lb), capA || capB);
    }

    /// <summary>Pairs the files of two folders by relative path.</summary>
    private static List<CompareFile> CompareFolders(List<FileAt> a, List<FileAt> b)
    {
        var byPath = b.ToDictionary(x => x.Path, StringComparer.Ordinal);
        var hashA = HashIndex(a);
        var hashB = HashIndex(b);
        var (filesA, filesB) = (a.Select(x => x.Identity).ToHashSet(), b.Select(x => x.Identity).ToHashSet());
        var list = new List<CompareFile>(a.Count + b.Count);
        foreach (var x in a)
        {
            if (!byPath.Remove(x.Path, out var y))
            {
                list.Add(new CompareFile(x.Path, x.Size, "missing", null, null, null, x.Hash is not null, null, null, x.Id, x.MTime, Elsewhere(hashB, x.Hash)?.Path, Elsewhere(hashB, x.Hash)?.Id, filesB.Contains(x.Identity)));
                continue;
            }

            var hashed = x.Hash is not null && y.Hash is not null;
            var (state, crc) = x.Size != y.Size ? ("differs", (string?)null)
                : hashed && x.Hash != y.Hash ? ("corrupt", null)
                : ("matched", hashed ? "match" : "unchecked");
            list.Add(new CompareFile(x.Path, x.Size, state, y.RelPath, y.Id, y.Size, x.Hash is not null, crc, y.MTime, x.Id, x.MTime, null, Linked: x.Identity == y.Identity));
        }

        foreach (var y in byPath.Values)
        {
            list.Add(new CompareFile(y.Path, y.Size, "extra", y.RelPath, y.Id, y.Size, false, null, y.MTime, null, null, Elsewhere(hashA, y.Hash)?.Path, Elsewhere(hashA, y.Hash)?.Id, filesA.Contains(y.Identity)));
        }

        list.Sort((p, q) => string.CompareOrdinal(p.Path, q.Path));
        return list;
    }

    private static Dictionary<string, FileAt> HashIndex(List<FileAt> files)
    {
        var d = new Dictionary<string, FileAt>(StringComparer.Ordinal);
        foreach (var f in files.Where(f => f.Hash is not null && f.Size > 0).OrderBy(f => f.Path, StringComparer.Ordinal))
        {
            d.TryAdd(f.Hash!, f);
        }

        return d;
    }

    private static FileAt? Elsewhere(Dictionary<string, FileAt> other, string? hash) => hash is not null && other.TryGetValue(hash, out var p) ? p : null;
}

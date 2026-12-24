using ANalyze.Actions;
using ANalyze.Domain;
using ANalyze.Infrastructure.Data;
using ANalyze.Infrastructure.Roots;
using ANalyze.Scanner;
using ANalyze.Web.Api;
using ANalyze.Web.Infrastructure;

namespace ANalyze.Web.Endpoints;

public static class DuplicateEndpoints
{
    public sealed record Member(long Id, int RootId, string RootName, string RelPath, long MTime, int NLink, string Identity);

    /// <param name="Members">The oldest ones (of a large group: any); <paramref name="Copies"/> or more names exist.</param>
    /// <param name="Wasted">What removing copies in the scope (the chosen root or folder; everywhere without one) frees, one copy staying somewhere.</param>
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
                _ => all.OrderByDescending(g => g.Wasted).ThenBy(g => g.Hash),
            };
            var page = ordered.Skip(Math.Max(0, offset ?? 0)).Take(Math.Clamp(limit ?? 50, 1, 500)).ToList();
            using var c = database.Open();
            var groups = ReadGroups(c, page, Math.Clamp(members ?? 200, 1, 1000), rootId, path, roots);
            // `updating`: the list may still hold groups a job has just resolved; "refreshed" follows.
            return new { groups, total = (long)all.Length, wasted = all.Sum(g => g.Wasted), updating = !filtered && caches.IsRefreshing(key) };
        });

        // Every copy of one group.
        api.MapGet("/duplicates/{hash}/members", (string hash, DbSetup database, RootRegistry roots) =>
        {
            using var c = database.Open();
            return Sql.Query(c, $"SELECT {MemberColumns} FROM Entries WHERE FullHash = @h AND IsDir = FALSE AND IsSymlink = FALSE ORDER BY MTime, Id LIMIT 1000", r => ReadMember(r, roots).Member, ("@h", hash));
        });

        // Pairs of folders that share many identical files: usually a copied backup or an extracted archive. Each side carries its
        // own files (directly inside, not below) as `ownFiles`/`ownBytes`; `similarity` is the shared bytes over the larger side's, so
        // 1 means the same files and 0.9 a near copy. sort=similar ranks by it (among the pairs sharing the most bytes), min drops the
        // pairs below a similarity.
        api.MapGet("/duplicates/folders", async (int? limit, string? sort, double? min, DbSetup database, RootRegistry roots, Caches caches) =>
        {
            var found = await caches.JsonAsync("duplicate-folders", () => Task.FromResult<object>(SimilarFolders(database, roots)), fresh: true);
            var pairs = found!.Value.EnumerateArray().Where(p => p.GetProperty("similarity").GetDouble() >= (min ?? 0));
            if (sort == "similar")
            {
                // Stable: pairs as alike stay ordered by shared bytes.
                pairs = pairs.OrderByDescending(p => p.GetProperty("similarity").GetDouble());
            }

            return pairs.Take(Math.Clamp(limit ?? 30, 1, 200)).ToList();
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

        // A plan from a comparison: `keep` keeps its files, their copies in `other` go (or become hard links); `merge` also moves the
        // files only `other` has into `keep`. See FolderPicks for the rules.
        api.MapPost("/duplicates/compare/plan", async (FolderPlanBody body, DbSetup database, RootRegistry roots, PlanBuilder builder, CancellationToken ct) =>
        {
            CompareSide? keep, other;
            List<FolderPick> picks;
            using (var c = database.Open())
            {
                (keep, other) = (FolderOf(c, body.Keep, roots), FolderOf(c, body.Other, roots));
                if (keep is null || other is null)
                {
                    return Results.NotFound();
                }

                if (keep.Id == other.Id)
                {
                    return Results.Problem("Both sides are the same folder.", statusCode: 400);
                }

                var (files, capped) = Compare(c, keep, other);
                if (capped)
                {
                    return Results.Problem($"A folder has more than {MaxCompareFiles:N0} files: plan from smaller folders.", statusCode: 400);
                }

                picks = FolderPicks(files, keep, other, body);
            }

            var name = string.IsNullOrWhiteSpace(body.Name) ? $"{(body.Merge ? "Merge" : "Dedupe")} {Name(other)}, keep {Name(keep)}" : body.Name;
            return await PlanEndpoints.Added(() => builder.PlanFolderAsync(body.PlanId, name, picks, body.Op, ct));
        });

        // Content hashes now for the files the comparison could compare by size only, so it can tell copies from other versions.
        api.MapPost("/duplicates/compare/hash", (FolderHashBody body, DbSetup database, RootRegistry roots, ScanQueue queue) =>
        {
            using var c = database.Open();
            var (a, b) = (FolderOf(c, body.A, roots), FolderOf(c, body.B, roots));
            if (a is null || b is null)
            {
                return Results.NotFound();
            }

            var (la, lb) = (FilesBelow(c, a, Inner(a, b)).Files, FilesBelow(c, b, Inner(b, a)).Files);
            // Only a file with one of the same size on the other side can turn out to be a copy.
            var (sizesA, sizesB) = (la.Select(f => f.Size).ToHashSet(), lb.Select(f => f.Size).ToHashSet());
            var ids = la.Where(f => sizesB.Contains(f.Size)).Concat(lb.Where(f => sizesA.Contains(f.Size))).Where(f => f.Hash is null && f.Size > 0).Select(f => f.Id).Distinct().ToList();
            if (ids.Count > 0)
            {
                queue.Enqueue(new ScanRequest(Reason: "Hashing two folders") { HashFiles = ids });
            }

            return Results.Ok(new { queued = ids.Count });
        });
    }

    public sealed record FolderHashBody(long A, long B);

    /// <param name="Keep">The folder that keeps its files (entry id; a file stands for its folder).</param>
    /// <param name="Other">The folder whose copies go.</param>
    /// <param name="Moved">Also the copies kept under another path.</param>
    /// <param name="Merge">Also move the files only the other folder has into the kept one, at the same path below it.</param>
    /// <param name="Dir">Only files in this folder below the two.</param>
    /// <param name="Paths">Only these files (paths below the folders).</param>
    /// <param name="Differing">
    /// What happens to files at the same path with other content: <c>leave</c> both, keep the version of the <c>keep</c> or <c>other</c>
    /// folder, the <c>newer</c> or <c>larger</c> one, or <c>both</c> (the other one moves in with " (2)" in its name). The kept folder ends up
    /// with the chosen version; the one not chosen goes to the trash.
    /// </param>
    /// <param name="KeepReplaced">Path template for a version of the kept folder that is replaced, instead of the trash.</param>
    public sealed record FolderPlanBody(long Keep, long Other, ActionOp Op = ActionOp.Trash, bool Moved = true, bool Merge = false, string? Dir = null,
        IReadOnlyList<string>? Paths = null, int? PlanId = null, string? Name = null, string? Differing = null, string? KeepReplaced = null);

    private static string Name(CompareSide s) => $"{s.Root}/{s.RelPath}".TrimEnd('/');

    /// <summary>
    /// What a plan does with the other folder's files (the comparison has the kept folder as a, the other as b; the UI counts by the
    /// same rules, lib/folderDedupe.ts): one whose content the kept folder has, at the same path or elsewhere, is removed; with merge one
    /// that is nowhere in the kept folder moves there; other versions of a file as <see cref="FolderPlanBody.Differing"/> says. Hard links to the kept file and empty files have nothing to save.
    /// </summary>
    private static List<FolderPick> FolderPicks(List<CompareFile> files, CompareSide keep, CompareSide other, FolderPlanBody body)
    {
        var below = string.IsNullOrEmpty(body.Dir?.Trim('/')) ? "" : body.Dir.Trim('/') + "/";
        var only = body.Paths is { } p ? p.ToHashSet(StringComparer.Ordinal) : null;
        string Target(CompareFile f) => keep.RelPath.Length == 0 ? f.Path : keep.RelPath + "/" + f.Path;
        static string? Side(long others, long kept) => others > kept ? "other" : others < kept ? "keep" : null;
        var picks = new List<FolderPick>();
        foreach (var f in files)
        {
            if (f.EntryId is not { } id || f.Linked || !f.Path.StartsWith(below, StringComparison.Ordinal) || only?.Contains(f.Path) == false)
            {
                continue;
            }

            if (f is { State: "matched", Crc: "match", Size: > 0, SourceId: { } same })
            {
                picks.Add(new FolderPick(id, same, null));
            }
            else if (f is { State: "extra", ElsewhereId: { } elsewhere })
            {
                if (body.Moved)
                {
                    picks.Add(new FolderPick(id, elsewhere, null));
                }
            }
            else if (f.State == "extra" && body.Merge)
            {
                picks.Add(new FolderPick(id, null, Target(f)) { MoveRootId = keep.RootId });
            }
            else if (f is { State: "differs" or "corrupt", SourceId: { } kept })
            {
                // Equally new or large: nothing says which one to take.
                var choice = body.Differing switch
                {
                    "newer" => Side(f.DiskMTime ?? 0, f.SourceMTime ?? 0),
                    "larger" => Side(f.DiskSize ?? 0, f.Size),
                    var c => c,
                };
                var pick = choice switch
                {
                    "keep" => new FolderPick(id, kept, null) { OtherVersion = true },
                    "other" => new FolderPick(id, null, Target(f)) { MoveRootId = keep.RootId, OnConflict = ConflictPolicy.Overwrite, KeepReplaced = body.KeepReplaced },
                    "both" => new FolderPick(id, null, Target(f)) { MoveRootId = keep.RootId, OnConflict = ConflictPolicy.Rename },
                    _ => null,
                };
                if (pick is not null)
                {
                    picks.Add(pick);
                }
            }
        }

        return picks;
    }

    /// <summary>A set of identical files; the hash as a number, because there can be hundreds of thousands in memory.</summary>
    /// <param name="Outside">Copies with a name outside the scope: removing files in the scope does not free these.</param>
    private readonly record struct Found(UInt128 Hash, long Size, int Copies, int Outside)
    {
        public long Wasted => WastedBy(Size, Copies, Outside);
    }

    /// <summary>One copy always stays: one outside the scope when there is any, else one of the scope's own.</summary>
    private static long WastedBy(long size, int copies, int outside) => (copies - Math.Max(1, outside)) * size;

    private const string MemberColumns = $"Id, RootId, RelPath, MTime, NLink, {Sql.Identity}, FullHash, Size, ParentId";

    private static (string Hash, long Size, long? Folder, Member Member) ReadMember(System.Data.Common.DbDataReader r, RootRegistry roots) =>
        (r.GetString(6), r.GetInt64(7), r.NullableLong(8), new Member(r.GetInt64(0), r.GetInt32(1), roots.Get(r.GetInt32(1))?.Name ?? "?", r.GetString(2), r.GetInt64(3), r.GetInt32(4), r.GetString(5)));

    /// <summary>
    /// The groups with their files as of now: one that lost its copies since the groups were found is left out. Of a group with more
    /// copies than are shown only some are read; it may have many thousands.
    /// </summary>
    private static List<Group> ReadGroups(System.Data.Common.DbConnection c, List<Found> found, int shown, int? rootId, string? path, RootRegistry roots)
    {
        var most = Math.Max(shown, Probe);
        var folder = path?.Trim('/') is { Length: > 0 } p ? p + "/" : "";
        bool Outside(Member m) => rootId is { } root && (m.RootId != root || !m.RelPath.StartsWith(folder, StringComparison.Ordinal));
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
            var outside = large ? f.Outside : g.Where(m => Outside(m.Member)).Select(m => m.Member.Identity).Distinct().Count();
            var other = g.FirstOrDefault(m => m.Folder != g[0].Folder).Member;
            groups.Add(new Group(hash, size, copies, WastedBy(size, copies, outside), [.. g.Take(shown).Select(m => m.Member)], large || g.Count > shown, other is null ? null : [g[0].Member.Id, other.Id]));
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
        var outside = scope.Length == 0 ? "0" : $"COUNT(DISTINCT CASE WHEN NOT (TRUE{scope.Replace("s.", "", StringComparison.Ordinal)}) THEN {Sql.Identity} END)";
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
            SELECT FullHash, MAX(Size), COUNT(DISTINCT {Sql.Identity}), {outside} FROM {from}
            WHERE {repeated}{inScope} AND IsDir = FALSE AND IsSymlink = FALSE
            GROUP BY FullHash HAVING COUNT(DISTINCT {Sql.Identity}) > 1
            """, r => new Found(UInt128.Parse(r.GetString(0), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture), r.GetInt64(1), r.GetInt32(2), r.GetInt32(3)), args)];
        }
        catch (System.Data.Common.DbException e) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException("The search was cancelled", e, ct);
        }
    }

    /// <summary>Copies of one content paired with each other at most: pairs grow with the square, and a file found everywhere says little about two folders.</summary>
    private const int MaxPaired = 200;

    /// <summary>Folder pairs kept (the ones sharing the most bytes), for sorting and filtering by similarity.</summary>
    private const int MaxPairs = 1000;

    private static List<object> SimilarFolders(DbSetup database, RootRegistry roots)
    {
        using var c = database.Open();
        // Paired here rather than by a self-join, which looks up every copy once per copy, all over the disk.
        var copies = new Dictionary<UInt128, (long Size, int Seen, Dictionary<long, List<(long, long)>> Folders)>();
        Sql.Query(c, $"SELECT FullHash, ParentId, Size, Inode, Dev, Id FROM Entries{c.NotIndexed()} WHERE FullHash IN ({Sql.RepeatedHashes}) AND IsDir = FALSE AND Size > 0 AND ParentId IS NOT NULL", r =>
        {
            var hash = UInt128.Parse(r.GetString(0), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
            var found = copies.TryGetValue(hash, out var known) ? known : (r.GetInt64(2), 0, []);
            if (found.Seen < MaxPaired)
            {
                var folder = r.GetInt64(1);
                if (!found.Folders.TryGetValue(folder, out var list))
                {
                    found.Folders[folder] = list = [];
                }

                // A file without an inode number is its own identity.
                var inode = r.GetInt64(3);
                list.Add(inode == 0 ? (-1, -r.GetInt64(5)) : (r.GetInt64(4), inode));
                copies[hash] = (found.Size, found.Seen + 1, found.Folders);
            }

            return false;
        });
        var pairs = new Dictionary<(long A, long B), (long Files, long Bytes)>();
        foreach (var (size, _, byFolder) in copies.Values)
        {
            var folders = byFolder.ToList();
            for (var i = 0; i < folders.Count; i++)
            {
                for (var k = i + 1; k < folders.Count; k++)
                {
                    var (x, y) = (folders[i], folders[k]);
                    // Each file once, however many copies the other folder holds; hard links between the two are one file already.
                    var shared = Math.Min(x.Value.Count(f => !y.Value.Contains(f)), y.Value.Count(f => !x.Value.Contains(f)));
                    if (shared == 0)
                    {
                        continue;
                    }

                    ref var p = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(pairs, (Math.Min(x.Key, y.Key), Math.Max(x.Key, y.Key)), out _);
                    p = (p.Files + shared, p.Bytes + (shared * size));
                }
            }
        }

        var rows = pairs.OrderByDescending(p => p.Value.Bytes).ThenBy(p => p.Key).Take(MaxPairs).Select(p => (p.Key.A, p.Key.B, p.Value.Files, p.Value.Bytes)).ToList();
        var info = new Dictionary<long, (long Id, int RootId, string RelPath, long Files, long Size)>();
        var own = new Dictionary<long, (long Files, long Bytes)>();
        foreach (var chunk in rows.SelectMany(r => new[] { r.A, r.B }).Distinct().Chunk(500))
        {
            var list = string.Join(",", chunk);
            foreach (var d in Sql.Query(c, $"SELECT Id, RootId, RelPath, FileCount, TotalSize FROM Entries WHERE Id IN ({list})",
                r => (Id: r.GetInt64(0), RootId: r.GetInt32(1), RelPath: r.GetString(2), Files: r.GetInt64(3), Size: r.GetInt64(4))))
            {
                info[d.Id] = d;
            }

            foreach (var o in Sql.Query(c, $"SELECT ParentId, COUNT(*), COALESCE(SUM(Size), 0) FROM Entries WHERE ParentId IN ({list}) AND IsDir = FALSE AND IsSymlink = FALSE GROUP BY ParentId",
                r => (Id: r.GetInt64(0), Files: r.GetInt64(1), Bytes: r.GetInt64(2))))
            {
                own[o.Id] = (o.Files, o.Bytes);
            }
        }

        object Dir(long id)
        {
            var (ownFiles, ownBytes) = own.GetValueOrDefault(id);
            return info.TryGetValue(id, out var d)
                ? new { id, d.RootId, root = roots.Get(d.RootId)?.Name, d.RelPath, d.Files, d.Size, ownFiles, ownBytes }
                : new { id, RootId = 0, root = (string?)null, RelPath = "?", Files = 0L, Size = 0L, ownFiles, ownBytes };
        }

        double Similarity(long a, long b, long shared) =>
            Math.Round(Math.Min(1, (double)shared / Math.Max(1, Math.Max(own.GetValueOrDefault(a).Bytes, own.GetValueOrDefault(b).Bytes))), 4);
        return [.. rows.Select(r => new { a = Dir(r.A), b = Dir(r.B), sharedFiles = r.Files, sharedBytes = r.Bytes, similarity = Similarity(r.A, r.B, r.Bytes) })];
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

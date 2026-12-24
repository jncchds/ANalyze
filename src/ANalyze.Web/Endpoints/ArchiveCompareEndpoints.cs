using System.Data.Common;
using ANalyze.Actions;
using ANalyze.Domain;
using ANalyze.Infrastructure.Data;
using ANalyze.Infrastructure.Roots;
using ANalyze.Scanner;
using ANalyze.Web.Api;
using ANalyze.Web.Infrastructure;
using Microsoft.AspNetCore.StaticFiles;

namespace ANalyze.Web.Endpoints;

/// <summary>What is inside archives: opening a file of one, extracting one, and comparing two archives with each other.</summary>
public static class ArchiveCompareEndpoints
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    /// <param name="Destination">Folder below the root the files go to; default: a new folder with the archive's name next to it.</param>
    /// <param name="Members">Only these files (paths in the archive).</param>
    public sealed record ExtractBody(string? Destination = null, int? RootId = null, IReadOnlyList<string>? Members = null, int? PlanId = null, string? Name = null);

    /// <summary>Removes the archive <see cref="Remove"/>, because <see cref="Keep"/> holds every file of it.</summary>
    public sealed record ContainedBody(long Remove, long Keep, ActionOp Op = ActionOp.Trash, int? PlanId = null);

    /// <param name="Tested">When every file in it was last read and compared with its CRC32; <see cref="BadMembers"/> of them were damaged.</param>
    public sealed record ArchiveSide(long Id, int RootId, string? Root, string RelPath, long Size, long MTime, string? Hash, int Files, long Bytes, long? TestedAt, int BadMembers);

    public static void MapArchiveCompareEndpoints(this RouteGroupBuilder api)
    {
        // One file of an archive, extracted into the data folder on first use. The path must be one the index lists for the archive.
        api.MapGet("/archives/{id:long}/member", async (long id, string path, bool? download, DbSetup database, RootRegistry roots, MemberCache cache, CancellationToken ct) =>
        {
            (int Root, string Rel, string Name, long Size, long MTime) a;
            StoredMember? member;
            using (var c = database.Open())
            {
                a = Sql.Query(c, "SELECT e.RootId, e.RelPath, e.Name, e.Size, e.MTime FROM Entries e JOIN ArchiveListings l ON l.EntryId = e.Id WHERE e.Id = @id AND e.IsDir = FALSE",
                    r => (r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4)), ("@id", id)).FirstOrDefault();
                member = a.Name is null ? null : Sql.Query(c, "SELECT Path, Name, Size, Crc FROM ArchiveMembers WHERE ArchiveId = @a AND Path = @p",
                    r => new StoredMember(r.GetString(0), r.GetString(1), r.GetInt64(2), r.NullableLong(3)), ("@a", id), ("@p", path)).FirstOrDefault();
            }

            if (member is null || a.Name is null)
            {
                return Results.NotFound();
            }

            if (member.Size > MemberCache.MaxFile)
            {
                return Results.Problem("This file is too large to open from the archive: extract it instead.", statusCode: 413);
            }

            string file;
            try
            {
                file = await cache.GetAsync(id, a.Size, a.MTime, roots.ResolveForRead(a.Root, a.Rel), a.Name, member.Path, member.Size, ct);
            }
            catch (Exception e) when (e is FileNotFoundException or KeyNotFoundException or UnauthorizedAccessException)
            {
                return Results.NotFound();
            }
            catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
            {
                return Results.Problem("The file cannot be read from the archive: " + e.Message, statusCode: 422);
            }

            var name = member.Path[(member.Path.LastIndexOf('/') + 1)..];
            var type = FileEndpoints.SafeType(ContentTypes.TryGetContentType(name, out var t) ? t : "application/octet-stream", download == true);
            return Results.File(file, type, download == true ? name : null, enableRangeProcessing: true, lastModified: DateTimeOffset.FromUnixTimeSeconds(a.MTime));
        });

        // Draft plan that extracts an archive (or some of its files) to a folder.
        api.MapPost("/archives/{id:long}/extract", async (long id, ExtractBody body, DbSetup database, RootRegistry roots, PlanBuilder builder, CancellationToken ct) =>
        {
            ArchiveSide? a;
            List<StoredMember> members;
            using (var c = database.Open())
            {
                a = SideOf(c, id, roots);
                members = a is null ? [] : ExtractionMatcher.LoadMembers(c, id);
            }

            if (a is null)
            {
                return Results.Problem("This archive has not been listed (scan it first), or it cannot be read.", statusCode: 404);
            }

            string destination;
            if (string.IsNullOrWhiteSpace(body.Destination))
            {
                destination = DefaultFolder(a.RelPath, members);
            }
            else
            {
                destination = body.Destination.Trim().Trim('/');
                if (destination.Split('/').Any(s => s is "" or "." or "..") && destination.Length > 0)
                {
                    return Results.Problem("The destination is not a folder below the root.", statusCode: 400);
                }
            }

            var only = body.Members?.ToHashSet(StringComparer.Ordinal);
            var rootId = body.RootId ?? a.RootId;
            var picks = members.Where(m => only?.Contains(m.Path) != false)
                .Select(m => new ArchivePick(id, m.Path, m.Size, m.Crc, rootId, destination.Length == 0 ? m.Path : destination + "/" + m.Path, null)).ToList();
            var name = string.IsNullOrWhiteSpace(body.Name) ? $"Extract {FileName(a.RelPath)}" : body.Name;
            return await PlanEndpoints.Added(() => builder.PlanArchiveAsync(body.PlanId, name, picks, null, ct));
        });

        // Two archives file by file, in the same shape as comparing two folders; b's files are the "target" side.
        api.MapGet("/archives/compare", (long a, long b, DbSetup database, RootRegistry roots) =>
        {
            using var c = database.Open();
            var (sa, sb) = (SideOf(c, a, roots), SideOf(c, b, roots));
            if (sa is null || sb is null)
            {
                return Results.NotFound();
            }

            var (ma, mb) = (ExtractionMatcher.LoadMembers(c, a), ExtractionMatcher.LoadMembers(c, b));
            return Results.Ok(new { a = sa, b = sb, files = Compare(ma, mb), aInB = ArchiveContents.Holds(mb, ma), bInA = ArchiveContents.Holds(ma, mb) });
        });

        // Pairs of archives that share files (same size and CRC32), the most shared bytes first.
        // ?contained=true: only those where one holds every file of the other; ?id=: only those with this archive.
        api.MapGet("/archives/overlaps", async (int? limit, bool? contained, long? id, DbSetup database, RootRegistry roots, Caches caches) =>
        {
            var found = await caches.JsonAsync("archive-overlaps", () => Task.FromResult<object>(Overlaps(database, roots)), fresh: true);
            return found!.Value.EnumerateArray()
                .Where(p => contained != true || p.GetProperty("aInB").GetBoolean() || p.GetProperty("bInA").GetBoolean())
                .Where(p => id is null || p.GetProperty("a").GetProperty("id").GetInt64() == id || p.GetProperty("b").GetProperty("id").GetInt64() == id)
                .Take(Math.Clamp(limit ?? 100, 1, MaxPairs)).ToList();
        });

        api.MapPost("/archives/contained/plan", async (ContainedBody body, DbSetup database, RootRegistry roots, PlanBuilder builder, CancellationToken ct) =>
        {
            ArchiveSide? keep, remove;
            using (var c = database.Open())
            {
                (keep, remove) = (SideOf(c, body.Keep, roots), SideOf(c, body.Remove, roots));
                if (keep is null || remove is null)
                {
                    return Results.NotFound();
                }

                if (keep.Id == remove.Id || !ArchiveContents.Holds(ExtractionMatcher.LoadMembers(c, keep.Id), ExtractionMatcher.LoadMembers(c, remove.Id)))
                {
                    return Results.Problem("The other archive does not hold every file of this one.", statusCode: 400);
                }
            }

            if (keep.BadMembers > 0)
            {
                return Results.Problem("The archive to keep has damaged files.", statusCode: 400);
            }

            var pick = new ArchiveRemoval(remove.Id, keep.Id, null, keep.RootId, keep.RelPath,
                Warning: keep.TestedAt is null ? "The archive that stays was never tested" : null);
            return await PlanEndpoints.Added(() => builder.PlanArchiveRemovalAsync(body.PlanId, $"Remove {FileName(remove.RelPath)}, inside {FileName(keep.RelPath)}", [pick], body.Op, ct));
        });
    }

    private const int MaxPairs = 1000;

    /// <summary>Archives sharing one content paired with each other at most.</summary>
    private const int MaxPaired = 100;

    private static ArchiveSide? SideOf(DbConnection c, long id, RootRegistry roots) => Sql.Query(c, """
        SELECT e.Id, e.RootId, e.RelPath, e.Size, e.MTime, e.FullHash, l.Files, l.FileBytes, l.TestedAt, l.BadMembers
        FROM Entries e JOIN ArchiveListings l ON l.EntryId = e.Id WHERE e.Id = @id AND l.Error IS NULL
        """, r => new ArchiveSide(r.GetInt64(0), r.GetInt32(1), roots.Get(r.GetInt32(1))?.Name, r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.NullableString(5),
        r.GetInt32(6), r.GetInt64(7), r.NullableLong(8), r.GetInt32(9)), ("@id", id)).FirstOrDefault();

    private static string FileName(string rel) => rel[(rel.LastIndexOf('/') + 1)..];

    /// <summary>A folder named after the archive next to it; just the archive's folder when everything in it is in such a folder already.</summary>
    internal static string DefaultFolder(string archiveRelPath, IReadOnlyList<StoredMember> members)
    {
        var name = FileName(archiveRelPath);
        var parent = archiveRelPath.Length > name.Length ? archiveRelPath[..^(name.Length + 1)] : "";
        var stem = Path.GetFileNameWithoutExtension(name);
        if (stem.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^4];
        }

        // An archive without an extension would get its own name.
        stem = stem.Length == 0 || stem == name ? name + " files" : stem;
        return members.Count > 0 && TopFolder(members) == stem ? parent : parent.Length == 0 ? stem : parent + "/" + stem;
    }

    /// <summary>The single folder everything in the archive is in, if there is one.</summary>
    private static string? TopFolder(IReadOnlyList<StoredMember> members)
    {
        var i = members.Count == 0 ? -1 : members[0].Path.IndexOf('/', StringComparison.Ordinal);
        if (i < 0)
        {
            return null;
        }

        var top = members[0].Path[..(i + 1)];
        return members.All(m => m.Path.StartsWith(top, StringComparison.Ordinal)) ? top[..i] : null;
    }

    /// <summary>
    /// Pairs the files by path — ignoring a single folder around everything in either archive when that pairs more — and says for the rest
    /// where the other archive has the same content.
    /// </summary>
    internal static List<DuplicateEndpoints.CompareFile> Compare(List<StoredMember> a, List<StoredMember> b)
    {
        static Dictionary<string, StoredMember> By(List<StoredMember> list, int cut)
        {
            var d = new Dictionary<string, StoredMember>(StringComparer.Ordinal);
            list.ForEach(m => d[m.Path[cut..]] = m);
            return d;
        }

        var (cutA, cutB) = (TopFolder(a) is { } ta ? ta.Length + 1 : 0, TopFolder(b) is { } tb ? tb.Length + 1 : 0);
        var (left, right) = (By(a, 0), By(b, 0));
        var best = left.Keys.Count(right.ContainsKey);
        foreach (var (ca, cb) in new[] { (cutA, cutB), (cutA, 0), (0, cutB) }.Where(x => x != (0, 0)).Distinct())
        {
            var (x, y) = (By(a, ca), By(b, cb));
            var paired = x.Keys.Count(y.ContainsKey);
            if (paired > best)
            {
                (left, right, best) = (x, y, paired);
            }
        }

        static Dictionary<(long, long?), string> Contents(List<StoredMember> list)
        {
            var d = new Dictionary<(long, long?), string>();
            foreach (var m in list.Where(m => m.Size > 0 && m.Crc is not null).OrderBy(m => m.Path, StringComparer.Ordinal))
            {
                d.TryAdd((m.Size, m.Crc), m.Path);
            }

            return d;
        }

        var (inA, inB) = (Contents(a), Contents(b));
        var files = new List<DuplicateEndpoints.CompareFile>();
        foreach (var (path, x) in left)
        {
            if (!right.Remove(path, out var y))
            {
                files.Add(new(x.Path, x.Size, "missing", null, null, null, x.Crc is not null, null, null, null, null, inB.GetValueOrDefault((x.Size, x.Crc))));
                continue;
            }

            var known = x.Crc is not null && y.Crc is not null;
            var (state, crc) = x.Size != y.Size ? ("differs", (string?)null) : known && x.Crc != y.Crc ? ("corrupt", null) : ("matched", known || x.Size == 0 ? "match" : "unchecked");
            files.Add(new(x.Path, x.Size, state, y.Path, null, y.Size, x.Crc is not null, crc, null, null, null, null));
        }

        files.AddRange(right.Values.Select(y => new DuplicateEndpoints.CompareFile(y.Path, y.Size, "extra", y.Path, null, y.Size, false, null, null, null, null, inA.GetValueOrDefault((y.Size, y.Crc)))));
        files.Sort((p, q) => string.CompareOrdinal(p.Path, q.Path));
        return files;
    }

    private static List<object> Overlaps(DbSetup database, RootRegistry roots)
    {
        using var c = database.Open();
        var pairs = new Dictionary<(long A, long B), (int Files, long Bytes)>();
        var archives = new List<long>();
        (long Size, long Crc) current = (-1, 0);
        void Flush()
        {
            for (var i = 0; i < archives.Count; i++)
            {
                for (var k = i + 1; k < archives.Count; k++)
                {
                    ref var p = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(pairs, (archives[i], archives[k]), out _);
                    p = (p.Files + 1, p.Bytes + current.Size);
                }
            }

            archives.Clear();
        }

        // Each content once per archive, so that counts can be compared with the archive's own number of contents below.
        using (var q = c.CreateCommand())
        {
            q.CommandText = """
                SELECT DISTINCT m.Size, m.Crc, m.ArchiveId FROM ArchiveMembers m
                JOIN (SELECT Size, Crc FROM ArchiveMembers WHERE Size > 0 AND Crc IS NOT NULL GROUP BY Size, Crc HAVING COUNT(DISTINCT ArchiveId) > 1) g
                  ON g.Size = m.Size AND g.Crc = m.Crc
                ORDER BY m.Size, m.Crc, m.ArchiveId
                """;
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                var content = (r.GetInt64(0), r.GetInt64(1));
                if (content != current)
                {
                    Flush();
                    current = content;
                }

                if (archives.Count < MaxPaired)
                {
                    archives.Add(r.GetInt64(2));
                }
            }

            Flush();
        }

        var top = pairs.OrderByDescending(p => p.Value.Bytes).ThenBy(p => p.Key).Take(MaxPairs).ToList();
        var ids = top.SelectMany(p => new[] { p.Key.A, p.Key.B }).Distinct().ToList();
        var sides = new Dictionary<long, ArchiveSide>();
        // Contents with a CRC32, and files without one (those cannot be shown to be elsewhere).
        var own = new Dictionary<long, (long Contents, long Unknown)>();
        foreach (var id in ids)
        {
            if (SideOf(c, id, roots) is { } side)
            {
                sides[id] = side;
            }

            var contents = Sql.Scalar<long>(c, "SELECT COUNT(*) FROM (SELECT DISTINCT Size, Crc FROM ArchiveMembers WHERE ArchiveId = @a AND Size > 0 AND Crc IS NOT NULL) g", ("@a", id));
            var unknown = Sql.Scalar<long>(c, "SELECT COUNT(*) FROM ArchiveMembers WHERE ArchiveId = @a AND Size > 0 AND Crc IS NULL", ("@a", id));
            own[id] = (contents, unknown);
        }

        bool Inside(long id, int shared) => own[id] is { Unknown: 0 } o && o.Contents == shared;
        return [.. top.Where(p => sides.ContainsKey(p.Key.A) && sides.ContainsKey(p.Key.B)).Select(p =>
        {
            var (a, b) = (sides[p.Key.A], sides[p.Key.B]);
            return new { a, b, sharedFiles = p.Value.Files, sharedBytes = p.Value.Bytes, aInB = Inside(a.Id, p.Value.Files), bInA = Inside(b.Id, p.Value.Files), identical = a.Hash is not null && a.Hash == b.Hash };
        })];
    }
}

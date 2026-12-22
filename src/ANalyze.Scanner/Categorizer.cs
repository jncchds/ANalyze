using ANalyze.Domain;
using ANalyze.Infrastructure.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace ANalyze.Scanner;

/// <summary>
/// Applies the rule set to files. Precedence: manual &gt; rule &gt; AI. Tags are always recomputed from rules.
/// </summary>
public sealed class Categorizer(DbSetup database, IDbContextFactory<AnalyzeDbContext> dbf)
{
    private const int Page = 5000;

    public async Task<RuleEngine> LoadEngineAsync(CancellationToken ct)
    {
        await using var db = await dbf.CreateDbContextAsync(ct);
        return new RuleEngine(await db.Rules.AsNoTracking().ToListAsync(ct));
    }

    /// <summary>Re-evaluates rules for every file in scope. Returns how many files changed.</summary>
    public async Task<long> RunAsync(Scope scope, Action<long, long>? progress, CancellationToken ct)
    {
        var engine = await LoadEngineAsync(ct);
        using var db = database.Open();
        // Files get the result of these rules now: marks of any other rule set no longer hold.
        CategoryMarks.ClearOthers(db, engine.Fingerprint());
        return Run(db, engine, scope, progress, ct);
    }

    /// <summary>
    /// After a walk: evaluates only the files it added or changed, and those that got old enough for a "modified days" rule to see them
    /// differently, in roots whose other files are known to be up to date with these rules (<see cref="CategoryMarks"/>); every file
    /// in scope elsewhere. Returns how many files changed.
    /// </summary>
    internal static long RunIncremental(DbConnection db, RuleEngine engine, Scope scope, IReadOnlyDictionary<int, TouchedFiles> touched,
        Action<long, long>? progress, CancellationToken ct, Action? betweenPages = null)
    {
        var rules = engine.Fingerprint();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var rootIds = scope.RootId is { } one ? [one] : RootIds(db);
        var partial = new Dictionary<int, SortedSet<long>>();
        foreach (var root in rootIds)
        {
            var files = touched.GetValueOrDefault(root);
            if (!engine.UsesAccessTime && CategoryMarks.Baseline(CategoryMarks.Read(db, root), files) is { } mark && mark.Rules == rules && files is not { Ids: null })
            {
                partial[root] = AgedFiles(db, root, engine.ModifiedDays(), mark.At, now);
                partial[root].UnionWith(files?.Ids ?? []);
            }
        }

        foreach (var root in rootIds.Where(r => !partial.ContainsKey(r)))
        {
            CategoryMarks.Clear(db, root);
        }

        long changed = 0;
        var wholeRoots = string.IsNullOrEmpty(scope.SubPath);
        if (partial.Count == 0)
        {
            changed = Run(db, engine, scope, progress, ct, betweenPages);
        }
        else
        {
            foreach (var root in rootIds)
            {
                changed += partial.TryGetValue(root, out var ids)
                    ? RunFiles(db, engine, ids, now, progress, ct, betweenPages)
                    : Run(db, engine, scope.RootId is null ? new Scope(root, null) : scope, progress, ct, betweenPages);
            }
        }

        if (!engine.UsesAccessTime)
        {
            foreach (var root in rootIds.Where(r => wholeRoots || partial.ContainsKey(r)))
            {
                CategoryMarks.SetDone(db, root, new CategoryMark(rules, now));
            }
        }

        return changed;
    }

    private static List<int> RootIds(DbConnection db)
    {
        using var q = db.CreateCommand();
        q.CommandText = "SELECT Id FROM Roots ORDER BY Id";
        using var r = q.ExecuteReader();
        var list = new List<int>();
        while (r.Read())
        {
            list.Add(r.GetInt32(0));
        }

        return list;
    }

    /// <summary>Files that crossed one of the ages (in days) between two points in time; a day more on both sides covers every operator.</summary>
    private static SortedSet<long> AgedFiles(DbConnection db, int rootId, IReadOnlyList<long> days, long since, long now)
    {
        var ids = new SortedSet<long>();
        foreach (var d in days.Where(d => Math.Abs(d) < 1_000_000))
        {
            using var q = db.CreateCommand();
            q.CommandText = "SELECT Id FROM Entries WHERE IsDir = FALSE AND RootId = @r AND MTime >= @from AND MTime <= @to";
            q.Parameters.AddWithValue("@r", rootId);
            q.Parameters.AddWithValue("@from", since - ((d + 1) * 86400));
            q.Parameters.AddWithValue("@to", now - ((d - 1) * 86400));
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                ids.Add(r.GetInt64(0));
            }
        }

        return ids;
    }

    private sealed record Row(long Id, EntryFacts Facts, int? Cat, CategorySource Src, string? Tags);

    private const string Columns = "Id, Name, RelPath, Ext, Mime, Kind, Size, MTime, ATime, Depth, CategoryId, CategorySource, Tags";

    private static List<Row> ReadRows(DbCommand q)
    {
        var rows = new List<Row>();
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            rows.Add(new Row(r.GetInt64(0),
                new EntryFacts(r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
                    (FileKind)r.GetInt32(5), r.GetInt64(6), r.GetInt64(7), r.GetInt64(8), r.GetInt32(9)),
                r.IsDBNull(10) ? null : r.GetInt32(10), (CategorySource)r.GetInt32(11), r.IsDBNull(12) ? null : r.GetString(12)));
        }

        return rows;
    }

    private static long RunFiles(DbConnection db, RuleEngine engine, IReadOnlyCollection<long> ids, long now, Action<long, long>? progress, CancellationToken ct, Action? betweenPages)
    {
        long done = 0, changed = 0;
        foreach (var chunk in ids.Chunk(1000))
        {
            ct.ThrowIfCancellationRequested();
            using var q = db.CreateCommand();
            q.CommandText = $"SELECT {Columns} FROM Entries WHERE IsDir=FALSE AND Id IN ({string.Join(',', chunk)})";
            changed += Apply(db, engine, ReadRows(q), now);
            done += chunk.Length;
            progress?.Invoke(done, ids.Count);
            betweenPages?.Invoke();
        }

        return changed;
    }

    internal static long Run(DbConnection db, RuleEngine engine, Scope scope, Action<long, long>? progress, CancellationToken ct, Action? betweenPages = null)
    {
        long total;
        using (var c = db.CreateCommand())
        {
            c.CommandText = $"SELECT COUNT(*) FROM Entries WHERE IsDir=FALSE {scope.Sql}";
            scope.Bind(c);
            total = (long)c.ExecuteScalar()!;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long lastId = 0, done = 0, changed = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            using var q = db.CreateCommand();
            q.CommandText = $"SELECT {Columns} FROM Entries WHERE IsDir=FALSE AND Id > @last {scope.Sql} ORDER BY Id LIMIT {Page}";
            q.Parameters.AddWithValue("@last", lastId);
            scope.Bind(q);
            var rows = ReadRows(q);
            if (rows.Count == 0)
            {
                break;
            }

            lastId = rows[^1].Id;
            changed += Apply(db, engine, rows, now);
            done += rows.Count;
            progress?.Invoke(done, total);
            betweenPages?.Invoke();
        }

        return changed;
    }

    /// <summary>Evaluates and stores one page; only files whose category or tags change are written.</summary>
    private static long Apply(DbConnection db, RuleEngine engine, List<Row> rows, long now)
    {
        long changed = 0;
        using var tx = db.BeginTransaction();
        using var update = db.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE Entries SET CategoryId=@cat, CategorySource=@src, Tags=@tags WHERE Id=@id";
        foreach (var p in new[] { "@cat", "@src", "@tags", "@id" })
        {
            update.Parameters.AddWithValue(p, null);
        }

        foreach (var (id, facts, cat, src, tags) in rows)
        {
            var result = engine.Evaluate(facts, now);
            var newTags = result.Tags.Count == 0 ? null : "|" + string.Join('|', result.Tags) + "|";
            int? newCat;
            CategorySource newSrc;
            if (src == CategorySource.Manual)
            {
                (newCat, newSrc) = (cat, src);
            }
            else if (result.CategoryId is { } rc)
            {
                (newCat, newSrc) = (rc, CategorySource.Rule);
            }
            else if (src == CategorySource.Ai)
            {
                (newCat, newSrc) = (cat, src);
            }
            else
            {
                (newCat, newSrc) = (null, CategorySource.None);
            }

            if (newCat != cat || newSrc != src || newTags != tags)
            {
                update.Parameters["@cat"].Value = (object?)newCat ?? DBNull.Value;
                update.Parameters["@src"].Value = (int)newSrc;
                update.Parameters["@tags"].Value = (object?)newTags ?? DBNull.Value;
                update.Parameters["@id"].Value = id;
                update.ExecuteNonQuery();
                changed++;
            }
        }

        tx.Commit();
        return changed;
    }
}

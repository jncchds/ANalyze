using System.Collections.Concurrent;
using ANalyze.Domain;
using ANalyze.Infrastructure.Data;
using ANalyze.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace ANalyze.Web.Api;

/// <summary>
/// Pages of a search. How often and in which way the table is read matters more than anything else here: most filters need every
/// row. So a filter reads it once, for the ids, sizes and dates of all matches; they are kept a while (<see cref="RecentResults"/>),
/// and further pages and orders only read the rows they show. With more matches than <see cref="MaxKept"/>, or no filter at all, only
/// the total is kept and pages come from the database, where the index in sort order finds one after a few rows
/// (<see cref="SearchFilter.PageFromIndex"/>).
/// </summary>
public sealed class Searcher(AnalyzeDbContext db, RecentResults recent)
{
    /// <summary>Matches whose ids are kept in memory (24 bytes each).</summary>
    private const int MaxKept = 100_000;

    public sealed record Result(List<Entry> Items, long Total, long? TotalSize);

    private sealed class Matches
    {
        public long Total;
        public long TotalSize;

        /// <summary>Null when there are too many.</summary>
        public long[]? Ids;
        public long[] Sizes = [];
        public long[] MTimes = [];

        /// <summary>Ids in ascending order of a column.</summary>
        public ConcurrentDictionary<string, long[]> Orders { get; } = new();
    }

    private IQueryable<Entry> All => db.Entries.AsNoTracking();

    /// <param name="knownTotal">The total the first page returned: without a filter it is then not counted again (no total size).</param>
    public async Task<Result> FindAsync(SearchFilter filter, int? offset, int? limit, long? knownTotal, CancellationToken ct)
    {
        var (skip, take) = (Math.Max(0, offset ?? 0), Math.Clamp(limit ?? 100, 1, 1000));
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            // Another filter was chosen or the page left: stop reading for this one.
            using var stop = db.Database.GetDbConnection().InterruptOn(ct);
            if (filter.Everything && knownTotal is { } known)
            {
                return new Result(await PageAsync(filter, known, skip, take, ct), known, null);
            }

            var sort = filter.SortColumn;
            var m = await recent.GetAsync(("search", filter with { Sort = null, Asc = null }), async () =>
            {
                var found = filter.Everything ? await CountAsync(filter, ct) : await MatchAsync(filter, ct);
                return (found, (found.Ids?.Length ?? 0) * 40L);
            });
            if (m.Total <= skip)
            {
                return new Result([], m.Total, m.TotalSize);
            }

            var items = m.Ids is null ? await PageAsync(filter, m.Total, skip, take, ct) : await RowsAsync(await OrderedAsync(m, filter, sort, ct), filter.Asc == true, skip, take, ct);
            return new Result(items, m.Total, m.TotalSize);
        }
        catch (Exception e) when (ct.IsCancellationRequested && e is not OperationCanceledException)
        {
            throw new OperationCanceledException("The search was cancelled", e, ct);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>The filter on the table, read front to back when it needs every row (SQLite would walk an index, fetching each row from somewhere else).</summary>
    private IQueryable<Entry> Filtered(SearchFilter filter, bool fromIndex = false) =>
        filter.Apply(filter.NeedsScan && !fromIndex && db.Database.IsSqlite() ? db.Entries.FromSqlRaw("SELECT * FROM Entries NOT INDEXED").AsNoTracking() : All,
            db.ArchiveExtractions.AsNoTracking(), All);

    private async Task<Matches> CountAsync(SearchFilter f, CancellationToken ct)
    {
        var dirs = f.Folders;
        var agg = await Filtered(f).GroupBy(_ => 1)
            .Select(g => new { Count = g.LongCount(), Size = dirs ? g.Sum(e => e.TotalSize) : g.Sum(e => e.Size) })
            .FirstOrDefaultAsync(ct);
        return new Matches { Total = agg?.Count ?? 0, TotalSize = agg?.Size ?? 0 };
    }

    private async Task<Matches> MatchAsync(SearchFilter f, CancellationToken ct)
    {
        var dirs = f.Folders;
        var (ids, sizes, mtimes) = (new List<long>(), new List<long>(), new List<long>());
        await foreach (var e in Filtered(f).Select(e => new { e.Id, Size = dirs ? e.TotalSize : e.Size, e.MTime }).Take(MaxKept + 1).AsAsyncEnumerable().WithCancellation(ct))
        {
            ids.Add(e.Id);
            sizes.Add(e.Size);
            mtimes.Add(e.MTime);
        }

        // Too many to keep: the database adds them up much faster than they can be handed over one by one.
        return ids.Count > MaxKept
            ? await CountAsync(f, ct)
            : new Matches { Total = ids.Count, TotalSize = sizes.Sum(), Ids = [.. ids], Sizes = [.. sizes], MTimes = [.. mtimes] };
    }

    private async Task<long[]> OrderedAsync(Matches m, SearchFilter f, string sort, CancellationToken ct)
    {
        if (m.Orders.TryGetValue(sort, out var ids))
        {
            return ids;
        }

        // Sizes and dates are at hand; names and the like are sorted by the database, with its collation.
        if (sort is "size" or "mtime")
        {
            var keys = (long[])(sort == "size" ? m.Sizes : m.MTimes).Clone();
            ids = (long[])m.Ids!.Clone();
            Array.Sort(keys, ids);
        }
        else
        {
            ids = await (f with { Asc = true }).Order(Filtered(f)).Select(e => e.Id).ToArrayAsync(ct);
        }

        return m.Orders[sort] = ids;
    }

    /// <summary>The rows of one page of <paramref name="ids"/>; files deleted since are left out.</summary>
    private async Task<List<Entry>> RowsAsync(long[] ids, bool asc, int skip, int take, CancellationToken ct)
    {
        var page = (asc ? ids.Skip(skip) : ids.Reverse().Skip(skip)).Take(take).ToList();
        var rows = await All.Where(e => page.Contains(e.Id)).ToDictionaryAsync(e => e.Id, ct);
        return [.. page.Where(rows.ContainsKey).Select(id => rows[id])];
    }

    private async Task<List<Entry>> PageAsync(SearchFilter f, long total, int skip, int take, CancellationToken ct)
    {
        if (total <= skip)
        {
            return [];
        }

        var fromIndex = f.PageFromIndex(total, skip + take);
        return await f.Order(Filtered(f, fromIndex), fromIndex).Skip(skip).Take(take).ToListAsync(ct);
    }
}

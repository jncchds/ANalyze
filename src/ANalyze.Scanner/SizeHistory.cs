using System.Data.Common;
using ANalyze.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace ANalyze.Scanner;

/// <summary>
/// Thins out the folder size history (<c>DirSizeHistory</c>), which gets a row per folder with every full scan: per root every scan of
/// the last week stays, then the last one of each day, and after three months the last one of each week.
/// </summary>
public static class SizeHistory
{
    private static readonly TimeSpan All = TimeSpan.FromDays(7);
    private static readonly TimeSpan Daily = TimeSpan.FromDays(90);

    /// <summary>Scans dropped per run at most: a long history is cleaned up over a few scans instead of holding up one.</summary>
    private const int MaxPerRun = 100;

    /// <summary>The scans to drop, oldest first. The newest two always stay: growth compares them.</summary>
    public static List<long> Superfluous(IEnumerable<(long ScanId, DateTimeOffset At)> scans, DateTimeOffset now)
    {
        var drop = new List<long>();
        var kept = new HashSet<(bool Weekly, long Period)>();
        foreach (var (id, at) in scans.OrderByDescending(s => s.ScanId).Skip(2))
        {
            var age = now - at;
            if (age <= All)
            {
                continue;
            }

            var day = at.UtcTicks / TimeSpan.TicksPerDay;
            var weekly = age > Daily;
            if (!kept.Add((weekly, weekly ? day / 7 : day)))
            {
                drop.Add(id);
            }
        }

        drop.Reverse();
        return drop;
    }

    public static void Thin(DbConnection conn, int rootId, DateTimeOffset now)
    {
        var at = new DateTimeOffsetToBinaryConverter();
        var scans = new List<(long, DateTimeOffset)>();
        using (var q = conn.CreateCommand())
        {
            // The root folder's own row stands for the scan: a short read of the (RootId, RelPath) index.
            q.CommandText = "SELECT ScanId, At FROM DirSizeHistory WHERE RootId = @root AND RelPath = ''";
            q.Parameters.AddWithValue("@root", rootId);
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                scans.Add((r.GetInt64(0), (DateTimeOffset)at.ConvertFromProvider(r.GetInt64(1))!));
            }
        }

        using var del = conn.CreateCommand();
        del.CommandText = "DELETE FROM DirSizeHistory WHERE ScanId = @scan AND RootId = @root";
        del.Parameters.AddWithValue("@scan", 0L);
        del.Parameters.AddWithValue("@root", rootId);
        foreach (var id in Superfluous(scans, now).Take(MaxPerRun))
        {
            del.Parameters["@scan"].Value = id;
            del.ExecuteNonQuery();
        }
    }
}

using ANalyze.Infrastructure.Data;
using System.Data.Common;

namespace ANalyze.Web.Api;

/// <summary>Tiny helpers for aggregate queries that EF Core cannot express efficiently.</summary>
public static class Sql
{
    public static List<T> Query<T>(DbConnection c, string sql, Func<DbDataReader, T> map, params (string Name, object? Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args)
        {
            cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        }

        using var r = cmd.ExecuteReader();
        var list = new List<T>();
        while (r.Read())
        {
            list.Add(map(r));
        }

        return list;
    }

    public static T? Scalar<T>(DbConnection c, string sql, params (string Name, object? Value)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args)
        {
            cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        }

        var o = cmd.ExecuteScalar();
        return o is null or DBNull ? default : (T)Convert.ChangeType(o, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }

    public static long? NullableLong(this DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);

    public static int? NullableInt(this DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);

    public static string? NullableString(this DbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    /// <summary>SQL fragment + parameters restricting Entries (alias e) to a root and folder.</summary>
    public static (string Where, (string, object?)[] Args) ScopeOf(int? rootId, string? path, string alias = "e")
    {
        if (rootId is null)
        {
            return ("", []);
        }

        var p = path?.Trim('/') ?? "";
        if (p.Length == 0)
        {
            return ($" AND {alias}.RootId = @root", [("@root", rootId)]);
        }

        return ($" AND {alias}.RootId = @root AND {alias}.RelPath >= @from AND {alias}.RelPath < @to", [("@root", rootId), ("@from", p + "/"), ("@to", p + "0")]);
    }

    /// <summary>
    /// <c>Entries e</c> read front to back, for aggregates over all files (or a whole root). Without it SQLite picks an index on a
    /// low-selectivity column (IsDir, RootId) and reads every row in index order: random I/O, slow on spinning or busy disks.
    /// PostgreSQL picks a sequential scan for these by itself.
    /// </summary>
    public static string FullScan(DbConnection c) => "Entries e" + c.NotIndexed();

    /// <summary>Hashes more than one row has, read from the FullHash index alone: only those rows are worth grouping by identity.</summary>
    public const string RepeatedHashes = "SELECT FullHash FROM Entries WHERE FullHash IS NOT NULL GROUP BY FullHash HAVING COUNT(*) > 1";

    public const string Identity = "CASE WHEN Inode = 0 THEN 'i' || Id ELSE Dev || ':' || Inode END";
}

using System.Data.Common;
using System.Globalization;
using ANalyze.Infrastructure.Data;

namespace ANalyze.Scanner;

/// <summary>Every file of a root had the result of the rules <paramref name="Rules"/> (fingerprint) at <paramref name="At"/> (unix seconds).</summary>
public sealed record CategoryMark(string Rules, long At);

/// <summary>
/// The files of a root a walk added or changed. <paramref name="From"/> is the root's mark before the walk and <paramref name="To"/> the
/// "dirty" mark the walk put there; <paramref name="Ids"/> is null when there were too many to remember.
/// </summary>
public sealed record TouchedFiles(string? From, string To, List<long>? Ids)
{
    public const int Max = 200_000;

    /// <summary>Two walks of one root. Joined only when nothing else happened to the mark in between.</summary>
    public static TouchedFiles Merge(TouchedFiles a, TouchedFiles b) => new(
        b.From == a.To ? a.From : b.From, b.To, a.Ids is null || b.Ids is null || a.Ids.Count + b.Ids.Count > Max ? null : [.. a.Ids, .. b.Ids]);
}

/// <summary>
/// Remembers per root (settings key <c>categorized:&lt;root id&gt;</c>) that all its files are categorized with the current rules, so the
/// next scan only looks at files it changed. The first change of a walk replaces the mark with a random "dirty" one in the same
/// transaction. Only the processing that knows what that walk changed can turn it back into a mark; when that never happens
/// (cancelled, crashed, a folder scan), the next full scan categorizes the whole root.
/// </summary>
internal static class CategoryMarks
{
    private const string Prefix = "categorized:";
    private const string Dirty = "dirty:";

    public static string? Read(DbConnection db, int rootId, DbTransaction? tx = null)
    {
        using var c = db.CreateCommand();
        c.Transaction = tx;
        c.CommandText = "SELECT Value FROM Settings WHERE Key = @k";
        c.Parameters.AddWithValue("@k", Key(rootId));
        return c.ExecuteScalar() as string;
    }

    public static string SetDirty(DbConnection db, int rootId, DbTransaction? tx)
    {
        var value = Dirty + Guid.NewGuid().ToString("N");
        Write(db, rootId, value, tx);
        return value;
    }

    public static void SetDone(DbConnection db, int rootId, CategoryMark mark) =>
        Write(db, rootId, mark.Rules + "|" + mark.At.ToString(CultureInfo.InvariantCulture), null);

    /// <summary>The state all files but the <paramref name="touched"/> ones are in; null when that is not known.</summary>
    public static CategoryMark? Baseline(string? current, TouchedFiles? touched) =>
        Parse(current) ?? (touched is not null && current == touched.To ? Parse(touched.From) : null);

    /// <summary>Forgets every mark: files were changed outside a walk.</summary>
    public static void Clear(DbConnection db) => ClearOthers(db, null);

    public static void Clear(DbConnection db, int rootId)
    {
        using var c = db.CreateCommand();
        c.CommandText = "DELETE FROM Settings WHERE Key = @k";
        c.Parameters.AddWithValue("@k", Key(rootId));
        c.ExecuteNonQuery();
    }

    /// <summary>Forgets the marks (dirty ones too) that are not of these rules.</summary>
    public static void ClearOthers(DbConnection db, string? rules)
    {
        using var c = db.CreateCommand();
        c.CommandText = "DELETE FROM Settings WHERE Key LIKE 'categorized:%'" + (rules is null ? "" : " AND Value NOT LIKE @v");
        if (rules is not null)
        {
            c.Parameters.AddWithValue("@v", rules + "|%");
        }

        c.ExecuteNonQuery();
    }

    private static string Key(int rootId) => Prefix + rootId.ToString(CultureInfo.InvariantCulture);

    private static CategoryMark? Parse(string? value) =>
        value?.Split('|') is [var rules, var at] && long.TryParse(at, NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? new CategoryMark(rules, t) : null;

    private static void Write(DbConnection db, int rootId, string value, DbTransaction? tx)
    {
        using var c = db.CreateCommand();
        c.Transaction = tx;
        c.CommandText = "INSERT INTO Settings (Key, Value, UpdatedAt) VALUES (@k, @v, @at) ON CONFLICT (Key) DO UPDATE SET Value = excluded.Value, UpdatedAt = excluded.UpdatedAt";
        c.Parameters.AddWithValue("@k", Key(rootId));
        c.Parameters.AddWithValue("@v", value);
        // Same encoding EF uses for DateTimeOffset.
        c.Parameters.AddWithValue("@at", new Microsoft.EntityFrameworkCore.Storage.ValueConversion.DateTimeOffsetToBinaryConverter().ConvertToProvider(DateTimeOffset.UtcNow));
        c.ExecuteNonQuery();
    }
}

using ANalyze.Infrastructure.Data;
using System.Data.Common;

namespace ANalyze.Scanner;

/// <summary>Small direct updates of the Entries table after actions, without a rescan.</summary>
public static class EntryMaintenance
{
    /// <summary>Deletes an entry with its subtree and refreshes the aggregates above it.</summary>
    public static void DeleteEntry(DbConnection conn, long entryId)
    {
        long? parentId;
        int rootId;
        string relPath;
        using (var q = conn.CreateCommand())
        {
            q.CommandText = "SELECT ParentId, RootId, RelPath FROM Entries WHERE Id = @id";
            q.Parameters.AddWithValue("@id", entryId);
            using var r = q.ExecuteReader();
            if (!r.Read())
            {
                return;
            }

            parentId = r.IsDBNull(0) ? null : r.GetInt64(0);
            rootId = r.GetInt32(1);
            relPath = r.GetString(2);
        }

        using (var d = conn.CreateCommand())
        {
            d.CommandText = "DELETE FROM Entries WHERE Id = @id OR (RootId = @root AND RelPath >= @from AND RelPath < @to)";
            d.Parameters.AddWithValue("@id", entryId);
            d.Parameters.AddWithValue("@root", rootId);
            d.Parameters.AddWithValue("@from", relPath + "/");
            d.Parameters.AddWithValue("@to", relPath + "0");
            d.ExecuteNonQuery();
        }

        if (parentId is { } p)
        {
            RecomputeDir(conn, p);
        }
    }

    /// <summary>Recomputes one directory from its children, then every directory above it.</summary>
    public static void RecomputeDir(DbConnection conn, long dirId)
    {
        using (var u = conn.CreateCommand())
        {
            u.CommandText = """
                UPDATE Entries SET
                    TotalSize = COALESCE((SELECT SUM(TotalSize) FROM Entries c WHERE c.ParentId = @id), 0),
                    TotalAlloc = COALESCE((SELECT SUM(TotalAlloc) FROM Entries c WHERE c.ParentId = @id), 0),
                    FileCount = COALESCE((SELECT SUM(FileCount) FROM Entries c WHERE c.ParentId = @id), 0),
                    DirCount = COALESCE((SELECT SUM(DirCount + CASE WHEN IsDir THEN 1 ELSE 0 END) FROM Entries c WHERE c.ParentId = @id), 0)
                WHERE Id = @id
                """;
            u.Parameters.AddWithValue("@id", dirId);
            u.ExecuteNonQuery();
        }

        ScanService.RecomputeAncestors(conn, dirId);
    }

    /// <summary>
    /// Records new content of a file put in place by an action (a restore from the backup, or its undo): size, identity and times
    /// from <paramref name="st"/>, the quick hash, and the full hash when known (null: the background hashing computes it again).
    /// Clears the "possibly corrupted" flag and refreshes the folder sizes above it.
    /// </summary>
    public static void UpdateContent(DbConnection conn, long entryId, ANalyze.Infrastructure.FileStat st, long quickHash, string? fullHash)
    {
        CategoryMarks.Clear(conn); // size and age rules may see the file differently now
        using (var u = conn.CreateCommand())
        {
            u.CommandText = """
                UPDATE Entries SET Size = @s, AllocSize = @a, TotalSize = @s, TotalAlloc = @a, MTime = @m, CTime = @c, Inode = @i, Dev = @d,
                    NLink = @n, QuickHash = @q, FullHash = @f, HashedAt = CASE WHEN CAST(@f AS TEXT) IS NULL THEN NULL ELSE @now END, CorruptAt = NULL
                WHERE Id = @id
                """;
            u.Parameters.AddWithValue("@s", st.Size);
            u.Parameters.AddWithValue("@a", st.AllocSize);
            u.Parameters.AddWithValue("@m", st.MTime);
            u.Parameters.AddWithValue("@c", st.CTime);
            u.Parameters.AddWithValue("@i", st.Inode);
            u.Parameters.AddWithValue("@d", st.Dev);
            u.Parameters.AddWithValue("@n", st.NLink);
            u.Parameters.AddWithValue("@q", quickHash);
            u.Parameters.AddWithValue("@f", (object?)fullHash ?? DBNull.Value);
            u.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            u.Parameters.AddWithValue("@id", entryId);
            u.ExecuteNonQuery();
        }

        using var q = conn.CreateCommand();
        q.CommandText = "SELECT ParentId FROM Entries WHERE Id = @id";
        q.Parameters.AddWithValue("@id", entryId);
        if (q.ExecuteScalar() is long parent)
        {
            RecomputeDir(conn, parent);
        }
    }

    /// <summary>Refreshes inode/link data of a file after it was replaced by a hard link.</summary>
    public static void UpdateIdentity(DbConnection conn, long entryId, long inode, long dev, int nlink, long mtime)
    {
        CategoryMarks.Clear(conn); // size and age rules may see the file differently now
        using var u = conn.CreateCommand();
        u.CommandText = "UPDATE Entries SET Inode = @i, Dev = @d, NLink = @n, MTime = @m WHERE Id = @id";
        u.Parameters.AddWithValue("@i", inode);
        u.Parameters.AddWithValue("@d", dev);
        u.Parameters.AddWithValue("@n", nlink);
        u.Parameters.AddWithValue("@m", mtime);
        u.Parameters.AddWithValue("@id", entryId);
        u.ExecuteNonQuery();
    }
}

using System.Data.Common;
using System.IO.Hashing;
using System.Text.Json;
using ANalyze.Infrastructure;
using ANalyze.Infrastructure.Data;
using ANalyze.Infrastructure.Logging;
using ANalyze.Infrastructure.Roots;
using Microsoft.Extensions.Logging;

namespace ANalyze.Scanner;

/// <summary>
/// Tests archives: decompresses every file and compares it with the size and CRC32 the archive lists for it, like <c>7z t</c>. This shows that
/// the archive can still be extracted (<see cref="ExtractionVerifier"/> reads the extracted files only). A file listed without a CRC32 gets the one
/// computed here, so its extracted copy can be checked too.
/// </summary>
internal sealed class ArchiveTester(DbConnection read, DbConnection write, ScanContext ctx, IReadOnlyDictionary<int, string> rootPaths)
{
    private const int MaxBadPaths = 500;

    private sealed record Job(long Id, int RootId, string RelPath, string Name, long Size, long MTime, long Files, long Bytes);

    /// <summary>Returns how many archives are fine and how many are damaged or could not be read.</summary>
    public async Task<(int Ok, int Bad)> RunAsync(IReadOnlyList<long> ids)
    {
        ctx.StartPhase("testing");
        var jobs = new List<Job>();
        foreach (var id in ids.Distinct())
        {
            using var q = read.CreateCommand();
            q.CommandText = """
                SELECT e.RootId, e.RelPath, e.Name, l.Size, l.MTime, l.Files, l.FileBytes FROM ArchiveListings l JOIN Entries e ON e.Id = l.EntryId
                WHERE l.EntryId = @id AND l.Error IS NULL
                """;
            q.Parameters.AddWithValue("@id", id);
            using var r = q.ExecuteReader();
            if (r.Read())
            {
                jobs.Add(new Job(id, r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.GetInt32(5), r.GetInt64(6)));
            }
        }

        ctx.Total = jobs.Sum(j => j.Files);
        ctx.TotalBytes = jobs.Sum(j => j.Bytes);
        ctx.HashedBytes = 0;
        ctx.Report(force: true);
        ctx.Log.LogInformation("Testing {Count} archives: decompressing {Files} files ({Size})", jobs.Count, ctx.Total, Format.Bytes(ctx.TotalBytes));
        int ok = 0, bad = 0;
        foreach (var job in jobs)
        {
            ctx.Ct.ThrowIfCancellationRequested();
            if (await TestAsync(job) is { } fine)
            {
                (ok, bad) = fine ? (ok + 1, bad) : (ok, bad + 1);
            }
        }

        return (ok, bad);
    }

    /// <summary>Null when the archive changed since it was listed: the next scan lists it again.</summary>
    private async Task<bool?> TestAsync(Job job)
    {
        if (!rootPaths.TryGetValue(job.RootId, out var root))
        {
            return null;
        }

        var path = RootRegistry.Combine(root, job.RelPath);
        bool Unchanged() => Native.LStat(path) is { Exists: true, IsRegular: true } st && st.Size == job.Size && st.MTime == job.MTime;
        if (!Unchanged())
        {
            ctx.Problem("Not tested, it is gone or changed since the scan: {Path}", path);
            return null;
        }

        var members = ExtractionMatcher.LoadMembers(read, job.Id).ToDictionary(m => m.Path, StringComparer.Ordinal);
        var left = members.Keys.ToHashSet(StringComparer.Ordinal);
        var bad = new HashSet<string>(StringComparer.Ordinal);
        var computed = new Dictionary<string, long>(StringComparer.Ordinal);
        string? error = null;
        var buffer = new byte[1 << 20];
        try
        {
            foreach (var item in ArchiveContents.Read(path, job.Name))
            {
                ctx.Ct.ThrowIfCancellationRequested();
                if (!members.TryGetValue(item.Path, out var m))
                {
                    continue;
                }

                ctx.Current = item.Path;
                var crc = new Crc32();
                long size = 0;
                try
                {
                    await using var s = item.Open();
                    int n;
                    while ((n = await s.ReadAsync(buffer, ctx.Ct)) > 0)
                    {
                        crc.Append(buffer.AsSpan(0, n));
                        size += n;
                        ctx.HashedBytes += n;
                        ctx.Report();
                    }
                }
                catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
                {
                    ctx.Problem("{Path} in the archive cannot be read: {Error}", item.Path, e.Message);
                    size = -1;
                }

                // A path listed twice: the last one counts, as when extracting (and when listing).
                bad.Remove(item.Path);
                var got = (long)crc.GetCurrentHashAsUInt32();
                if (size != m.Size || (m.Crc is { } expected && expected != got))
                {
                    bad.Add(item.Path);
                }
                else if (m.Crc is null)
                {
                    computed[item.Path] = got;
                }

                if (left.Remove(item.Path))
                {
                    ctx.Done++;
                }

                ctx.Report();
            }
        }
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        {
            error = e.Message;
        }

        if (!Unchanged())
        {
            return null;
        }

        // Files it lists but never got to: behind the point where reading failed.
        bad.UnionWith(left);
        Store(job, bad, error, computed);
        if (bad.Count > 0 || error is not null)
        {
            ctx.Log.LogWarning("{Archive}: {Bad} of {Files} files in the archive are damaged or cannot be read{Error}", job.RelPath, bad.Count, members.Count, error is null ? "" : $" ({error})");
            return false;
        }

        ctx.Log.LogInformation("{Archive}: all {Files} files in the archive are fine", job.RelPath, members.Count);
        return true;
    }

    private void Store(Job job, HashSet<string> bad, string? error, Dictionary<string, long> computed)
    {
        using var tx = write.BeginTransaction();
        using (var u = write.CreateCommand())
        {
            u.Transaction = tx;
            u.CommandText = "UPDATE ArchiveListings SET TestedAt = @now, BadMembers = @bad, BadMemberPaths = @paths, TestError = @error WHERE EntryId = @id";
            u.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            u.Parameters.AddWithValue("@bad", bad.Count);
            u.Parameters.AddWithValue("@paths", bad.Count == 0 ? DBNull.Value : JsonSerializer.Serialize(bad.Order(StringComparer.Ordinal).Take(MaxBadPaths)));
            u.Parameters.AddWithValue("@error", (object?)error ?? DBNull.Value);
            u.Parameters.AddWithValue("@id", job.Id);
            u.ExecuteNonQuery();
        }

        using var m = write.CreateCommand();
        m.Transaction = tx;
        m.CommandText = "UPDATE ArchiveMembers SET Crc = @c WHERE ArchiveId = @a AND Path = @p AND Crc IS NULL";
        m.Parameters.AddWithValue("@a", job.Id);
        m.Parameters.AddWithValue("@c", null);
        m.Parameters.AddWithValue("@p", null);
        foreach (var (path, crc) in computed)
        {
            m.Parameters["@c"].Value = crc;
            m.Parameters["@p"].Value = path;
            m.ExecuteNonQuery();
        }

        tx.Commit();
    }
}

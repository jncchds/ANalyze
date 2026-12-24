using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using ANalyze.Infrastructure;
using ANalyze.Scanner;
using Microsoft.Extensions.Options;

namespace ANalyze.Web.Infrastructure;

/// <summary>
/// Files taken out of archives to be looked at (viewer, side-by-side comparison), kept in <c>DataDir/members</c> so that seeking in a video
/// does not decompress it again. The least recently used go when the folder grows over <see cref="MaxTotal"/>.
/// </summary>
public sealed class MemberCache(IOptions<AnalyzeOptions> options, ILogger<MemberCache> log)
{
    /// <summary>Larger files are not opened from an archive: extract them with a plan.</summary>
    public const long MaxFile = 2L << 30;

    private const long MaxTotal = 4L << 30;

    /// <summary>Left free on the data disk, which also holds the index.</summary>
    private const long Reserve = 1L << 30;

    private readonly string _dir = Path.Combine(options.Value.DataDir, "members");
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _running = new(StringComparer.Ordinal);

    // Decompressing competes with everything else for slow disks: one at a time.
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The path of the extracted file. Throws <see cref="IOException"/> or the archive library's errors when it cannot be extracted.</summary>
    public async Task<string> GetAsync(long archiveId, long archiveSize, long archiveMTime, string archivePath, string archiveName, string member, long size, CancellationToken ct)
    {
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{archiveId}|{archiveSize}|{archiveMTime}|{member}")))[..40];
        var file = Path.Combine(_dir, key);
        if (File.Exists(file))
        {
            // The access time decides what goes first; many mounts do not update it on reads.
            Touch(file);
            return file;
        }

        // Shared by the requests that ask for it meanwhile, so it goes on when one of them goes away.
        var work = _running.GetOrAdd(key, _ => new Lazy<Task<string>>(() => Task.Run(() => ExtractAsync(archivePath, archiveName, member, size, file))));
        try
        {
            return await work.Value.WaitAsync(ct);
        }
        finally
        {
            if (work.Value.IsCompleted)
            {
                _running.TryRemove(new KeyValuePair<string, Lazy<Task<string>>>(key, work));
            }
        }
    }

    private async Task<string> ExtractAsync(string archivePath, string archiveName, string member, long size, string file)
    {
        await _gate.WaitAsync();
        try
        {
            if (File.Exists(file))
            {
                return file;
            }

            Directory.CreateDirectory(_dir);
            Trim(size);
            var free = new DriveInfo(Path.GetFullPath(_dir)).AvailableFreeSpace;
            if (free - size < Reserve)
            {
                throw new IOException("Not enough free space in the data folder to open this file.");
            }

            var tmp = $"{file}.{Guid.NewGuid():N}.tmp";
            try
            {
                // An archive that lies about a file's size must not fill the disk.
                using var x = new ArchiveExtractor { MaxBytes = size };
                await x.ExtractAsync(archivePath, archiveName, member, tmp, CancellationToken.None);
                File.Move(tmp, file, overwrite: true);
            }
            finally
            {
                File.Delete(tmp);
            }

            return file;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Makes room for one more file; also removes what an interrupted extraction left.</summary>
    private void Trim(long needed)
    {
        var files = new DirectoryInfo(_dir).GetFiles().OrderByDescending(f => f.LastAccessTimeUtc).ToList();
        var total = needed;
        foreach (var f in files)
        {
            total += f.Length;
            if (total > MaxTotal || f.Extension == ".tmp")
            {
                try
                {
                    total -= f.Length;
                    f.Delete();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    log.LogDebug(e, "Could not remove {File}", f.FullName);
                }
            }
        }
    }

    private static void Touch(string file)
    {
        try
        {
            File.SetLastAccessTimeUtc(file, DateTime.UtcNow);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Only the order of removal depends on it.
        }
    }
}

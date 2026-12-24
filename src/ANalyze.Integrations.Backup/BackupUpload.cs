using System.Globalization;
using System.IO.Hashing;
using ANalyze.Infrastructure;
using ANalyze.Infrastructure.Data;
using ANalyze.Infrastructure.Jobs;
using ANalyze.Infrastructure.Roots;
using ANalyze.Infrastructure.Settings;
using ANalyze.Integrations.Items;
using ANalyze.Scanner;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

namespace ANalyze.Integrations.Backup;

/// <summary>Folders of a root that received files, to be scanned.</summary>
public sealed record ReceivedFolders(int RootId, IReadOnlyList<string> Folders);

/// <summary>
/// The parent's side of "send missing files to the backup": <c>PUT /backup/content?rootId=&amp;path=&amp;hash=&amp;mtime=</c> creates one file, and
/// <c>POST /backup/received</c> scans the folders that got files. Off unless this instance's setting <see cref="AppSettings.AcceptBackupUploads"/>
/// is on. It only ever creates files: one that exists is never touched, and nothing is written outside a writable root or into the trash.
/// </summary>
public static class BackupReceive
{
    /// <summary>Left free on the disk that receives files.</summary>
    private const long Reserve = 1L << 30;

    public static void MapBackupReceive(this RouteGroupBuilder g)
    {
        g.MapPut("/content", async (int rootId, string path, string hash, long? mtime, HttpContext http, RootRegistry roots, SettingsStore settings, CancellationToken ct) =>
        {
            if (!settings.Current.AcceptBackupUploads)
            {
                return Results.Problem("This ANalyze does not accept files: turn on Settings → \"Accept files from other ANalyze instances\" there.", statusCode: 403);
            }

            if (roots.Get(rootId) is not { } root || !roots.IsWritable(rootId))
            {
                return Results.Problem("That root is not here or not writable.", statusCode: 403);
            }

            var parts = path.Split('/');
            if (parts.Any(p => p is "" or "." or ".." || p.Contains('\0', StringComparison.Ordinal)) || parts[0] == RootRegistry.TrashFolder)
            {
                return Results.Problem("Not a path a file can be sent to.", statusCode: 400);
            }

            if (http.Request.ContentLength is not { } length)
            {
                return Results.Problem("The size is needed (Content-Length).", statusCode: 411);
            }

            string dest;
            try
            {
                dest = RootRegistry.Combine(root.Path, path);
                RootRegistry.RequireInside(root.Path, dest);
            }
            catch (UnauthorizedAccessException e)
            {
                return Results.Problem(e.Message, statusCode: 400);
            }

            if (Native.LStat(dest).Exists)
            {
                return Results.Problem("There is a file at that path already.", statusCode: 409);
            }

            // Files are larger than the web server's default limit; the setting above is what allows them.
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            {
                limit.MaxRequestBodySize = null;
            }

            string? tmp = null;
            try
            {
                var dir = Path.GetDirectoryName(dest)!;
                Native.CreateDirectoryLikeParent(dir);
                if (new DriveInfo(dir).AvailableFreeSpace - length < Reserve)
                {
                    return Results.Problem("Not enough free space.", statusCode: 507);
                }

                tmp = Path.Combine(dir, $".analyze-receive-{Guid.NewGuid():N}");
                var h = new XxHash128();
                long written = 0;
                await using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
                {
                    var buf = new byte[1 << 20];
                    int n;
                    while ((n = await http.Request.Body.ReadAsync(buf, ct)) > 0)
                    {
                        h.Append(buf.AsSpan(0, n));
                        await output.WriteAsync(buf.AsMemory(0, n), ct);
                        written += n;
                    }

                    output.Flush(flushToDisk: true);
                }

                if (written != length || Convert.ToHexStringLower(h.GetCurrentHash()) != hash)
                {
                    return Results.Problem("What arrived is not what was sent (other size or content hash).", statusCode: 422);
                }

                var owner = Native.LStat(dir);
                Native.SetOwner(tmp, owner.Uid, owner.Gid);
                if (mtime is > 0)
                {
                    File.SetLastWriteTimeUtc(tmp, DateTimeOffset.FromUnixTimeSeconds(mtime.Value).UtcDateTime);
                }

                // Fails when something appeared there meanwhile.
                File.Move(tmp, dest);
                return Results.Created((string?)null, new { size = written });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Results.Problem(e.Message, statusCode: 500);
            }
            finally
            {
                if (tmp is not null)
                {
                    File.Delete(tmp);
                }
            }
        }).DisableAntiforgery();

        g.MapPost("/received", (ReceivedFolders body, RootRegistry roots, SettingsStore settings, ScanQueue queue) =>
        {
            if (!settings.Current.AcceptBackupUploads || roots.Get(body.RootId) is not { } root)
            {
                return Results.NotFound();
            }

            // Folders inside others are scanned with them; many are one scan of what they have in common.
            var folders = body.Folders.Select(f => Existing(root.Path, f.Trim('/'))).Distinct().OrderBy(f => f.Length).ToList();
            var top = new List<string>();
            foreach (var f in folders.Where(f => !top.Any(t => t.Length == 0 || f.StartsWith(t + "/", StringComparison.Ordinal))))
            {
                top.Add(f);
            }

            foreach (var f in top.Count > 20 ? [""] : top)
            {
                queue.Enqueue(new ScanRequest(root.Id, f.Length == 0 ? null : f, Reason: "Files received for the backup"));
            }

            return Results.Ok(new { scans = Math.Min(top.Count, 20) });
        });
    }

    private static string Existing(string rootPath, string rel)
    {
        try
        {
            return Directory.Exists(RootRegistry.Combine(rootPath, rel)) ? rel : "";
        }
        catch (UnauthorizedAccessException)
        {
            return "";
        }
    }
}

/// <summary>
/// Sends files the backup lacks to it, one after the other, as a job of the sidebar. The parent has to allow it
/// (<see cref="BackupReceive"/>); a file that is there by now is left alone.
/// </summary>
internal sealed class BackupUpload(BackupCompare compare, RootRegistry roots, DbSetup database, JobBoard board, JobCancels cancels, ILogger<BackupUpload> log)
{
    public const string Kind = "upload";

    private readonly record struct Item(long EntryId, int RootId, string RelPath, long Size, long MTime, string? Hash);

    /// <summary>Starts sending; returns how many files, or null when files are being sent already.</summary>
    public int? Start(IReadOnlyCollection<long> entryIds)
    {
        var items = new List<Item>();
        using (var c = database.Open())
        {
            foreach (var chunk in entryIds.Distinct().Chunk(500))
            {
                // Ids are numbers, so they can go into the statement as they are.
                items.AddRange(Db.Query(c, $"""
                    SELECT e.Id, e.RootId, e.RelPath, e.Size, e.MTime, e.FullHash FROM BackupFiles b JOIN Entries e ON e.Id = b.EntryId
                    WHERE b.IsDir = FALSE AND b.ParentSize IS NULL AND e.CorruptAt IS NULL AND e.IsSymlink = FALSE AND e.Id IN ({string.Join(',', chunk)})
                    ORDER BY e.RootId, e.RelPath
                    """, r => new Item(r.GetInt64(0), r.GetInt32(1), r.GetString(2), r.GetInt64(3), r.GetInt64(4), r.IsDBNull(5) ? null : r.GetString(5))));
            }
        }

        if (items.Count == 0)
        {
            return 0;
        }

        lock (board)
        {
            if (cancels.Running.Contains(Kind))
            {
                return null;
            }

            var run = cancels.Begin(Kind);
            _ = Task.Run(() => RunAsync(items, run));
        }

        return items.Count;
    }

    private async Task RunAsync(List<Item> items, JobCancels.Registration run)
    {
        using var registration = run;
        var ct = run.Token;
        var started = DateTimeOffset.UtcNow;
        long done = 0, bytes = 0, sent = 0, skipped = 0;
        var total = items.Sum(i => i.Size);
        string? firstError = null;
        var received = new Dictionary<int, HashSet<string>>();
        ParentClient? client = null;

        void Report(string state, string? current = null, string? message = null) => board.Report(new JobProgress
        {
            Kind = Kind,
            State = state,
            Phase = state == JobStates.Running ? "sending" : state,
            Title = "Send files to the backup",
            Done = done,
            Total = items.Count,
            Bytes = Interlocked.Read(ref bytes),
            TotalBytes = total,
            Current = current,
            Message = message,
            StartedAt = started,
            FinishedAt = state == JobStates.Running ? null : DateTimeOffset.UtcNow,
            Counters = new Dictionary<string, long> { ["sent"] = sent, ["skipped"] = skipped },
        }, force: state != JobStates.Running);

        var state = JobStates.Completed;
        string? message = null;
        try
        {
            Report(JobStates.Running);
            foreach (var i in items)
            {
                ct.ThrowIfCancellationRequested();
                Report(JobStates.Running, i.RelPath);
                var before = Interlocked.Read(ref bytes);
                try
                {
                    var to = await compare.WhereAsync(i.RootId, i.RelPath, ct);
                    client = to.Client;
                    var hash = await SendAsync(i, to, n =>
                    {
                        Interlocked.Add(ref bytes, n);
                        Report(JobStates.Running, i.RelPath);
                    }, ct);
                    MarkSent(i, hash);
                    sent++;
                    if (!received.TryGetValue(to.ParentRootId, out var folders))
                    {
                        received[to.ParentRootId] = folders = new HashSet<string>(StringComparer.Ordinal);
                    }

                    folders.Add(BackupSync.Parent(to.ParentRel));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or FileNotFoundException or KeyNotFoundException)
                {
                    // This file only: gone or changed here, or there already.
                    skipped++;
                    firstError ??= $"{i.RelPath}: {e.Message}";
                    log.LogWarning("Not sent to the backup: {Path}: {Error}", i.RelPath, e.Message);
                }

                Interlocked.Exchange(ref bytes, before + i.Size);
                done++;
            }

            message = $"{sent} files sent{(skipped > 0 ? $", {skipped} not: {firstError}" : "")}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            (state, message) = (JobStates.Cancelled, $"Stopped after {sent} files");
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Sending files to the backup failed");
            (state, message) = (JobStates.Failed, $"{e.Message} ({sent} files were sent)");
        }

        foreach (var (rootId, folders) in received)
        {
            try
            {
                await client!.ReceivedAsync(new ReceivedFolders(rootId, [.. folders]), CancellationToken.None);
            }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                log.LogWarning("The backup could not be told to scan what it received: {Error}", e.Message);
            }
        }

        Report(state, message: message);
    }

    /// <summary>Sends one file, which must still be as indexed; returns its content hash.</summary>
    private async Task<string> SendAsync(Item i, BackupCompare.ParentPlace to, Action<int> onBytes, CancellationToken ct)
    {
        var path = roots.ResolveForRead(i.RootId, i.RelPath);
        void Unchanged()
        {
            var st = Native.LStat(path);
            if (!st.Exists || st.Size != i.Size || st.MTime != i.MTime)
            {
                throw new IOException("the file changed since the last scan");
            }
        }

        // Read first: the parent checks what arrives against this, and a file that no longer matches its hash here is not worth a backup.
        Unchanged();
        var hash = await Hashing.FullHashAsync(path, null, ct);
        if (i.Hash is not null && i.Hash != hash)
        {
            throw new IOException("its content no longer matches its content hash (possible corruption)");
        }

        await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            await to.Client.SendAsync(to.ParentRootId, to.ParentRel, hash, i.MTime, file, i.Size, onBytes, ct);
        }

        Unchanged();
        return hash;
    }

    /// <summary>The parent has it now: shown at once, not only after the next comparison.</summary>
    private void MarkSent(Item i, string hash)
    {
        using var c = database.Open();
        using var u = c.CreateCommand();
        u.CommandText = $"UPDATE BackupFiles SET State = '{BackupStates.Synced}', ParentSize = @s, ParentHash = @h, Verified = @v WHERE EntryId = @e";
        u.Parameters.AddWithValue("@s", i.Size);
        u.Parameters.AddWithValue("@h", hash);
        u.Parameters.AddWithValue("@v", i.Hash is not null);
        u.Parameters.AddWithValue("@e", i.EntryId);
        u.ExecuteNonQuery();
    }

    /// <summary>Copies a file to a request, counting what went out.</summary>
    internal sealed class CountedContent(Stream file, long size, Action<int> onBytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context, CancellationToken cancellationToken)
        {
            var buf = new byte[1 << 18];
            int n;
            while ((n = await file.ReadAsync(buf, cancellationToken)) > 0)
            {
                await stream.WriteAsync(buf.AsMemory(0, n), cancellationToken);
                onBytes(n);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = size;
            return true;
        }
    }

    internal static string Query(int rootId, string rel, string hash, long mtime) =>
        string.Create(CultureInfo.InvariantCulture, $"/backup/content?rootId={rootId}&path={Uri.EscapeDataString(rel)}&hash={hash}&mtime={mtime}");
}

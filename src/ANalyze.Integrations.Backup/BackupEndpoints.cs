using ANalyze.Infrastructure.Data;
using ANalyze.Infrastructure.Roots;
using ANalyze.Infrastructure.Settings;
using ANalyze.Integrations.Items;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace ANalyze.Integrations.Backup;

/// <summary>Child-side views of the comparison, under /api/v1/integrations/parent/…</summary>
internal static class BackupEndpoints
{
    public sealed record NotBackupBody(string ParentPath, string LocalPath);

    public sealed record SendBody(IReadOnlyList<long>? EntryIds = null, bool AllMissing = false);

    public static void Map(RouteGroupBuilder g, ParentIntegration plugin)
    {
        g.MapGet("/summary", async (DbSetup database, RootRegistry roots, SettingsStore settings, IntegrationHost host, CancellationToken ct) =>
        {
            var notBackups = (await host.LoadAsync(plugin.Id, ct)).GetMappings(ParentIntegration.NotBackupsKey);
            var snap = await plugin.LoadSnapshotAsync(ct);
            using var c = database.Open();
            var files = Db.Query(c, "SELECT State, COUNT(*), COALESCE(SUM(Size), 0) FROM BackupFiles WHERE IsDir = FALSE GROUP BY State",
                r => new { state = r.GetString(0), files = r.GetInt64(1), size = r.GetInt64(2) });
            var verified = Db.Query(c, "SELECT COUNT(*) FROM BackupFiles WHERE IsDir = FALSE AND Verified = TRUE", r => r.GetInt64(0)).First();
            var folders = Db.Query(c, $"SELECT COUNT(*), COALESCE(SUM(CASE WHEN State = '{BackupStates.Synced}' THEN 1 ELSE 0 END), 0) FROM BackupFiles WHERE IsDir = TRUE",
                r => new { total = r.GetInt64(0), synced = r.GetInt64(1) }).First();
            var s = settings.Current;
            return new
            {
                snapshot = snap,
                targets = snap?.Targets.Select(t => new
                {
                    t.ParentPath, t.LocalPath, t.RootId, t.RelPath, t.EntryId,
                    rootName = t.RootId is { } id ? roots.Get(id)?.Name : null,
                }),
                files,
                verified,
                folders,
                threshold = BackupStates.FolderThreshold,
                local = new { s.HashAllFiles, s.VerifyAfterDays },
                notBackups,
            };
        });

        // One folder: its own state, its sub-folders with their state, and its direct files counted by state.
        g.MapGet("/folders", async (int rootId, string? path, DbSetup database, RootRegistry roots, CancellationToken ct) =>
        {
            var snap = await plugin.LoadSnapshotAsync(ct);
            var p = (path ?? "").Trim('/');
            var prefix = p.Length == 0 ? "" : p + "/";
            using var c = database.Open();
            var self = Db.Query(c, "SELECT EntryId, State, Children, SyncedChildren, Size FROM BackupFiles WHERE LocalRootId = @r AND LocalRelPath = @p AND IsDir = TRUE",
                r => new { entryId = r.GetInt64(0), state = r.GetString(1), children = r.GetInt32(2), synced = r.GetInt32(3), size = r.GetInt64(4) }, ("@r", rootId), ("@p", p)).FirstOrDefault();
            var range = p.Length == 0 ? "LocalRelPath <> ''" : "LocalRelPath >= @from AND LocalRelPath < @to";
            var direct = $"LocalRootId = @r AND {range} AND {c.Instr("substr(LocalRelPath, length(@prefix) + 1)", "'/'")} = 0";
            var args = new (string, object?)[] { ("@r", rootId), ("@from", p + "/"), ("@to", p + "0"), ("@prefix", prefix) };
            var folders = Db.Query(c, $"""
                SELECT EntryId, substr(LocalRelPath, length(@prefix) + 1), LocalRelPath, State, Children, SyncedChildren, Size
                FROM BackupFiles WHERE IsDir = TRUE AND {direct}
                ORDER BY CASE WHEN State = '{BackupStates.Synced}' THEN 1 ELSE 0 END, Size DESC LIMIT 1000
                """, r => new { entryId = r.GetInt64(0), name = r.GetString(1), path = r.GetString(2), state = r.GetString(3), children = r.GetInt32(4), synced = r.GetInt32(5), size = r.GetInt64(6) }, args);
            var files = Db.Query(c, $"SELECT State, COUNT(*), COALESCE(SUM(Size), 0) FROM BackupFiles WHERE IsDir = FALSE AND {direct} GROUP BY State",
                r => new { state = r.GetString(0), files = r.GetInt64(1), size = r.GetInt64(2) }, args);
            // Both full paths, for "not a backup of this".
            var localPath = roots.Get(rootId) is { } root ? RootRegistry.Combine(root.Path, p) : null;
            return new { path = p, self, folders, files, localPath, parentPath = ParentPath(roots, snap, rootId, p) };
        });

        // Where a labelled file or folder is in the folder view (from a label in the browser): the folder itself, or a file's folder.
        g.MapGet("/locate", (long entryId, DbSetup database) =>
        {
            using var c = database.Open();
            var row = Db.Query(c, "SELECT LocalRootId, LocalRelPath, IsDir FROM BackupFiles WHERE EntryId = @e", r => (Root: r.GetInt32(0), Rel: r.GetString(1), Dir: r.GetBoolean(2)), ("@e", entryId));
            return row.Count == 0
                ? Results.NotFound()
                : Results.Ok(new { rootId = row[0].Root, path = row[0].Dir ? row[0].Rel : BackupSync.Parent(row[0].Rel), file = row[0].Dir ? null : row[0].Rel });
        });

        // Files by state, inside a folder (direct=true: only files directly in it); largest first.
        g.MapGet("/files", async (string? state, int? rootId, string? path, bool? direct, string? q, string? sort, int? offset, int? limit, DbSetup database, RootRegistry roots, CancellationToken ct) =>
        {
            var snap = await plugin.LoadSnapshotAsync(ct);
            using var c = database.Open();
            var where = new List<string> { "b.IsDir = FALSE" };
            var p = (path ?? "").Trim('/');
            var prefix = p.Length == 0 ? "" : p + "/";
            if (!string.IsNullOrEmpty(state))
            {
                where.Add("b.State = @state");
            }

            if (rootId is not null)
            {
                where.Add("b.LocalRootId = @r");
                if (p.Length > 0)
                {
                    where.Add("b.LocalRelPath >= @from AND b.LocalRelPath < @to");
                }

                if (direct == true)
                {
                    where.Add($"{c.Instr("substr(b.LocalRelPath, length(@prefix) + 1)", "'/'")} = 0");
                }
            }

            if (!string.IsNullOrWhiteSpace(q))
            {
                where.Add($"b.LocalRelPath {c.Like()} @q");
            }

            var sql = "WHERE " + string.Join(" AND ", where);
            var order = sort == "path" ? "b.LocalRootId, b.LocalRelPath" : "b.Size DESC";
            var args = new (string, object?)[] { ("@state", state), ("@r", rootId), ("@from", p + "/"), ("@to", p + "0"), ("@prefix", prefix), ("@q", "%" + q?.Trim() + "%") };
            var totals = Db.Query(c, $"SELECT COUNT(*), COALESCE(SUM(b.Size), 0) FROM BackupFiles b {sql}", r => (r.GetInt64(0), r.GetInt64(1)), args).First();
            var items = Db.Query(c, $"""
                SELECT b.Id, b.State, b.EntryId, b.LocalRootId, b.LocalRelPath, b.Size, b.ParentSize, b.Verified, e.FullHash, b.ParentHash
                FROM BackupFiles b LEFT JOIN Entries e ON e.Id = b.EntryId {sql} ORDER BY {order} LIMIT {Math.Clamp(limit ?? 200, 1, 1000)} OFFSET {Math.Max(0, offset ?? 0)}
                """, r => new
            {
                id = r.GetInt64(0),
                state = r.GetString(1),
                entryId = r.GetInt64(2),
                rootId = r.GetInt32(3),
                relPath = r.GetString(4),
                parentPath = ParentPath(roots, snap, r.GetInt32(3), r.GetString(4)),
                size = r.GetInt64(5),
                parentSize = r.IsDBNull(6) ? (long?)null : r.GetInt64(6),
                verified = r.GetBoolean(7),
                hashCheck = BackupSync.HashCheck(r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9)),
            }, args);
            return new { total = totals.Item1, totalSize = totals.Item2, items };
        });

        // Files only the parent has (BackupOnlyFiles), largest first.
        g.MapGet("/extras", async (int? rootId, string? path, string? q, string? sort, int? offset, int? limit, DbSetup database, RootRegistry roots, CancellationToken ct) =>
        {
            var snap = await plugin.LoadSnapshotAsync(ct);
            var p = (path ?? "").Trim('/');
            var where = "1 = 1" + (rootId is null ? "" : " AND LocalRootId = @r") + (p.Length == 0 ? "" : " AND LocalRelPath >= @from AND LocalRelPath < @to");
            using var c = database.Open();
            if (!string.IsNullOrWhiteSpace(q))
            {
                where += $" AND LocalRelPath {c.Like()} @q";
            }

            var args = new (string, object?)[] { ("@r", rootId), ("@from", p + "/"), ("@to", p + "0"), ("@q", "%" + q?.Trim() + "%") };
            var totals = Db.Query(c, $"SELECT COUNT(*), COALESCE(SUM(Size), 0) FROM BackupOnlyFiles WHERE {where}", r => (r.GetInt64(0), r.GetInt64(1)), args).First();
            var items = Db.Query(c, $"""
                SELECT Id, LocalRootId, LocalRelPath, Size, Hash FROM BackupOnlyFiles WHERE {where}
                ORDER BY {(sort == "path" ? "LocalRootId, LocalRelPath" : "Size DESC, Id")} LIMIT {Math.Clamp(limit ?? 200, 1, 1000)} OFFSET {Math.Max(0, offset ?? 0)}
                """, r => new
            {
                id = r.GetInt64(0),
                rootId = r.GetInt32(1),
                relPath = r.GetString(2),
                parentPath = ParentPath(roots, snap, r.GetInt32(1), r.GetString(2)),
                size = r.GetInt64(3),
                hash = r.IsDBNull(4) ? null : r.GetString(4),
            }, args);
            return new { total = totals.Item1, totalSize = totals.Item2, items };
        });

        // Sends files the parent lacks to it (a job): the given ones, or every one in that state.
        g.MapPost("/send", async (SendBody b, DbSetup database, BackupUpload upload, IntegrationHost host, CancellationToken ct) =>
        {
            var settings = await host.LoadAsync(plugin.Id, ct);
            if (!settings.Enabled)
            {
                return Results.Problem("The parent integration is off.", statusCode: 400);
            }

            try
            {
                if (!(await plugin.Client(settings).InfoAsync(ct)).AcceptsFiles)
                {
                    return Results.Problem("The parent does not accept files: turn on Settings → \"Accept files from other ANalyze instances\" there.", statusCode: 409);
                }
            }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException or TaskCanceledException or UriFormatException)
            {
                return Results.Problem(e.Message, statusCode: 502);
            }

            IReadOnlyCollection<long> ids = b.EntryIds ?? [];
            if (b.AllMissing)
            {
                using var c = database.Open();
                ids = Db.Query(c, $"SELECT EntryId FROM BackupFiles WHERE IsDir = FALSE AND State = '{BackupStates.Missing}'", r => r.GetInt64(0));
            }

            return upload.Start(ids) switch
            {
                null => Results.Problem("Files are being sent already.", statusCode: 409),
                0 => Results.Problem("None of these files is missing on the backup.", statusCode: 400),
                var n => Results.Ok(new { queued = n }),
            };
        });

        // How a file differs from its copy on the parent (BackupCompare): start, poll, cancel.
        g.MapPost("/compare", (long entryId, BackupCompare compare) => compare.Start(entryId));
        g.MapGet("/compare", (long entryId, BackupCompare compare) => compare.Get(entryId) is { } s ? Results.Ok(s) : Results.NotFound());
        g.MapDelete("/compare", (long entryId, BackupCompare compare) => compare.Cancel(entryId) ? Results.NoContent() : Results.NotFound());

        // The parent's copy of a file, streamed through (Range passed on, so video seeks and byte views work), typed like the file here.
        g.MapGet("/content", async (long entryId, HttpContext http, BackupCompare compare, CancellationToken ct) =>
        {
            BackupCompare.ParentFile f;
            HttpResponseMessage? res;
            try
            {
                f = await compare.LocateAsync(entryId, ct);
                res = await f.Client.ContentAsync(f.ParentRootId, f.ParentRel, http.Request.Headers.Range.ToString(), ct);
            }
            catch (Exception e) when (e is InvalidOperationException or HttpRequestException or TaskCanceledException or UriFormatException)
            {
                return Results.Problem(e.Message, statusCode: 404);
            }

            if (res is null)
            {
                return Results.Problem($"{f.ParentName} no longer has this file.", statusCode: 404);
            }

            using (res)
            {
                // Never let the browser render active content from the backup in our origin.
                var type = f.Mime ?? "application/octet-stream";
                if (type is "text/html" or "image/svg+xml" or "application/xhtml+xml" or "text/javascript")
                {
                    type = "text/plain";
                }

                var r = http.Response;
                r.StatusCode = (int)res.StatusCode;
                r.ContentType = type;
                r.Headers.CacheControl = "no-store";
                r.Headers.XContentTypeOptions = "nosniff";
                if (res.Content.Headers.ContentLength is { } len)
                {
                    r.ContentLength = len;
                }

                if (res.Content.Headers.ContentRange is { } range)
                {
                    r.Headers.ContentRange = range.ToString();
                }

                r.Headers.AcceptRanges = "bytes";
                await res.Content.CopyToAsync(r.Body, ct);
            }

            return Results.Empty;
        });

        // "These are not backups of each other": stored with the settings (Integrations page) and compared again without them.
        g.MapPost("/not-backup", async (NotBackupBody b, IntegrationHost host, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(b.ParentPath) || string.IsNullOrWhiteSpace(b.LocalPath))
            {
                return Results.Problem("Both folders are needed.", statusCode: 400);
            }

            var settings = await host.LoadAsync(plugin.Id, ct);
            var list = settings.GetMappings(ParentIntegration.NotBackupsKey).ToList();
            if (!BackupSync.IsNotBackup(list, b.ParentPath, b.LocalPath))
            {
                list.Add(new PathMapping(b.ParentPath.Trim(), b.LocalPath.Trim()));
            }

            settings.Values[ParentIntegration.NotBackupsKey] = new System.Text.Json.Nodes.JsonArray(
                [.. list.Select(m => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject { ["from"] = m.From, ["to"] = m.To })]);
            await host.SaveAsync(plugin.Id, settings, ct);
            var syncing = settings.Enabled && host.StartSync(plugin.Id);
            return Results.Ok(new { notBackups = list, syncing });
        });

        g.MapPost("/suggest-mappings", async (IntegrationSettings? body, IntegrationHost host, CancellationToken ct) =>
        {
            var settings = body is null ? await host.LoadAsync(plugin.Id, ct) : await host.MergeAsync(plugin.Id, body, ct);
            try
            {
                return Results.Ok(await plugin.SuggestAsync(settings, ct));
            }
            catch (Exception e) when (e is HttpRequestException or InvalidOperationException or TaskCanceledException or System.Text.Json.JsonException or UriFormatException)
            {
                return Results.Problem(e.Message, statusCode: 400);
            }
        });
    }

    /// <summary>Where a local file is (or would be) on the parent.</summary>
    internal static string? ParentPath(RootRegistry roots, BackupSnapshot? snap, int rootId, string relPath) =>
        snap is null || roots.Get(rootId) is not { } root ? null : BackupSync.ToParentPath(RootRegistry.Combine(root.Path, relPath), MappingsOf(snap));

    /// <summary>The mappings of the last sync, plus each target as a mapping (same paths need none).</summary>
    private static IReadOnlyList<PathMapping> MappingsOf(BackupSnapshot snap) =>
        [.. snap.Mappings, .. snap.Targets.Select(t => new PathMapping(t.ParentPath, t.LocalPath))];
}

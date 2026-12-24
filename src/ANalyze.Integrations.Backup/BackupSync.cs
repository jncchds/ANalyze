using ANalyze.Infrastructure.Data;
using ANalyze.Infrastructure.Roots;
using System.Data.Common;

namespace ANalyze.Integrations.Backup;

/// <summary>States of <c>BackupFiles</c> rows.</summary>
public static class BackupStates
{
    /// <summary>File: the parent has a file at that path. Folder: at least 80% of its direct content is synchronized, or it is identical to the parent's.</summary>
    public const string Synced = "synced";

    /// <summary>File in a synchronized folder whose copy on the parent differs in size or content hash.</summary>
    public const string Corrupt = "corrupt";

    /// <summary>File in a synchronized folder that the parent does not have.</summary>
    public const string Missing = "missing";

    /// <summary>File not on the parent outside synchronized folders, or a folder that is not synchronized.</summary>
    public const string Unsynced = "unsynced";

    public static readonly string[] Files = [Synced, Corrupt, Missing, Unsynced];

    /// <summary>Share of a folder's direct content that must be synchronized for the folder to count as synchronized.</summary>
    public const double FolderThreshold = 0.8;
}

/// <summary>Where a parent root lands here.</summary>
public sealed record BackupTarget(int ParentRootId, string ParentPath, string LocalPath, int? RootId, string? RelPath, long? EntryId);

public sealed record BackupSyncResult(
    IReadOnlyList<BackupTarget> Targets,
    IReadOnlyList<PathMapping> Mappings,
    IReadOnlyList<PathMapping> Detected,
    IReadOnlyDictionary<string, long> Files,
    long Folders,
    long SyncedFolders,
    long Unmapped);

/// <summary>
/// Compares the local files and folders inside the backup folders with the parent ANalyze (the backup server) and replaces the
/// <c>BackupFiles</c> table. Rules:
/// <list type="bullet">
/// <item>a file is synchronized when the parent has a file at the same (mapped) path;</item>
/// <item>a folder is synchronized when at least 80% of its direct files and sub-folders (by count) are synchronized, or when it is
/// identical to the parent's folder (same entries, every file the same size and hash — this also covers empty folders); a folder
/// without any file below it that is not synchronized holds no data to lose, so it does not count for its parent's share (an empty
/// folder the parent lacks does not make its parent less synchronized), while an identical one counts as synchronized;</item>
/// <item>inside a synchronized folder, a file whose parent copy differs in size or hash is corrupt, and a file the parent lacks is missing.</item>
/// </list>
/// Paths are translated with the mappings (parent path → local path); a parent root whose sample files are mostly not found at the mapped
/// path gets a mapping detected from file names and sizes. <paramref name="notBackups"/> are pairs (parent folder → folder here) the user
/// said are not backups of each other: nothing below the parent folder is ever matched with anything below the local one, neither by a
/// mapping (configured or detected) nor as a backed-up folder.
/// </summary>
public sealed class BackupSync(DbConnection conn, RootRegistry roots, IReadOnlyList<PathMapping>? notBackups = null)
{
    private readonly IReadOnlyList<PathMapping> _notBackups = notBackups ?? [];

    private bool NotBackup(string parentPath, string localPath) => _notBackups.Count > 0 && IsNotBackup(_notBackups, parentPath, localPath);

    /// <summary>Whether a parent path and a local path lie inside a pair the user said are not backups of each other.</summary>
    public static bool IsNotBackup(IEnumerable<PathMapping> pairs, string parentPath, string localPath)
    {
        static string Trim(string p) => p.Length > 1 ? p.Replace('\\', '/').TrimEnd('/') : p;
        static bool Under(string path, string dir) => dir == "/" || path == dir || path.StartsWith(dir + "/", StringComparison.Ordinal);
        var (p, l) = (Trim(parentPath), Trim(localPath));
        return pairs.Any(n => !string.IsNullOrWhiteSpace(n.From) && !string.IsNullOrWhiteSpace(n.To) && Under(p, Trim(n.From.Trim())) && Under(l, Trim(n.To.Trim())));
    }

    public delegate Task<ExportPage> FetchPage(int rootId, string? after, CancellationToken ct);

    private const int Sample = 200;

    /// <summary>Files only the parent has that are kept, the largest first.</summary>
    public const int MaxBackupOnly = 100_000;

    public static bool FolderSynced(int children, int synced, bool identical) =>
        identical || (children > 0 && synced >= children * BackupStates.FolderThreshold);

    /// <summary>Different size, or both content hashes known and different.</summary>
    public static bool Differs(long size, string? hash, long parentSize, string? parentHash) =>
        size != parentSize || (hash is not null && parentHash is not null && hash != parentHash);

    /// <summary>
    /// How the content hashes of a file and its copy on the parent compare, for the UI's wording: <c>same</c>, <c>differs</c>, or which side
    /// has not calculated it yet (<c>notHere</c>, <c>notOnBackup</c>, <c>neither</c>) — then only the sizes were compared.
    /// </summary>
    public static string HashCheck(string? hash, string? parentHash) => (hash, parentHash) switch
    {
        (null, null) => "neither",
        (null, _) => "notHere",
        (_, null) => "notOnBackup",
        _ => hash == parentHash ? "same" : "differs",
    };

    public static string FileState(bool onParent, bool differs, bool folderSynced) =>
        onParent ? (folderSynced && differs ? BackupStates.Corrupt : BackupStates.Synced) : (folderSynced ? BackupStates.Missing : BackupStates.Unsynced);

    private sealed class Node
    {
        public long Id;
        public long? ParentId;
        public bool IsDir;
        public int Depth;
        public bool OnParent;
        public bool Differs;
        public bool Verified;
        public long? ParentSize;
        public string? ParentHash;
        public int ParentChildren;
        /// <summary>Direct entries, all of them (for <see cref="Identical"/>).</summary>
        public int AllChildren;
        /// <summary>Direct entries that count for the synchronized share (see the class summary).</summary>
        public int Children;
        /// <summary>A file somewhere below (or this is a file).</summary>
        public bool HasFiles;
        public int SyncedChildren;
        public bool AllIdentical = true;
        public bool Identical;
        public bool Synced;
        public string State = BackupStates.Unsynced;
    }

    /// <summary>
    /// Reads the parent's tree into a temp table, then compares and replaces <c>BackupFiles</c>. Reading the parent (the slow part, over
    /// the network) needs no lock on the index: it only writes the connection's temp table and looks up a few sample paths.
    /// <paramref name="lockIndex"/>, when given, is taken for the comparison and the writes; <paramref name="whileLocked"/> runs
    /// before it is released (e.g. to write labels).
    /// </summary>
    public async Task<BackupSyncResult> RunAsync(ExportInfo info, IReadOnlyList<PathMapping> configured, FetchPage fetch, IProgress<IntegrationProgress> progress, CancellationToken ct,
        Func<CancellationToken, Task<IDisposable>>? lockIndex = null, Action<BackupSyncResult>? whileLocked = null)
    {
        var mappings = configured.ToList();
        var detected = new List<PathMapping>();
        long seen = 0, unmapped = 0;
        var total = info.Roots.Sum(r => r.Files);

        Exec("DROP TABLE IF EXISTS ParentStage");
        Exec($"CREATE TEMP TABLE ParentStage (RootId INTEGER NOT NULL, RelPath {conn.Text()} NOT NULL, ParentRel {conn.Text()}, IsDir BOOLEAN NOT NULL, Size BIGINT NOT NULL, Hash {conn.Text()})");
        Exec("CREATE UNIQUE INDEX IX_ParentStage_Path ON ParentStage (RootId, RelPath)");
        Exec("CREATE INDEX IX_ParentStage_Parent ON ParentStage (RootId, ParentRel)");
        using var ins = Cmd("INSERT INTO ParentStage (RootId, RelPath, ParentRel, IsDir, Size, Hash) VALUES (@r, @p, @parent, @d, @s, @h) ON CONFLICT DO NOTHING",
            "@r", "@p", "@parent", "@d", "@s", "@h");

        // 1. The parent's tree, at the local paths it maps to.
        var targets = new List<BackupTarget>();
        foreach (var root in info.Roots)
        {
            var parentRoot = root.Path.TrimEnd('/');
            string Abs(string rel) => rel.Length == 0 ? parentRoot : parentRoot + "/" + rel;

            var page = await fetch(root.Id, null, ct);
            var sample = page.Items.Where(f => !f.D).Take(Sample).ToList();
            if (sample.Count > 0 && Found(sample, Abs, mappings) * 5 < sample.Count)
            {
                // Mostly not where the mappings say: learn the prefix from files found by name and size.
                var matcher = new PathMatcher(conn, roots, mappings);
                matcher.Detect(sample.Select(f => (Abs(f.P), f.S)), Sample);
                var better = matcher.Detected.Where(d => configured.All(c => c.From.TrimEnd('/') != d.From.TrimEnd('/')) && !NotBackup(d.From, d.To)).ToList();
                if (better.Count > 0 && Found(sample, Abs, [.. better, .. mappings]) > Found(sample, Abs, mappings))
                {
                    detected.AddRange(better);
                    mappings.InsertRange(0, better);
                }
            }

            // Backed-up folders: the root itself when it maps to a folder here, else every mapping that starts inside it
            // (the backup may live in a sub-folder of the server's root, e.g. /backup/nas1 → /library).
            var starts = new List<string> { parentRoot };
            if (Resolve(IntegrationSettings.MapPath(parentRoot, mappings)).Root is null)
            {
                starts = mappings.Select(m => m.From.TrimEnd('/'))
                    .Where(f => f.StartsWith(parentRoot + "/", StringComparison.Ordinal) && Resolve(IntegrationSettings.MapPath(f, mappings)).Root is not null)
                    .Distinct().DefaultIfEmpty(parentRoot).ToList();
            }

            foreach (var start in starts)
            {
                var localPath = IntegrationSettings.MapPath(start, mappings);
                if (NotBackup(start, localPath))
                {
                    continue;
                }

                var (tRoot, tRel) = Resolve(localPath);
                targets.Add(new BackupTarget(root.Id, start, localPath, tRoot, tRel, null));
                if (tRoot is { } t)
                {
                    // The folder itself exists on the parent; it is nobody's child here.
                    Insert(ins, t, tRel!, null, true, 0, null);
                }
            }

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                using (var tx = conn.BeginTransaction())
                {
                    ins.Transaction = tx;
                    foreach (var f in page.Items)
                    {
                        seen += f.D ? 0 : 1;
                        var abs = Abs(f.P);
                        var local = IntegrationSettings.MapPath(abs, mappings);
                        if (!NotBackup(abs, local) && Resolve(local) is ({ } r, { } rel))
                        {
                            Insert(ins, r, rel, Parent(rel), f.D, f.S, f.H);
                        }
                        else
                        {
                            unmapped++;
                        }
                    }

                    tx.Commit();
                    ins.Transaction = null;
                }

                progress.Report(new IntegrationProgress("reading the parent", seen, total, root.Path));
                if (page.Next is null)
                {
                    break;
                }

                page = await fetch(root.Id, page.Next, ct);
            }
        }

        // 2. Local entries inside the backup folders (outermost targets only), deepest first so folders see their children's results.
        using var lease = lockIndex is null ? null : await lockIndex(ct);
        progress.Report(new IntegrationProgress("comparing", 0, 0));
        // Looked up under the lock: a walk that ran meanwhile may have added or removed the folders.
        targets = targets.Select(t => t with { EntryId = t.RootId is { } tr ? DirId(tr, t.RelPath!) : null }).ToList();
        var scopes = targets.Where(t => t.EntryId is not null).Select(t => (Root: t.RootId!.Value, Rel: t.RelPath!)).Distinct().ToList();
        scopes = scopes.Where(s => !scopes.Any(o => o != s && o.Root == s.Root && (o.Rel.Length == 0 || s.Rel.StartsWith(o.Rel + "/", StringComparison.Ordinal)))).ToList();
        var nodes = new Dictionary<long, Node>();
        foreach (var (root, rel) in scopes)
        {
            using var q = conn.CreateCommand();
            var range = rel.Length == 0 ? "" : "AND (e.RelPath = @rel OR (e.RelPath >= @from AND e.RelPath < @to))";
            q.CommandText = $"""
                SELECT e.Id, e.ParentId, e.IsDir, e.Depth, CASE WHEN e.IsDir = TRUE THEN e.TotalSize ELSE e.Size END, e.FullHash,
                       p.IsDir, p.Size, p.Hash,
                       CASE WHEN e.IsDir = TRUE THEN (SELECT COUNT(*) FROM ParentStage c WHERE c.RootId = e.RootId AND c.ParentRel = e.RelPath) ELSE 0 END
                FROM Entries e LEFT JOIN ParentStage p ON p.RootId = e.RootId AND p.RelPath = e.RelPath
                WHERE e.RootId = @r {range} AND e.IsSymlink = FALSE
                """;
            q.Parameters.AddWithValue("@r", root);
            q.Parameters.AddWithValue("@rel", rel);
            q.Parameters.AddWithValue("@from", rel + "/");
            q.Parameters.AddWithValue("@to", rel + "0");
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                var isDir = r.GetBoolean(2);
                var onParent = !r.IsDBNull(6) && r.GetBoolean(6) == isDir;
                var size = r.GetInt64(4);
                var hash = r.IsDBNull(5) ? null : r.GetString(5);
                var pSize = onParent ? r.GetInt64(7) : 0;
                var pHash = onParent && !r.IsDBNull(8) ? r.GetString(8) : null;
                nodes[r.GetInt64(0)] = new Node
                {
                    Id = r.GetInt64(0),
                    ParentId = r.IsDBNull(1) ? null : r.GetInt64(1),
                    IsDir = isDir,
                    Depth = r.GetInt32(3),
                    OnParent = onParent,
                    ParentSize = onParent ? pSize : null,
                    ParentHash = isDir ? null : pHash,
                    Differs = onParent && !isDir && Differs(size, hash, pSize, pHash),
                    Verified = onParent && !isDir && hash is not null && hash == pHash,
                    ParentChildren = r.GetInt32(9),
                };
            }
        }

        foreach (var n in nodes.Values.OrderByDescending(n => n.Depth))
        {
            if (n.IsDir)
            {
                n.Identical = n.OnParent && n.AllIdentical && n.ParentChildren == n.AllChildren;
                n.Synced = FolderSynced(n.Children, n.SyncedChildren, n.Identical);
                n.State = n.Synced ? BackupStates.Synced : BackupStates.Unsynced;
            }
            else
            {
                n.Identical = n.OnParent && !n.Differs;
                n.HasFiles = true;
            }

            if (n.ParentId is { } pid && nodes.TryGetValue(pid, out var parent))
            {
                parent.AllChildren++;
                parent.AllIdentical &= n.Identical;
                parent.HasFiles |= n.HasFiles;
                if (!n.HasFiles && !n.Synced)
                {
                    continue; // empty (only empty folders below) and not on the parent as it is here: neutral
                }

                parent.Children++;
                if (n.IsDir ? n.Synced : n.OnParent)
                {
                    parent.SyncedChildren++;
                }
            }
        }

        var files = BackupStates.Files.ToDictionary(s => s, _ => 0L);
        foreach (var n in nodes.Values.Where(n => !n.IsDir))
        {
            var folderSynced = n.ParentId is { } pid && nodes.TryGetValue(pid, out var p) && p.Synced;
            n.State = FileState(n.OnParent, n.Differs, folderSynced);
            files[n.State]++;
        }

        // 3. Replace the table.
        Exec("DROP TABLE IF EXISTS BackupResult");
        Exec($"CREATE TEMP TABLE BackupResult (Id {conn.IdKey()}, State {conn.Text()} NOT NULL, ParentSize BIGINT, ParentHash {conn.Text()}, Verified BOOLEAN NOT NULL, Children INTEGER NOT NULL, Synced INTEGER NOT NULL)");
        using (var tx = conn.BeginTransaction())
        {
            using var res = Cmd("INSERT INTO BackupResult VALUES (@id, @state, @psize, @phash, @v, @c, @s)", "@id", "@state", "@psize", "@phash", "@v", "@c", "@s");
            res.Transaction = tx;
            foreach (var n in nodes.Values)
            {
                res.Parameters["@id"].Value = n.Id;
                res.Parameters["@state"].Value = n.State;
                res.Parameters["@psize"].Value = (object?)n.ParentSize ?? DBNull.Value;
                res.Parameters["@phash"].Value = (object?)n.ParentHash ?? DBNull.Value;
                res.Parameters["@v"].Value = n.Verified;
                res.Parameters["@c"].Value = n.Children;
                res.Parameters["@s"].Value = n.SyncedChildren;
                res.ExecuteNonQuery();
            }

            Exec("DELETE FROM BackupFiles", tx);
            Exec("""
                INSERT INTO BackupFiles (State, IsDir, EntryId, LocalRootId, LocalRelPath, Size, ParentSize, ParentHash, Verified, Children, SyncedChildren)
                SELECT b.State, e.IsDir, e.Id, e.RootId, e.RelPath, CASE WHEN e.IsDir = TRUE THEN e.TotalSize ELSE e.Size END, b.ParentSize, b.ParentHash, b.Verified, b.Children, b.Synced
                FROM BackupResult b JOIN Entries e ON e.Id = b.Id
                """, tx);
            // Files the parent has and this instance does not: deleted or renamed here, or never here.
            Exec("DELETE FROM BackupOnlyFiles", tx);
            Exec($"""
                INSERT INTO BackupOnlyFiles (LocalRootId, LocalRelPath, Size, Hash)
                SELECT p.RootId, p.RelPath, p.Size, p.Hash FROM ParentStage p LEFT JOIN Entries e ON e.RootId = p.RootId AND e.RelPath = p.RelPath
                WHERE p.IsDir = FALSE AND e.Id IS NULL ORDER BY p.Size DESC LIMIT {MaxBackupOnly}
                """, tx);
            tx.Commit();
        }

        Exec("DROP TABLE BackupResult");
        Exec("DROP TABLE ParentStage");
        var folders = nodes.Values.Count(n => n.IsDir);
        var result = new BackupSyncResult(targets, mappings, detected, files, folders, nodes.Values.Count(n => n.IsDir && n.Synced), unmapped);
        whileLocked?.Invoke(result);
        return result;
    }

    /// <summary>How many of the sample files exist as files at their mapped local path.</summary>
    private int Found(IEnumerable<ExportFile> sample, Func<string, string> abs, IReadOnlyList<PathMapping> mappings)
    {
        using var find = Cmd("SELECT 1 FROM Entries WHERE RootId = @r AND RelPath = @p AND IsDir = FALSE", "@r", "@p");
        var n = 0;
        foreach (var f in sample)
        {
            var local = IntegrationSettings.MapPath(abs(f.P), mappings);
            if (!NotBackup(abs(f.P), local) && Resolve(local) is ({ } r, { } rel))
            {
                find.Parameters["@r"].Value = r;
                find.Parameters["@p"].Value = rel;
                n += find.ExecuteScalar() is null ? 0 : 1;
            }
        }

        return n;
    }

    private (int? Root, string? Rel) Resolve(string path) => Resolve(roots, path);

    /// <summary>Local root and relative path for an absolute path, by the longest root that contains it (never the trash).</summary>
    internal static (int? Root, string? Rel) Resolve(RootRegistry roots, string path)
    {
        path = path.Length > 1 ? path.TrimEnd('/') : path;
        var root = roots.All.Where(r => !r.Missing && RootRegistry.IsUnder(r.Path, path)).OrderByDescending(r => r.Path.Length).FirstOrDefault();
        if (root is null)
        {
            return (null, null);
        }

        var prefix = root.Path.TrimEnd('/');
        var rel = path.Length <= prefix.Length ? "" : path[(prefix.Length + 1)..];
        // The trash is not part of the backup.
        return rel == RootRegistry.TrashFolder || rel.StartsWith(RootRegistry.TrashFolder + "/", StringComparison.Ordinal) ? (null, null) : (root.Id, rel);
    }

    /// <summary>The parent path of a local path, through the mappings in reverse; null when no mapping leads there.</summary>
    public static string? ToParentPath(string localPath, IReadOnlyList<PathMapping> mappings)
    {
        var best = mappings
            .Select(m => (From: m.From.TrimEnd('/'), To: m.To.TrimEnd('/')))
            .Where(m => m.To.Length > 0 && (localPath == m.To || localPath.StartsWith(m.To + "/", StringComparison.Ordinal)))
            .OrderByDescending(m => m.To.Length)
            .FirstOrDefault();
        return best.To is null ? null : best.From + localPath[best.To.Length..];
    }

    private static void Insert(DbCommand ins, int root, string rel, string? parent, bool dir, long size, string? hash)
    {
        ins.Parameters["@r"].Value = root;
        ins.Parameters["@p"].Value = rel;
        ins.Parameters["@parent"].Value = (object?)parent ?? DBNull.Value;
        ins.Parameters["@d"].Value = dir;
        ins.Parameters["@s"].Value = size;
        ins.Parameters["@h"].Value = (object?)hash ?? DBNull.Value;
        ins.ExecuteNonQuery();
    }

    internal static string Parent(string rel) => rel.LastIndexOf('/') is var i and > 0 ? rel[..i] : "";

    private long? DirId(int root, string rel)
    {
        using var q = conn.CreateCommand();
        q.CommandText = "SELECT Id FROM Entries WHERE RootId = @r AND RelPath = @p AND IsDir = TRUE";
        q.Parameters.AddWithValue("@r", root);
        q.Parameters.AddWithValue("@p", rel);
        return q.ExecuteScalar() as long?;
    }

    private DbCommand Cmd(string sql, params string[] names)
    {
        var c = conn.CreateCommand();
        c.CommandText = sql;
        foreach (var n in names)
        {
            c.Parameters.AddWithValue(n, null);
        }

        return c;
    }

    private void Exec(string sql, DbTransaction? tx = null)
    {
        using var c = conn.CreateCommand();
        c.Transaction = tx;
        c.CommandText = sql;
        c.ExecuteNonQuery();
    }
}

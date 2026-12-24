using ANalyze.Domain;
using ANalyze.Infrastructure;
using ANalyze.Infrastructure.Data;
using ANalyze.Infrastructure.Roots;
using ANalyze.Scanner;
using Microsoft.EntityFrameworkCore;

namespace ANalyze.Actions;

/// <summary>
/// A selection to plan. <see cref="Destination"/> is the move target template; for a restore it is where the local file is kept
/// instead of going to the trash (e.g. <c>{relDir}/~{name}</c>; null = the trash). <see cref="KeepOverwritten"/>: with the Overwrite policy,
/// where a move keeps the file it would overwrite (a template on that file, e.g. <c>{relDir}/~{name}</c>; null = it is lost).
/// </summary>
public sealed record ManualPlanRequest(
    string? Name,
    ActionOp Op,
    IReadOnlyList<long> EntryIds,
    string? Destination,
    ConflictPolicy Conflict = ConflictPolicy.Rename,
    PlanSource Source = PlanSource.Manual,
    string? KeepOverwritten = null);

/// <summary>Which copies of duplicates to remove. <see cref="KeepIds"/>: copies (entry ids) to keep whatever <see cref="Keep"/> says for their group.</summary>
public sealed record DedupePlanRequest(
    string? Name,
    DedupeKeep Keep,
    ActionOp Op,
    IReadOnlyList<string>? PreferredFolders,
    IReadOnlyList<string>? Hashes,
    int? RootId,
    string? PathPrefix,
    long MinSize = 0,
    IReadOnlyList<long>? KeepIds = null);

/// <summary>
/// One file of a folder comparison to plan. With <see cref="KeepId"/> it is removed (with the plan's removal action), because that file
/// holds the same content — or, with <see cref="OtherVersion"/>, because that version is the one to keep. With <see cref="MoveTo"/> it moves there
/// (on <see cref="MoveRootId"/>, null = its own root): <see cref="OnConflict"/> Skip leaves it when something is there, Rename adds " (2)",
/// Overwrite replaces the file there, which goes to the trash or to the <see cref="KeepReplaced"/> template.
/// </summary>
public sealed record FolderPick(long EntryId, long? KeepId, string? MoveTo)
{
    public bool OtherVersion { get; init; }

    public int? MoveRootId { get; init; }

    public ConflictPolicy OnConflict { get; init; } = ConflictPolicy.Skip;

    public string? KeepReplaced { get; init; }
}

/// <summary>
/// A file removed because an archive (or an archive's extracted files) holds the same: see <see cref="ActionItem.ArchiveId"/> for what is
/// checked at apply. <see cref="KeepPath"/> is where the content stays, for the review.
/// </summary>
public sealed record ArchiveRemoval(long EntryId, long ArchiveId, string? MemberPath, int KeepRootId, string KeepPath, bool Include = true, string? Warning = null);

/// <summary>A file only the backup has, to be created here.</summary>
public sealed record BackupPick(int RootId, string RelPath, long Size, string Location);

/// <summary>
/// One file of an extracted archive to extract again (<c>POST /archives/extractions/repair</c>): archive <see cref="ArchiveId"/>'s member
/// <see cref="MemberPath"/> goes to <see cref="DiskPath"/> on <see cref="RootId"/>, over the damaged file <see cref="EntryId"/> or, without one,
/// where the missing file belongs.
/// </summary>
public sealed record ArchivePick(long ArchiveId, string MemberPath, long Size, long? Crc, int RootId, string DiskPath, long? EntryId);

/// <summary>What adding a selection to a plan did: items now in the plan, items added, items they replaced.</summary>
public sealed record PlanAddResult(int Id, string Name, int Items, int Added, int Replaced);

/// <summary>Builds draft plans. Nothing touches the disk until a plan is applied.</summary>
public sealed class PlanBuilder(IDbContextFactory<AnalyzeDbContext> dbf, RootRegistry roots, IEnumerable<IBackupSource> backups)
{
    public const int MaxItems = 200_000;

    public async Task<ActionPlan> CreateAsync(ManualPlanRequest req, CancellationToken ct)
    {
        Validate(req);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var items = await BuildItemsAsync(db, req, req.Conflict, [], ct);
        return await SaveAsync(db, string.IsNullOrWhiteSpace(req.Name) ? DefaultName(req.Op, items.Count) : req.Name.Trim(), req.Source, req.Conflict, items, ct);
    }

    /// <summary>
    /// Adds a selection to a draft plan. An entry the plan already has gets the new action instead (this is also how an item's action
    /// is changed); a new folder replaces the plan's items inside it, and a new item inside a folder the plan already covers is left
    /// out with a warning. Move targets follow the plan's conflict policy.
    /// </summary>
    public async Task<PlanAddResult> AddAsync(int planId, ManualPlanRequest req, CancellationToken ct)
    {
        Validate(req);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var plan = await LoadDraftAsync(db, planId, ct);
        var selected = req.EntryIds.ToHashSet();
        bool Kept(ActionItem i) => !(i.EntryId is { } e && selected.Contains(e));
        var taken = Taken(plan.Items.Where(Kept));

        var items = await BuildItemsAsync(db, req, plan.Conflict, taken, ct);
        return await MergeAsync(db, plan, items, selected, ct);
    }

    /// <summary>Adds duplicates to remove (or hard-link) to a draft plan, like <see cref="AddAsync"/>: a file the plan has gets the new action.</summary>
    public async Task<PlanAddResult> AddDedupeAsync(int planId, DedupePlanRequest req, CancellationToken ct)
    {
        ValidateDedupe(req.Op);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var plan = await LoadDraftAsync(db, planId, ct);
        var items = await BuildDedupeItemsAsync(db, req, ct);
        return await MergeAsync(db, plan, items, [], ct);
    }

    /// <summary>
    /// A plan from a folder comparison (<c>POST /duplicates/compare/plan</c>): removals of copies are shaped like dedupe items (kept copy and
    /// content hash, re-checked at apply). <paramref name="planId"/> adds to that draft instead.
    /// </summary>
    public async Task<PlanAddResult> PlanFolderAsync(int? planId, string? name, IReadOnlyList<FolderPick> picks, ActionOp removeOp, CancellationToken ct)
    {
        ValidateDedupe(removeOp);
        CheckCount(picks.Count, "Nothing to plan with these choices.");
        await using var db = await dbf.CreateDbContextAsync(ct);
        var plan = planId is { } pid ? await LoadDraftAsync(db, pid, ct) : null;
        var taken = Taken(plan?.Items);
        var entries = await LoadEntriesAsync(db, picks.Select(p => p.EntryId).Concat(picks.Select(p => p.KeepId).OfType<long>()), ct);
        var items = new List<ActionItem>(picks.Count);
        foreach (var p in picks)
        {
            if (!entries.TryGetValue(p.EntryId, out var e) || e.IsDir)
            {
                continue;
            }

            var item = Item(e, removeOp);
            if (p.KeepId is { } kid)
            {
                if (!entries.TryGetValue(kid, out var k))
                {
                    continue;
                }

                (item.KeepPath, item.KeepRootId) = (k.RelPath, k.RootId);
                if (p.OtherVersion)
                {
                    // Not a copy: no hash to compare, and a hard link would replace its content. Apply only checks that the kept version is there.
                    item.Op = removeOp == ActionOp.Delete ? ActionOp.Delete : ActionOp.Trash;
                    item.Warning = "Another version, not a copy: the kept file has other content";
                    MarkReadOnly(item);
                    items.Add(item);
                    continue;
                }

                item.ExpectedHash = e.FullHash;
                if (e.FullHash is null || e.FullHash != k.FullHash || e.Size == 0)
                {
                    (item.Included, item.Warning) = (false, "The other folder's file is not known to have the same content");
                }
                else if (e.Inode != 0 && e.Inode == k.Inode && e.Dev == k.Dev)
                {
                    (item.Included, item.Warning) = (false, "The same file (a hard link): removing it frees nothing");
                }
                else if (removeOp == ActionOp.Hardlink && (k.RootId != e.RootId || k.Dev != e.Dev))
                {
                    (item.Included, item.Warning) = (false, "Kept copy is on another filesystem; a hard link is impossible");
                }
            }
            else if (p.MoveTo is { Length: > 0 } to)
            {
                item.Op = ActionOp.Move;
                item.TargetRootId = p.MoveRootId is { } mr && mr != e.RootId ? mr : null;
                item.ReplaceTarget = p.OnConflict == ConflictPolicy.Overwrite;
                ResolveTarget(item, to, p.OnConflict, taken, p.KeepReplaced);
            }
            else
            {
                continue;
            }

            MarkReadOnly(item);
            items.Add(item);
        }

        var moves = items.Count(i => i.Op == ActionOp.Move);
        name ??= moves == 0 ? $"Folder copies: {removeOp.ToString().ToLowerInvariant()} {items.Count} file(s)" : $"Merge folders: move {moves}, {removeOp.ToString().ToLowerInvariant()} {items.Count - moves}";
        return await FinishAsync(db, plan, name, moves == 0 ? PlanSource.Dedupe : PlanSource.Manual, items, ct);
    }

    /// <summary>
    /// A plan that removes files an archive makes unnecessary: extracted copies of its files, the archive itself while its files are
    /// extracted, or an archive whose files are all in another one. <paramref name="planId"/> adds to that draft instead.
    /// </summary>
    public async Task<PlanAddResult> PlanArchiveRemovalAsync(int? planId, string name, IReadOnlyList<ArchiveRemoval> picks, ActionOp op, CancellationToken ct)
    {
        if (op is not (ActionOp.Trash or ActionOp.Delete))
        {
            throw new ArgumentException("Only trash or delete.");
        }

        CheckCount(picks.Count, "Nothing to remove.");
        await using var db = await dbf.CreateDbContextAsync(ct);
        var plan = planId is { } pid ? await LoadDraftAsync(db, pid, ct) : null;
        var entries = await LoadEntriesAsync(db, picks.Select(p => p.EntryId), ct);
        var items = new List<ActionItem>(picks.Count);
        foreach (var p in picks.DistinctBy(p => p.EntryId))
        {
            if (!entries.TryGetValue(p.EntryId, out var e) || e.IsDir)
            {
                continue;
            }

            var item = Item(e, op);
            (item.ArchiveId, item.TargetPath, item.KeepRootId, item.KeepPath, item.Included, item.Warning) = (p.ArchiveId, p.MemberPath, p.KeepRootId, p.KeepPath, p.Include, p.Warning);
            MarkReadOnly(item);
            items.Add(item);
        }

        return await FinishAsync(db, plan, name, PlanSource.Dedupe, items, ct);
    }

    /// <summary>A plan that creates files only the backup has (<see cref="ActionOp.Restore"/> without an entry). <paramref name="planId"/> adds to that draft instead.</summary>
    public async Task<PlanAddResult> PlanBackupOnlyAsync(int? planId, string? name, IReadOnlyList<BackupPick> picks, CancellationToken ct)
    {
        CheckCount(picks.Count, "No files to restore.");
        await using var db = await dbf.CreateDbContextAsync(ct);
        var plan = planId is { } pid ? await LoadDraftAsync(db, pid, ct) : null;
        var taken = Taken(plan?.Items);
        var items = new List<ActionItem>(picks.Count);
        foreach (var p in picks.DistinctBy(p => (p.RootId, p.RelPath)))
        {
            var item = new ActionItem { RootId = p.RootId, Op = ActionOp.Restore, SourcePath = p.RelPath, TargetPath = p.Location, ExpectedSize = p.Size };
            CheckFree(item, taken);
            MarkReadOnly(item);
            items.Add(item);
        }

        return await FinishAsync(db, plan, name ?? $"Restore {items.Count} file(s) only the backup has", PlanSource.Manual, items, ct);
    }

    private static void CheckCount(int count, string none)
    {
        if (count == 0)
        {
            throw new ArgumentException(none);
        }

        if (count > MaxItems)
        {
            throw new ArgumentException($"Too many items (max {MaxItems}).");
        }
    }

    private static async Task<Dictionary<long, Entry>> LoadEntriesAsync(AnalyzeDbContext db, IEnumerable<long> ids, CancellationToken ct)
    {
        var entries = new Dictionary<long, Entry>();
        foreach (var chunk in ids.Distinct().Chunk(5000))
        {
            foreach (var e in await db.Entries.AsNoTracking().Where(e => chunk.Contains(e.Id)).ToListAsync(ct))
            {
                entries[e.Id] = e;
            }
        }

        return entries;
    }

    private static ActionItem Item(Entry e, ActionOp op) => new()
    {
        EntryId = e.Id,
        RootId = e.RootId,
        Op = op,
        SourcePath = e.RelPath,
        ExpectedSize = e.Size,
        ExpectedMTime = e.MTime,
    };

    /// <summary>Paths (with their root) the items of a plan will create.</summary>
    private static HashSet<(int Root, string Path)> Taken(IEnumerable<ActionItem>? items)
    {
        var taken = new HashSet<(int, string)>();
        foreach (var i in items ?? [])
        {
            if (i is { Op: ActionOp.Move, TargetPath: { } target })
            {
                taken.Add((i.TargetRootId ?? i.RootId, target));
            }

            if (i is { Op: ActionOp.Restore or ActionOp.Move or ActionOp.Extract, KeepPath: { } keep })
            {
                taken.Add((i.KeepRootId ?? i.RootId, keep));
            }

            if (i is { Op: ActionOp.Restore or ActionOp.Extract, EntryId: null })
            {
                taken.Add((i.RootId, i.SourcePath));
            }
        }

        return taken;
    }

    /// <summary>For an item that creates a file: leaves it out when something is at that path, or another item puts a file there.</summary>
    private void CheckFree(ActionItem item, HashSet<(int Root, string Path)> taken)
    {
        if (!taken.Add((item.RootId, item.SourcePath)))
        {
            (item.Included, item.Warning) = (false, "This plan already puts a file there");
        }
        else if (roots.Get(item.RootId) is { } root && Path.Exists(RootRegistry.Combine(root.Path, item.SourcePath)))
        {
            (item.Included, item.Warning) = (false, "Something is at that path now (scan again)");
        }
    }

    /// <summary>Adds the items to the draft, or saves them as a new one.</summary>
    private static async Task<PlanAddResult> FinishAsync(AnalyzeDbContext db, ActionPlan? plan, string name, PlanSource source, List<ActionItem> items, CancellationToken ct)
    {
        if (plan is not null)
        {
            return await MergeAsync(db, plan, items, [], ct);
        }

        var created = await SaveAsync(db, name.Trim(), source, ConflictPolicy.Skip, items, ct);
        return new PlanAddResult(created.Id, created.Name, items.Count, items.Count, 0);
    }

    private static async Task<ActionPlan> SaveAsync(AnalyzeDbContext db, string name, PlanSource source, ConflictPolicy conflict, List<ActionItem> items, CancellationToken ct)
    {
        var plan = new ActionPlan
        {
            Name = name,
            Source = source,
            Status = PlanStatus.Draft,
            Conflict = conflict,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        plan.Items.AddRange(items);
        await MarkInUseAsync(db, plan.Items, ct);
        await MarkConflictsAsync(db, plan, ct);
        db.ActionPlans.Add(plan);
        await db.SaveChangesAsync(ct);
        return plan;
    }

    /// <summary>
    /// A plan that extracts archive files again into an extraction (<see cref="ActionOp.Extract"/>): damaged copies are replaced — the
    /// damaged file goes to the trash, or with <paramref name="keepTemplate"/> (e.g. <c>{relDir}/~{name}</c>) is kept there — and missing
    /// files are created. <paramref name="planId"/> adds to that draft instead.
    /// </summary>
    public async Task<PlanAddResult> PlanArchiveAsync(int? planId, string? name, IReadOnlyList<ArchivePick> picks, string? keepTemplate, CancellationToken ct)
    {
        CheckCount(picks.Count, "Nothing to extract: every file of the archive is there and fine.");
        await using var db = await dbf.CreateDbContextAsync(ct);
        var plan = planId is { } pid ? await LoadDraftAsync(db, pid, ct) : null;
        var taken = Taken(plan?.Items);
        var categories = await db.Categories.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Name, ct);
        var entries = await LoadEntriesAsync(db, picks.Select(p => p.EntryId).OfType<long>(), ct);
        var items = new List<ActionItem>(picks.Count);
        // The same disk path from two copies of one archive: planned once.
        foreach (var p in picks.DistinctBy(p => (p.RootId, p.DiskPath)))
        {
            var item = new ActionItem
            {
                RootId = p.RootId,
                Op = ActionOp.Extract,
                SourcePath = p.DiskPath,
                TargetPath = p.MemberPath,
                ArchiveId = p.ArchiveId,
                ExpectedSize = p.Size,
                Warning = p.Crc is null ? "The archive has no CRC32 for it: only the size is checked" : null,
            };
            if (p.EntryId is { } id)
            {
                if (!entries.TryGetValue(id, out var e))
                {
                    continue;
                }

                item.EntryId = e.Id;
                (item.ExpectedSize, item.ExpectedMTime) = (e.Size, e.MTime);
                if (e.IsDir || e.IsSymlink)
                {
                    (item.Included, item.Warning) = (false, e.IsDir ? "A folder is where the file belongs" : "A symbolic link is where the file belongs");
                }
                else if (!string.IsNullOrWhiteSpace(keepTemplate))
                {
                    var facts = new TemplateFacts(e.Name, e.RelPath, e.Ext, e.CategoryId is { } c && categories.TryGetValue(c, out var n) ? n : null, e.Kind.ToString(), e.MTime, e.Size);
                    var warning = item.Warning;
                    item.Warning = null;
                    KeepLocal(item, keepTemplate, facts, taken);
                    item.Warning = (warning, item.Warning) switch
                    {
                        (null, var w) => w,
                        (var w, null) => w,
                        var (a, b) => $"{a}; {b}",
                    };
                }
            }
            else
            {
                CheckFree(item, taken);
            }

            MarkReadOnly(item);
            items.Add(item);
        }

        return await FinishAsync(db, plan, string.IsNullOrWhiteSpace(name) ? $"Extract {items.Count} file(s) from the archive" : name, PlanSource.Manual, items, ct);
    }

    private static async Task<ActionPlan> LoadDraftAsync(AnalyzeDbContext db, int planId, CancellationToken ct)
    {
        var plan = await db.ActionPlans.Include(p => p.Items).FirstOrDefaultAsync(p => p.Id == planId, ct)
            ?? throw new KeyNotFoundException($"Plan {planId} not found.");
        return plan.Status == PlanStatus.Draft ? plan : throw new InvalidOperationException("Only draft plans can be changed.");
    }

    /// <summary>
    /// Puts new items into a draft: items of the same entries (or of <paramref name="selected"/>) and items inside a new folder are
    /// replaced; a new item inside a folder the plan already covers is left out with a warning.
    /// </summary>
    private static async Task<PlanAddResult> MergeAsync(AnalyzeDbContext db, ActionPlan plan, List<ActionItem> items, HashSet<long> selected, CancellationToken ct)
    {
        var ids = items.Where(i => i.EntryId is not null).Select(i => i.EntryId!.Value).Concat(selected).ToHashSet();
        var dirs = items.Where(i => i.IsDir).Select(i => (i.RootId, i.SourcePath)).ToList();
        var replaced = plan.Items
            .Where(i => (i.EntryId is { } e && ids.Contains(e)) || dirs.Any(d => d.RootId == i.RootId && Inside(i.SourcePath, d.SourcePath)))
            .ToList();
        foreach (var r in replaced)
        {
            plan.Items.Remove(r);
            db.ActionItems.Remove(r);
        }

        var covering = plan.Items.Where(i => i.IsDir).ToList();
        foreach (var item in items)
        {
            if (covering.FirstOrDefault(d => d.RootId == item.RootId && Inside(item.SourcePath, d.SourcePath)) is { } d)
            {
                item.Included = false;
                item.Warning = $"Inside {d.SourcePath}, which this plan already covers ({d.Op.ToString().ToLowerInvariant()})";
            }
        }

        await MarkInUseAsync(db, items, ct);
        plan.Items.AddRange(items);
        await MarkConflictsAsync(db, plan, ct);
        plan.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return new PlanAddResult(plan.Id, plan.Name, plan.Items.Count, items.Count, replaced.Count);
    }

    /// <summary>The item takes its file (or folder) away: trash or delete. A move or a hard link keeps the data.</summary>
    public static bool Removes(ActionItem i) => i.Op is ActionOp.Trash or ActionOp.Delete;

    /// <summary>Applied items whose old file is in the plan's trash: trashed, or replaced (by a restore, an extraction or a move) without keeping it elsewhere.</summary>
    public static readonly System.Linq.Expressions.Expression<Func<ActionItem, bool>> InTrash = i => i.Status == ItemStatus.Done
        && (i.Op == ActionOp.Trash
            || ((i.Op == ActionOp.Restore || i.Op == ActionOp.Extract) && i.EntryId != null && i.KeepPath == null)
            || (i.Op == ActionOp.Move && i.ReplaceTarget && i.KeepPath == null));

    /// <summary>The item's file is that path, or its folder contains it.</summary>
    public static bool Covers(ActionItem i, int rootId, string path) =>
        i.RootId == rootId && (i.SourcePath == path || (i.IsDir && Inside(path, i.SourcePath)));

    private const string KeptRemoved = "The kept copy of a duplicate this plan removes: only the first of the two that runs is applied";
    private const string KeepGone = "Its kept copy is removed by another item of this plan: only the first of the two that runs is applied";

    private const string ArchiveToo = "This plan also removes the archive these files came from: only the first of the two that runs is applied";
    private const string ExtractedToo = "This plan also removes this archive's extracted files: only the first of the two that runs is applied";
    private const string ArchiveAndCopy = "This plan removes both an archive and the folder it was extracted to: nothing of it would be left";

    /// <summary>Warnings about items that take away what another item of the plan relies on, worked out again whenever the plan changes.</summary>
    private static async Task MarkConflictsAsync(AnalyzeDbContext db, ActionPlan plan, CancellationToken ct)
    {
        foreach (var i in plan.Items.Where(i => i.Warning is KeptRemoved or KeepGone or ArchiveToo or ExtractedToo or ArchiveAndCopy))
        {
            i.Warning = null;
        }

        MarkKeptConflicts(plan);

        // Extracted files removed because the archive has them, and the archive removed because they are extracted.
        var archives = plan.Items.Where(i => i.Included && Removes(i) && i.ArchiveId is not null && i.ArchiveId == i.EntryId).ToDictionary(i => i.ArchiveId!.Value);
        foreach (var i in plan.Items.Where(i => archives.Count > 0 && i.Included && Removes(i) && i.ArchiveId is not null && i.TargetPath is not null))
        {
            if (archives.TryGetValue(i.ArchiveId!.Value, out var archive))
            {
                i.Warning ??= ArchiveToo;
                archive.Warning ??= ExtractedToo;
            }
        }

        // An archive and the folder it was extracted to, both chosen by hand: nothing checks one against the other at apply.
        var plain = plan.Items.Where(i => i.Included && Removes(i) && (i.KeepPath is null || i.ArchiveId is not null)).ToList();
        if (plain.Count < 2)
        {
            return;
        }

        var byPath = plain.GroupBy(p => (p.RootId, p.SourcePath)).ToDictionary(g => g.Key, g => g.First());
        ActionItem? Remover(int root, string path) =>
            SelfAndParents(path).Select(p => byPath.GetValueOrDefault((root, p))).FirstOrDefault(p => p is not null && Covers(p, root, path));
        var extractions = await (from x in db.ArchiveExtractions.AsNoTracking()
                                 join a in db.Entries.AsNoTracking() on x.ArchiveId equals a.Id
                                 where x.State == ExtractionState.Complete
                                 select new { Archive = new { a.RootId, a.RelPath }, x.RootId, x.FolderRelPath }).ToListAsync(ct);
        foreach (var x in extractions)
        {
            if (Remover(x.Archive.RootId, x.Archive.RelPath) is { } archive && Remover(x.RootId, x.FolderRelPath) is { } folder && archive != folder)
            {
                archive.Warning ??= ArchiveAndCopy;
                folder.Warning ??= ArchiveAndCopy;
            }
        }
    }

    /// <summary>
    /// Flags items that remove a file another item keeps as the copy of a removed duplicate (and that duplicate's item). At apply the
    /// second one to run is skipped, so one copy always stays; the warning shows it in the review.
    /// </summary>
    private static void MarkKeptConflicts(ActionPlan plan)
    {
        var dupes = plan.Items.Where(i => i.Included && Removes(i) && i.KeepPath is not null).ToList();
        var plain = plan.Items.Where(i => i.Included && Removes(i) && i.KeepPath is null).ToList();
        if (dupes.Count == 0 || plain.Count == 0)
        {
            return;
        }

        // By path: the file itself or one of the folders above it.
        var byPath = plain.GroupBy(p => (p.RootId, p.SourcePath)).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var d in dupes)
        {
            var root = d.KeepRootId ?? d.RootId;
            foreach (var path in SelfAndParents(d.KeepPath!))
            {
                if (byPath.TryGetValue((root, path), out var hits))
                {
                    foreach (var p in hits.Where(p => Covers(p, root, d.KeepPath!)))
                    {
                        p.Warning ??= KeptRemoved;
                        d.Warning ??= KeepGone;
                    }
                }
            }
        }
    }

    /// <summary>"a/b/c", "a/b", "a", "" (the root).</summary>
    private static IEnumerable<string> SelfAndParents(string path)
    {
        while (true)
        {
            yield return path;
            if (path.Length == 0)
            {
                yield break;
            }

            var cut = path.LastIndexOf('/');
            path = cut < 0 ? "" : path[..cut];
        }
    }

    private static bool Inside(string path, string dir) => dir.Length == 0 || path.StartsWith(dir + "/", StringComparison.Ordinal);

    private static void Validate(ManualPlanRequest req)
    {
        if (req.Op == ActionOp.Hardlink)
        {
            throw new ArgumentException("Hard links are created by the dedupe planner.");
        }

        if (req.Op == ActionOp.Extract)
        {
            throw new ArgumentException("Files are extracted again from an extracted archive's page (Repair from the archive).");
        }

        if (req.Op == ActionOp.Move && string.IsNullOrWhiteSpace(req.Destination))
        {
            throw new ArgumentException("A move needs a destination.");
        }

        if (req.EntryIds.Count > MaxItems)
        {
            throw new ArgumentException($"Too many items (max {MaxItems}).");
        }
    }

    /// <summary>The items for a selection, not yet in a plan. <paramref name="taken"/> holds paths other items of the plan will create.</summary>
    private async Task<List<ActionItem>> BuildItemsAsync(AnalyzeDbContext db, ManualPlanRequest req, ConflictPolicy conflict, HashSet<(int Root, string Path)> taken, CancellationToken ct)
    {
        var categories = await db.Categories.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Name, ct);
        var entries = new List<Entry>(req.EntryIds.Count);
        foreach (var chunk in req.EntryIds.Distinct().Chunk(5000))
        {
            entries.AddRange(await db.Entries.AsNoTracking().Where(e => chunk.Contains(e.Id)).ToListAsync(ct));
        }

        // Selecting a folder covers everything inside it.
        entries = RemoveNested(entries.Where(e => e.RelPath.Length > 0).ToList());
        var copies = new Dictionary<long, BackupCopy>();
        if (req.Op == ActionOp.Restore)
        {
            entries = await DamagedInsideAsync(db, entries, ct);
            foreach (var b in backups)
            {
                foreach (var (id, copy) in await b.FindAsync(entries.Select(e => e.Id).ToList(), ct))
                {
                    copies.TryAdd(id, copy);
                }
            }
        }

        var items = new List<ActionItem>(entries.Count);
        foreach (var e in entries)
        {
            var item = new ActionItem
            {
                EntryId = e.Id,
                RootId = e.RootId,
                Op = req.Op,
                SourcePath = e.RelPath,
                IsDir = e.IsDir,
                ExpectedSize = e.IsDir ? e.TotalSize : e.Size,
                ExpectedMTime = e.MTime,
            };

            var facts = new TemplateFacts(e.Name, e.RelPath, e.Ext, e.CategoryId is { } c && categories.TryGetValue(c, out var n) ? n : null, e.Kind.ToString(), e.MTime, e.IsDir ? e.TotalSize : e.Size);
            if (req.Op == ActionOp.Restore)
            {
                CheckRestore(item, e, copies.GetValueOrDefault(e.Id));
                if (!string.IsNullOrWhiteSpace(req.Destination) && !e.IsDir)
                {
                    KeepLocal(item, req.Destination, facts, taken);
                }
            }

            if (req.Op == ActionOp.Move)
            {
                var dest = req.Destination!;
                // A plain folder ("Archive/old") means "move into it, keep the name".
                if (!dest.Contains('{'))
                {
                    dest = dest.TrimEnd('/') + "/{name}";
                }

                try
                {
                    item.TargetPath = PathTemplate.Expand(dest, facts);
                }
                catch (ArgumentException ex)
                {
                    item.Included = false;
                    item.Warning = ex.Message;
                }

                if (item.TargetPath is { } t)
                {
                    ResolveTarget(item, t, conflict, taken, req.KeepOverwritten);
                }
            }

            MarkReadOnly(item);
            items.Add(item);
        }

        return items;
    }

    /// <summary>
    /// A restore that keeps the local file: it is moved to the expanded template (e.g. <c>{relDir}/~{name}</c>) instead of the trash.
    /// A path that exists already (on disk or in the plan) gets a " (2)" suffix.
    /// </summary>
    private void KeepLocal(ActionItem item, string template, TemplateFacts facts, HashSet<(int Root, string Path)> taken)
    {
        string keep;
        try
        {
            keep = PathTemplate.Expand(template, facts);
        }
        catch (ArgumentException ex)
        {
            item.Included = false;
            item.Warning = ex.Message;
            return;
        }

        if (keep == item.SourcePath)
        {
            item.Included = false;
            item.Warning = "The kept copy would take the file's own place";
            return;
        }

        var root = roots.Get(item.RootId);
        bool Exists(string rel) => taken.Contains((item.RootId, rel)) || (root is not null && Path.Exists(RootRegistry.Combine(root.Path, rel)));
        if (Exists(keep))
        {
            var n = 2;
            var candidate = PathTemplate.WithSuffix(keep, n);
            while (Exists(candidate) && n < 10_000)
            {
                candidate = PathTemplate.WithSuffix(keep, ++n);
            }

            keep = candidate;
            item.Warning ??= "Kept copy renamed to avoid a name clash";
        }

        item.KeepPath = keep;
        item.KeepRootId = item.RootId;
        taken.Add((item.RootId, keep));
    }

    /// <summary>
    /// A restore replaces files only: a selected folder stands for the damaged files inside it that the backup has. A selection without
    /// any folder stays as it is (each file is checked by <see cref="CheckRestore"/>).
    /// </summary>
    private async Task<List<Entry>> DamagedInsideAsync(AnalyzeDbContext db, List<Entry> entries, CancellationToken ct)
    {
        var dirs = entries.Where(e => e.IsDir).ToList();
        if (dirs.Count == 0)
        {
            return entries;
        }

        var damaged = new HashSet<long>();
        foreach (var b in backups)
        {
            damaged.UnionWith(await b.DamagedAsync(ct));
        }

        var files = entries.Where(e => !e.IsDir).ToList();
        var seen = files.Select(e => e.Id).ToHashSet();
        foreach (var chunk in damaged.Where(id => !seen.Contains(id)).Chunk(5000))
        {
            var inside = await db.Entries.AsNoTracking().Where(e => chunk.Contains(e.Id)).ToListAsync(ct);
            files.AddRange(inside.Where(f => dirs.Any(d => d.RootId == f.RootId && (d.RelPath.Length == 0 || f.RelPath.StartsWith(d.RelPath + "/", StringComparison.Ordinal)))));
        }

        return files;
    }

    /// <summary>Only damaged files with a copy on the backup are restored by default; the others are listed but left out.</summary>
    private static void CheckRestore(ActionItem item, Entry e, BackupCopy? copy)
    {
        item.TargetPath = copy?.Location;
        (item.Included, item.Warning) = (e, copy) switch
        {
            ({ IsSymlink: true }, _) => (false, "A symbolic link: nothing to restore"),
            (_, null) => (false, "Not on the backup"),
            (_, { Identical: true }) => (false, "Same content as the backup's copy"),
            (_, { Corrupt: false }) => (false, "Not damaged — include it to replace it with the backup's copy anyway"),
            _ => (true, null),
        };
    }

    /// <summary>Badges integrations put on files another app is using right now (download clients).</summary>
    public static readonly string[] InUseStates = ["seeding", "downloading"];

    /// <summary>
    /// Leaves out items that are, contain or sit inside something a download client is seeding or downloading:
    /// trashing, moving or deleting them would break the torrent. Hard links keep the content, so they are allowed.
    /// </summary>
    private static async Task MarkInUseAsync(AnalyzeDbContext db, IEnumerable<ActionItem> items, CancellationToken ct)
    {
        var inUse = await (from a in db.Annotations.AsNoTracking()
                           join e in db.Entries.AsNoTracking() on a.EntryId equals e.Id
                           where a.State != null && InUseStates.Contains(a.State)
                           select new { e.RootId, e.RelPath, a.Label, a.State }).ToListAsync(ct);
        if (inUse.Count == 0)
        {
            return;
        }

        static bool Related(string a, string b) =>
            a == b || a.Length == 0 || b.Length == 0 || a.StartsWith(b + "/", StringComparison.Ordinal) || b.StartsWith(a + "/", StringComparison.Ordinal);

        foreach (var item in items.Where(i => i.Included && i.Op != ActionOp.Hardlink))
        {
            var hit = inUse.FirstOrDefault(u => u.RootId == item.RootId && Related(u.RelPath, item.SourcePath));
            if (hit is not null)
            {
                item.Included = false;
                item.Warning = $"In use ({hit.State}): {hit.Label}";
            }
        }
    }

    public async Task<ActionPlan> CreateDedupeAsync(DedupePlanRequest req, CancellationToken ct)
    {
        ValidateDedupe(req.Op);
        await using var db = await dbf.CreateDbContextAsync(ct);
        var name = string.IsNullOrWhiteSpace(req.Name) ? $"Dedupe: keep {req.Keep.ToString().ToLowerInvariant()}, {req.Op.ToString().ToLowerInvariant()} others" : req.Name.Trim();
        return await SaveAsync(db, name, PlanSource.Dedupe, ConflictPolicy.Skip, await BuildDedupeItemsAsync(db, req, ct), ct);
    }

    private static void ValidateDedupe(ActionOp op)
    {
        if (op is not (ActionOp.Trash or ActionOp.Delete or ActionOp.Hardlink))
        {
            throw new ArgumentException("Dedupe can trash, delete or hard-link copies.");
        }
    }

    /// <summary>One item per copy that is not kept, not yet in a plan.</summary>
    private async Task<List<ActionItem>> BuildDedupeItemsAsync(AnalyzeDbContext db, DedupePlanRequest req, CancellationToken ct)
    {
        var all = db.Entries.AsNoTracking();
        // Only hashes shared with another file: with "hash all files" on, every file has one.
        var q = all.Where(e => !e.IsDir && !e.IsSymlink && e.FullHash != null && e.Size >= req.MinSize && e.Size > 0
            && all.Any(o => o.FullHash == e.FullHash && o.Id != e.Id && !o.IsDir));
        if (req.Hashes is { Count: > 0 } hashes)
        {
            q = q.Where(e => hashes.Contains(e.FullHash!));
        }

        var rows = await q.OrderBy(e => e.FullHash).Select(e => new DupRow(e.Id, e.RootId, e.RelPath, e.MTime, e.Size, e.Inode, e.Dev, e.FullHash)).ToListAsync(ct);

        var items = new List<ActionItem>();

        var preferred = req.PreferredFolders ?? [];
        foreach (var group in rows.GroupBy(r => r.FullHash!))
        {
            var members = group.Select(r => new DupMember(r.Id, r.RootId, r.RelPath, r.MTime, r.Inode == 0 ? "i" + r.Id : $"{r.Dev}:{r.Inode}")).ToList();
            if (members.Select(m => m.Identity).Distinct().Count() < 2)
            {
                continue;
            }

            // Scope filters decide which copies may be touched; the kept copy can live anywhere.
            var keep = members.FirstOrDefault(m => req.KeepIds?.Contains(m.EntryId) == true) ?? DedupeSelector.ChooseKeep(members, req.Keep, preferred);
            var keepRow = group.First(r => r.Id == keep.EntryId);
            foreach (var m in members)
            {
                if (m.Identity == keep.Identity)
                {
                    continue;
                }

                if (req.RootId is { } rid && m.RootId != rid)
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(req.PathPrefix) && !(m.RelPath == req.PathPrefix || m.RelPath.StartsWith(req.PathPrefix.TrimEnd('/') + "/", StringComparison.Ordinal)))
                {
                    continue;
                }

                items.Add(DuplicateItem(req.Op, group.First(r => r.Id == m.EntryId), keepRow));
                if (items.Count >= MaxItems)
                {
                    break;
                }
            }
        }

        return items;
    }

    private sealed record DupRow(long Id, int RootId, string RelPath, long MTime, long Size, long Inode, long Dev, string? FullHash);

    private ActionItem DuplicateItem(ActionOp op, DupRow row, DupRow keep)
    {
        var item = new ActionItem
        {
            EntryId = row.Id,
            RootId = row.RootId,
            Op = op,
            SourcePath = row.RelPath,
            KeepPath = keep.RelPath,
            KeepRootId = keep.RootId,
            ExpectedSize = row.Size,
            ExpectedMTime = row.MTime,
            ExpectedHash = row.FullHash,
        };

        if (op == ActionOp.Hardlink && (keep.RootId != row.RootId || keep.Dev != row.Dev))
        {
            item.Included = false;
            item.Warning = "Kept copy is on another filesystem; a hard link is impossible";
        }

        MarkReadOnly(item);
        return item;
    }

    private void MarkReadOnly(ActionItem item)
    {
        if (roots.Get(item.RootId) is not { ReadOnly: false } || (item.TargetRootId is { } t && roots.Get(t) is not { ReadOnly: false }))
        {
            item.Included = false;
            item.Warning = "Root is read-only";
        }
    }

    /// <summary>
    /// Applies the conflict policy against the disk and against other targets in the same plan. With Overwrite and
    /// <paramref name="keepOverwritten"/>, a file at the target is kept at that template's path (expanded on it) as <see cref="ActionItem.KeepPath"/>.
    /// </summary>
    private void ResolveTarget(ActionItem item, string target, ConflictPolicy policy, HashSet<(int Root, string Path)> taken, string? keepOverwritten = null)
    {
        var rootId = item.TargetRootId ?? item.RootId;
        if (target == item.SourcePath && rootId == item.RootId)
        {
            item.Included = false;
            item.Warning = "Already in place";
            return;
        }

        if (item.IsDir && target.StartsWith(item.SourcePath + "/", StringComparison.Ordinal))
        {
            item.Included = false;
            item.Warning = "Cannot move a folder into itself";
            return;
        }

        var root = roots.Get(rootId);
        bool Exists(string rel) => taken.Contains((rootId, rel)) || (root is not null && Path.Exists(RootRegistry.Combine(root.Path, rel)));

        if (Exists(target))
        {
            switch (policy)
            {
                case ConflictPolicy.Skip:
                    item.Included = false;
                    item.Warning = "Destination exists";
                    break;
                case ConflictPolicy.Overwrite:
                    item.Warning = item.ReplaceTarget ? "Replaces the file at the destination, which goes to the trash" : "Will overwrite the existing destination";
                    if (!string.IsNullOrWhiteSpace(keepOverwritten) && !item.IsDir)
                    {
                        KeepOverwrittenAt(item, target, keepOverwritten, taken);
                    }

                    break;
                default:
                    var n = 2;
                    var candidate = PathTemplate.WithSuffix(target, n);
                    while (Exists(candidate) && n < 10_000)
                    {
                        candidate = PathTemplate.WithSuffix(target, ++n);
                    }

                    target = candidate;
                    item.Warning = "Renamed to avoid a name clash";
                    break;
            }
        }

        item.TargetPath = target;
        taken.Add((rootId, target));
    }

    /// <summary>
    /// The file a move overwrites is kept instead: renamed per the template (facts of that file, e.g. <c>{relDir}/~{name}</c>), " (2)" on a
    /// clash. Only a file on disk now can be kept; one another item of the plan puts there is overwritten.
    /// </summary>
    private void KeepOverwrittenAt(ActionItem item, string target, string template, HashSet<(int Root, string Path)> taken)
    {
        var rootId = item.TargetRootId ?? item.RootId;
        var root = roots.Get(rootId);
        var st = root is null ? default : Native.LStat(RootRegistry.Combine(root.Path, target));
        if (!st.Exists || !st.IsRegular)
        {
            item.Warning = st.Exists ? "Will overwrite what is at the destination (not a file: it cannot be kept)" : "Will overwrite a file another item puts there";
            return;
        }

        var name = target[(target.LastIndexOf('/') + 1)..];
        var dot = name.LastIndexOf('.');
        var facts = new TemplateFacts(name, target, dot > 0 ? name[(dot + 1)..].ToLowerInvariant() : null, null, "", st.MTime, st.Size);
        string keep;
        try
        {
            keep = PathTemplate.Expand(template, facts);
        }
        catch (ArgumentException ex)
        {
            (item.Included, item.Warning) = (false, ex.Message);
            return;
        }

        bool Exists(string rel) => taken.Contains((rootId, rel)) || Path.Exists(RootRegistry.Combine(root!.Path, rel));
        if (keep == target || (keep == item.SourcePath && rootId == item.RootId))
        {
            (item.Included, item.Warning) = (false, "The kept file would take the destination's or the source's place");
            return;
        }

        if (Exists(keep))
        {
            var n = 2;
            var candidate = PathTemplate.WithSuffix(keep, n);
            while (Exists(candidate) && n < 10_000)
            {
                candidate = PathTemplate.WithSuffix(keep, ++n);
            }

            keep = candidate;
        }

        (item.KeepPath, item.KeepRootId) = (keep, rootId);
        item.Warning = $"Replaces the file at the destination, which is kept as {keep}";
        taken.Add((rootId, keep));
    }

    internal static List<Entry> RemoveNested(List<Entry> entries)
    {
        var dirs = entries.Where(e => e.IsDir).Select(e => (e.RootId, e.RelPath)).ToHashSet();
        return entries.Where(e =>
        {
            var p = e.RelPath;
            var slash = p.LastIndexOf('/');
            while (slash > 0)
            {
                p = p[..slash];
                if (dirs.Contains((e.RootId, p)))
                {
                    return false;
                }

                slash = p.LastIndexOf('/');
            }

            return true;
        }).ToList();
    }

    private static string DefaultName(ActionOp op, int count) => op switch
    {
        ActionOp.Trash => $"Trash {count} item(s)",
        ActionOp.Delete => $"Delete {count} item(s)",
        ActionOp.Move => $"Move {count} item(s)",
        ActionOp.Restore => $"Restore {count} file(s) from the backup",
        _ => $"{op} {count} item(s)",
    };
}

using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace ANalyze.Scanner;

/// <summary>Reading the files of an archive, and comparing what two archives hold.</summary>
public static class ArchiveContents
{
    /// <summary>One file while an archive is read front to back; <see cref="Open"/> must be used before the next one.</summary>
    public readonly record struct Item(string Path, DateTime? Modified, Func<Stream> Open);

    /// <summary>The extension that decides how the archive is read ("tgz" for .tar.gz).</summary>
    public static string ExtOf(string name)
    {
        var ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        return ext == "gz" && name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ? "tgz" : ext;
    }

    /// <summary>
    /// Every file of the archive once, by its normalized path (<see cref="ArchiveIndexer.Normalize"/>), in the order that needs a single
    /// pass: archives compressed as one stream (tar.gz, 7z, solid rar) would otherwise be decompressed from the start for each file.
    /// </summary>
    public static IEnumerable<Item> Read(string archivePath, string archiveName)
    {
        if (!ArchiveIndexer.IsStreamed(ExtOf(archiveName)))
        {
            using var archive = ArchiveFactory.OpenArchive(archivePath);
            if (!OnePass(archive))
            {
                foreach (var e in archive.Entries)
                {
                    if (!e.IsDirectory && string.IsNullOrEmpty(e.LinkTarget) && ArchiveIndexer.Normalize(e.Key) is { } path)
                    {
                        yield return new Item(path, e.LastModifiedTime, () => e.OpenEntryStream());
                    }
                }

                yield break;
            }

            using var all = archive.ExtractAllEntries();
            foreach (var item in Read(all, archiveName))
            {
                yield return item;
            }

            yield break;
        }

        using var fs = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        using var reader = ReaderFactory.OpenReader(fs, new ReaderOptions { LeaveStreamOpen = true });
        foreach (var item in Read(reader, archiveName))
        {
            yield return item;
        }
    }

    /// <summary>Several files of such an archive are best read in one pass.</summary>
    public static bool OnePass(IArchive archive) => archive.Type == ArchiveType.SevenZip || archive.IsSolid;

    private static IEnumerable<Item> Read(IReader reader, string archiveName)
    {
        while (reader.MoveToNextEntry())
        {
            var e = reader.Entry;
            if (e.IsDirectory || !string.IsNullOrEmpty(e.LinkTarget))
            {
                continue;
            }

            // A compressed single file (x.gz) may not store its name: it is the archive's name without the extension.
            if (ArchiveIndexer.Normalize(string.IsNullOrEmpty(e.Key) ? Path.GetFileNameWithoutExtension(archiveName) : e.Key) is { } path)
            {
                yield return new Item(path, e.LastModifiedTime, () => reader.OpenEntryStream());
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="outer"/> holds the content of every file of <paramref name="inner"/>, at any path: same size and CRC32. A file
    /// without a CRC32 cannot be shown to be there; empty files have no content to lose.
    /// </summary>
    public static bool Holds(IReadOnlyList<StoredMember> outer, IReadOnlyList<StoredMember> inner)
    {
        var have = outer.Where(m => m.Crc is not null).Select(m => (m.Size, m.Crc)).ToHashSet();
        return inner.Any(m => m.Size > 0) && inner.All(m => m.Size == 0 || (m.Crc is not null && have.Contains((m.Size, m.Crc))));
    }
}

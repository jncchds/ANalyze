using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using ANalyze.Infrastructure.Settings;
using ANalyze.Scanner;
using Microsoft.Extensions.DependencyInjection;

namespace ANalyze.Tests;

/// <summary>Shared by the tests of what comparisons can do (archives, folders, the backup).</summary>
internal static class Act
{
    public static byte[] Bytes(int seed, int size = 20_000)
    {
        var b = new byte[size];
        new Random(seed).NextBytes(b);
        return b;
    }

    public static void Write(string path, byte[] content, int? ageDays = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        if (ageDays is { } d)
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-d));
        }
    }

    public static void Zip(string path, params (string Name, byte[] Content)[] files)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in files)
        {
            using var s = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
            s.Write(content);
        }
    }

    public static async Task<long> IdAsync(HttpClient http, string relPath, bool dir = false)
    {
        var r = await http.GetFromJsonAsync<JsonElement>($"/api/v1/search?q={Uri.EscapeDataString(relPath)}&limit=1000{(dir ? "&dirs=true" : "")}");
        return r.GetProperty("items").EnumerateArray().Single(e => e.GetProperty("relPath").GetString() == relPath).GetProperty("id").GetInt64();
    }

    public static async Task<int> PostPlanAsync(HttpClient http, string url, object body)
    {
        var res = await http.PostAsJsonAsync("/api/v1" + url, body, TestApp.Json);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
    }

    public static async Task<Dictionary<string, JsonElement>> ItemsAsync(HttpClient http, int plan) =>
        (await http.GetFromJsonAsync<JsonElement>($"/api/v1/plans/{plan}")).GetProperty("page").GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("sourcePath").GetString()!);

    public static async Task<JsonElement> ApplyAsync(TestApp app, HttpClient http, int plan)
    {
        (await http.PostAsync($"/api/v1/plans/{plan}/apply", null)).EnsureSuccessStatusCode();
        return await app.WaitPlanAsync(http, plan, "done", "failed");
    }

    public static async Task UndoAsync(TestApp app, HttpClient http, int plan)
    {
        (await http.PostAsync($"/api/v1/plans/{plan}/undo", null)).EnsureSuccessStatusCode();
        await app.WaitPlanAsync(http, plan, "undone");
    }

    public static string? Text(this JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    public static async Task WaitAsync(Func<Task<bool>> done)
    {
        for (var i = 0; i < 150; i++)
        {
            if (await done())
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException();
    }
}

public class ArchiveSafetyTests
{
    private static async Task<JsonElement> ExtractionAsync(HttpClient http, string archive) =>
        (await http.GetFromJsonAsync<JsonElement>("/api/v1/archives/extractions?limit=100")).GetProperty("items").EnumerateArray()
        .Single(i => i.GetProperty("archive").GetProperty("relPath").GetString() == archive).GetProperty("extractions")[0];

    [Fact]
    public async Task Extracted_files_go_only_when_the_archive_really_has_them()
    {
        await using var app = new TestApp();
        var lib = app.Library;
        var (x, y, w) = (Act.Bytes(1), Act.Bytes(2), Act.Bytes(3));
        Act.Zip(Path.Combine(lib, "a.zip"), ("x.bin", x), ("y.bin", y), ("w.bin", w));
        Act.Write(Path.Combine(lib, "a", "x.bin"), x);
        Act.Write(Path.Combine(lib, "a", "y.bin"), y);
        var bad = (byte[])w.Clone();
        bad[100] ^= 1;
        Act.Write(Path.Combine(lib, "a", "w.bin"), bad);
        using var http = app.CreateClient();
        await app.ScanAsync(http);
        var ids = new[] { (await ExtractionAsync(http, "a.zip")).GetProperty("id").GetInt64() };

        // Not checked yet: w looks fine by size, but applying compares the CRC32 and leaves it.
        var plan = await Act.PostPlanAsync(http, "/archives/extractions/plan", new { ids, remove = "extracted", op = "trash" });
        var items = await Act.ItemsAsync(http, plan);
        Assert.Equal(["a/w.bin", "a/x.bin", "a/y.bin"], items.Keys.Order(StringComparer.Ordinal));
        Assert.All(items.Values, i => Assert.Equal("a.zip", i.Text("keepPath")));
        await Act.ApplyAsync(app, http, plan);
        Assert.Equal(bad, File.ReadAllBytes(Path.Combine(lib, "a", "w.bin")));
        Assert.False(File.Exists(Path.Combine(lib, "a", "x.bin")));
        Assert.Contains("CRC32", (await Act.ItemsAsync(http, plan))["a/w.bin"].Text("error"));
        await Act.UndoAsync(app, http, plan);
        Assert.Equal(x, File.ReadAllBytes(Path.Combine(lib, "a", "x.bin")));

        // Checked: the damaged one is not even planned, and the archive cannot go while its copy is damaged.
        await app.ScanAsync(http);
        ids = [(await ExtractionAsync(http, "a.zip")).GetProperty("id").GetInt64()];
        (await http.PostAsJsonAsync("/api/v1/archives/extractions/verify", new { ids, archives = true })).EnsureSuccessStatusCode();
        await Act.WaitAsync(async () => (await ExtractionAsync(http, "a.zip")).GetProperty("verifiedBad").GetInt32() == 1);
        var e = await ExtractionAsync(http, "a.zip");
        Assert.True(e.GetProperty("testedAt").GetInt64() > 0);
        Assert.Equal(0, e.GetProperty("badMembers").GetInt32());
        plan = await Act.PostPlanAsync(http, "/archives/extractions/plan", new { ids, remove = "extracted", op = "trash" });
        Assert.Equal(["a/x.bin", "a/y.bin"], (await Act.ItemsAsync(http, plan)).Keys.Order(StringComparer.Ordinal));
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/v1/archives/extractions/plan", new { ids, remove = "archive", op = "trash" })).StatusCode);

        // The archive goes away before the plan runs: its files stay.
        File.Delete(Path.Combine(lib, "a.zip"));
        await Act.ApplyAsync(app, http, plan);
        Assert.Equal(x, File.ReadAllBytes(Path.Combine(lib, "a", "x.bin")));
        Assert.Equal(y, File.ReadAllBytes(Path.Combine(lib, "a", "y.bin")));
    }

    [Fact]
    public async Task A_plan_never_removes_both_the_archive_and_its_extracted_files()
    {
        await using var app = new TestApp();
        var lib = app.Library;
        var (x, y) = (Act.Bytes(1), Act.Bytes(2));
        Act.Zip(Path.Combine(lib, "a.zip"), ("x.bin", x), ("y.bin", y));
        Act.Write(Path.Combine(lib, "a", "x.bin"), x);
        Act.Write(Path.Combine(lib, "a", "y.bin"), y);
        using var http = app.CreateClient();
        await app.ScanAsync(http);
        var ids = new[] { (await ExtractionAsync(http, "a.zip")).GetProperty("id").GetInt64() };
        foreach (var (first, second) in new[] { ("extracted", "archive"), ("archive", "extracted") })
        {
            var plan = await Act.PostPlanAsync(http, "/archives/extractions/plan", new { ids, remove = first, op = "trash" });
            await Act.PostPlanAsync(http, "/archives/extractions/plan", new { ids, remove = second, op = "trash", planId = plan });
            Assert.All((await Act.ItemsAsync(http, plan)).Values, i => Assert.NotNull(i.Text("warning")));
            await Act.ApplyAsync(app, http, plan);
            var archive = File.Exists(Path.Combine(lib, "a.zip"));
            var both = File.Exists(Path.Combine(lib, "a", "x.bin")) && File.Exists(Path.Combine(lib, "a", "y.bin"));
            Assert.True(archive ^ both, $"{first} first: archive {archive}, extracted {both}");
            await Act.UndoAsync(app, http, plan);
            await app.ScanAsync(http);
            ids = [(await ExtractionAsync(http, "a.zip")).GetProperty("id").GetInt64()];
        }

        // Chosen by hand: allowed, but said.
        var manual = await Act.PostPlanAsync(http, "/plans", new { op = "trash", entryIds = new[] { await Act.IdAsync(http, "a.zip"), await Act.IdAsync(http, "a", dir: true) } });
        Assert.All((await Act.ItemsAsync(http, manual)).Values, i => Assert.Contains("both", i.Text("warning")));
    }

    [Fact]
    public async Task Testing_an_archive_finds_damage_inside_it()
    {
        await using var app = new TestApp();
        var lib = app.Library;
        var (x, y) = (Act.Bytes(1), Act.Bytes(2));
        var zip = Path.Combine(lib, "a.zip");
        Act.Zip(zip, ("x.bin", x), ("y.bin", y));
        var raw = File.ReadAllBytes(zip);
        raw[raw.AsSpan().IndexOf(y.AsSpan(0, 64)) + 5000] ^= 0xFF;
        File.WriteAllBytes(zip, raw);
        Act.Write(Path.Combine(lib, "a", "x.bin"), x);
        Act.Write(Path.Combine(lib, "a", "y.bin"), y);
        using var http = app.CreateClient();
        await app.ScanAsync(http);
        (await http.PostAsJsonAsync("/api/v1/archives/test", new { ids = new[] { await Act.IdAsync(http, "a.zip") } })).EnsureSuccessStatusCode();
        await Act.WaitAsync(async () => (await ExtractionAsync(http, "a.zip")).GetProperty("badMembers").GetInt32() == 1);

        // Only the file the archive can still give back may go.
        var ids = new[] { (await ExtractionAsync(http, "a.zip")).GetProperty("id").GetInt64() };
        var plan = await Act.PostPlanAsync(http, "/archives/extractions/plan", new { ids, remove = "extracted", op = "trash" });
        Assert.Equal(["a/x.bin"], (await Act.ItemsAsync(http, plan)).Keys);
    }
}

public class ArchiveCompareTests
{
    [Fact]
    public async Task Archives_are_compared_opened_extracted_and_a_contained_one_removed()
    {
        await using var app = new TestApp();
        var lib = app.Library;
        var (x, y, z) = (Act.Bytes(1), Act.Bytes(2), Act.Bytes(3));
        Act.Zip(Path.Combine(lib, "small.zip"), ("x.bin", x), ("sub/y.bin", y));
        Act.Zip(Path.Combine(lib, "big.zip"), ("top/x.bin", x), ("top/moved/y.bin", y), ("top/z.bin", z), ("top/page.html", "<script>1</script>"u8.ToArray()));
        Act.Zip(Path.Combine(lib, "other.zip"), ("x.bin", x), ("z.bin", Act.Bytes(9)));
        using var http = app.CreateClient();
        await app.ScanAsync(http);
        var (small, big, other) = (await Act.IdAsync(http, "small.zip"), await Act.IdAsync(http, "big.zip"), await Act.IdAsync(http, "other.zip"));

        // The folder around everything in the big one does not count; y is there under another path.
        var c = await http.GetFromJsonAsync<JsonElement>($"/api/v1/archives/compare?a={small}&b={big}");
        var files = c.GetProperty("files").EnumerateArray().ToDictionary(f => f.GetProperty("path").GetString()!);
        Assert.Equal("matched", files["x.bin"].Text("state"));
        Assert.Equal("top/x.bin", files["x.bin"].Text("target"));
        Assert.Equal("missing", files["sub/y.bin"].Text("state"));
        Assert.Equal("top/moved/y.bin", files["sub/y.bin"].Text("elsewhere"));
        Assert.True(c.GetProperty("aInB").GetBoolean());
        Assert.False(c.GetProperty("bInA").GetBoolean());

        var contained = await http.GetFromJsonAsync<JsonElement>("/api/v1/archives/overlaps?contained=true");
        Assert.Equal(40_000, Assert.Single(contained.EnumerateArray()).GetProperty("sharedBytes").GetInt64());
        Assert.Equal(3, (await http.GetFromJsonAsync<JsonElement>("/api/v1/archives/overlaps")).GetArrayLength());

        // One file of an archive, whole and in part; markup is never served as such; only files the archive has.
        Assert.Equal(y, await http.GetByteArrayAsync($"/api/v1/archives/{big}/member?path=top/moved/y.bin"));
        using var range = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/archives/{big}/member?path=top/moved/y.bin");
        range.Headers.Range = new RangeHeaderValue(100, 199);
        var part = await http.SendAsync(range);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(y[100..200], await part.Content.ReadAsByteArrayAsync());
        Assert.Equal("text/plain", (await http.GetAsync($"/api/v1/archives/{big}/member?path=top/page.html")).Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"/api/v1/archives/{big}/member?path=../../etc/passwd")).StatusCode);

        // Extract: a folder named after the archive; what exists is left alone.
        Act.Write(Path.Combine(lib, "small", "x.bin"), Act.Bytes(50));
        var plan = await Act.PostPlanAsync(http, $"/archives/{small}/extract", new { });
        Assert.False((await Act.ItemsAsync(http, plan))["small/x.bin"].GetProperty("included").GetBoolean());
        await Act.ApplyAsync(app, http, plan);
        Assert.Equal(y, File.ReadAllBytes(Path.Combine(lib, "small", "sub", "y.bin")));
        Assert.Equal(Act.Bytes(50), File.ReadAllBytes(Path.Combine(lib, "small", "x.bin")));
        await Act.UndoAsync(app, http, plan);
        Assert.False(Directory.Exists(Path.Combine(lib, "small", "sub")));
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync($"/api/v1/archives/{small}/extract", new { destination = "../out" })).StatusCode);

        // Contained: small may go, other may not; and not when the big one changed meanwhile.
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/v1/archives/contained/plan", new { remove = other, keep = big, op = "trash" })).StatusCode);
        plan = await Act.PostPlanAsync(http, "/archives/contained/plan", new { remove = small, keep = big, op = "trash" });
        await Act.ApplyAsync(app, http, plan);
        Assert.False(File.Exists(Path.Combine(lib, "small.zip")));
        await Act.UndoAsync(app, http, plan);
        await app.ScanAsync(http);
        plan = await Act.PostPlanAsync(http, "/archives/contained/plan", new { remove = await Act.IdAsync(http, "small.zip"), keep = big, op = "trash" });
        File.Delete(Path.Combine(lib, "big.zip"));
        await Act.ApplyAsync(app, http, plan);
        Assert.True(File.Exists(Path.Combine(lib, "small.zip")));
    }

    [Fact]
    public void Containment_needs_a_checksum_for_every_file()
    {
        StoredMember M(string p, long size, long? crc) => new(p, p, size, crc);
        Assert.True(ArchiveContents.Holds([M("a", 5, 1), M("b", 6, 2)], [M("x", 5, 1), M("empty", 0, null)]));
        Assert.False(ArchiveContents.Holds([M("a", 5, null)], [M("a", 5, null)]));
        Assert.False(ArchiveContents.Holds([M("a", 5, 1)], [M("a", 5, 1), M("b", 6, null)]));
        Assert.False(ArchiveContents.Holds([M("a", 5, 1)], []));
    }
}

public class FolderVersionTests
{
    /// <summary>keep/ and copy/ hold other versions of n.bin (newer in copy) and l.bin (larger in keep).</summary>
    private static void Create(string keepRoot, string copyRoot)
    {
        Act.Write(Path.Combine(keepRoot, "keep", "n.bin"), Act.Bytes(1), ageDays: 10);
        Act.Write(Path.Combine(copyRoot, "copy", "n.bin"), Act.Bytes(2), ageDays: 2);
        Act.Write(Path.Combine(keepRoot, "keep", "l.bin"), Act.Bytes(3, 30_000), ageDays: 2);
        Act.Write(Path.Combine(copyRoot, "copy", "l.bin"), Act.Bytes(4, 25_000), ageDays: 10);
        Act.Write(Path.Combine(copyRoot, "copy", "new", "only.bin"), Act.Bytes(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Newer_versions_win_and_undo_brings_every_version_back(bool twoRoots)
    {
        var second = Path.Combine(Path.GetTempPath(), "analyze-test-" + Guid.NewGuid().ToString("N")[..8]);
        await using var app = new TestApp { SecondRoot = twoRoots ? second : null };
        var copyRoot = twoRoots ? second : app.Library;
        try
        {
            using var http = app.CreateClient();
            Create(app.Library, copyRoot);
            await app.ScanAsync(http);
            var (keep, other) = (await Act.IdAsync(http, "keep", dir: true), await Act.IdAsync(http, "copy", dir: true));

            // Nothing is said about versions: they stay.
            Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/v1/duplicates/compare/plan", new { keep, other, op = "trash" })).StatusCode);

            var plan = await Act.PostPlanAsync(http, "/duplicates/compare/plan", new { keep, other, op = "trash", merge = true, differing = "newer" });
            await Act.ApplyAsync(app, http, plan);
            string K(string n) => Path.Combine(app.Library, "keep", n);
            string C(string n) => Path.Combine(copyRoot, "copy", n);
            Assert.Equal(Act.Bytes(2), File.ReadAllBytes(K("n.bin")));
            Assert.Equal(Act.Bytes(3, 30_000), File.ReadAllBytes(K("l.bin")));
            Assert.Equal(Act.Bytes(5), File.ReadAllBytes(K("new/only.bin")));
            Assert.False(File.Exists(C("n.bin")) || File.Exists(C("l.bin")) || File.Exists(C("new/only.bin")));
            Assert.Equal(Act.Bytes(1), File.ReadAllBytes(Path.Combine(app.Library, ".analyze-trash", plan.ToString(), "keep", "n.bin")));
            Assert.InRange((File.GetLastWriteTimeUtc(K("n.bin")) - DateTime.UtcNow.AddDays(-2)).TotalMinutes, -10, 10);

            await Act.UndoAsync(app, http, plan);
            Assert.Equal(Act.Bytes(1), File.ReadAllBytes(K("n.bin")));
            Assert.Equal(Act.Bytes(2), File.ReadAllBytes(C("n.bin")));
            Assert.Equal(Act.Bytes(4, 25_000), File.ReadAllBytes(C("l.bin")));
            Assert.Equal(Act.Bytes(5), File.ReadAllBytes(C("new/only.bin")));
            Assert.False(File.Exists(K("new/only.bin")));
        }
        finally
        {
            if (Directory.Exists(second))
            {
                Directory.Delete(second, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Both_versions_a_chosen_one_and_hashing_on_demand()
    {
        await using var app = new TestApp();
        Create(app.Library, app.Library);
        // Two files of one size that no scan hashes: too small for the duplicate search.
        Act.Write(Path.Combine(app.Library, "keep", "tiny.txt"), "same text"u8.ToArray());
        Act.Write(Path.Combine(app.Library, "copy", "tiny.txt"), "same text"u8.ToArray());
        using var http = app.CreateClient();
        await app.ScanAsync(http);
        var (keep, other) = (await Act.IdAsync(http, "keep", dir: true), await Act.IdAsync(http, "copy", dir: true));
        var both = await Act.ItemsAsync(http, await Act.PostPlanAsync(http, "/duplicates/compare/plan", new { keep, other, op = "trash", differing = "both", paths = new[] { "n.bin" } }));
        Assert.Equal("keep/n (2).bin", Assert.Single(both).Value.Text("targetPath"));
        // A hard link would replace another version's content: it goes to the trash instead.
        var mine = Assert.Single(await Act.ItemsAsync(http, await Act.PostPlanAsync(http, "/duplicates/compare/plan", new { keep, other, op = "hardlink", differing = "keep", paths = new[] { "n.bin" } }))).Value;
        Assert.Equal("trash", mine.Text("op"));

        async Task<string?> Tiny() => (await http.GetFromJsonAsync<JsonElement>($"/api/v1/duplicates/compare?a={keep}&b={other}")).GetProperty("files").EnumerateArray()
            .Single(f => f.GetProperty("path").GetString() == "tiny.txt").Text("crc");
        Assert.Equal("unchecked", await Tiny());
        Assert.Equal(1, (await (await http.PostAsJsonAsync("/api/v1/duplicates/compare/hash", new { a = keep, b = other })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("queued").GetInt32() / 2);
        await Act.WaitAsync(async () => await Tiny() == "match");
    }

    [Fact]
    public async Task The_copy_to_keep_can_be_picked()
    {
        await using var app = new TestApp();
        using var http = app.CreateClient();
        await app.ScanAsync(http);
        var pick = await Act.IdAsync(http, "Photos/2021/IMG_0001 (1).jpg");
        var hash = (await http.GetFromJsonAsync<JsonElement>("/api/v1/duplicates")).GetProperty("groups").EnumerateArray()
            .Single(g => g.GetProperty("members").EnumerateArray().Any(m => m.GetProperty("id").GetInt64() == pick)).Text("hash");
        var plan = await Act.PostPlanAsync(http, "/plans/dedupe", new { keep = "oldest", op = "trash", hashes = new[] { hash }, keepIds = new[] { pick } });
        var items = await Act.ItemsAsync(http, plan);
        Assert.Equal(["Backup/Photos/IMG_0001.jpg", "Photos/2021/IMG_0001.jpg"], items.Keys.Order(StringComparer.Ordinal));
        Assert.All(items.Values, i => Assert.Equal("Photos/2021/IMG_0001 (1).jpg", i.Text("keepPath")));
    }
}

public class BackupTransferTests
{
    private static HttpRequestMessage Put(string path, byte[] content, string? hash = null) =>
        new(HttpMethod.Put, $"/api/v1/backup/content?rootId=1&path={Uri.EscapeDataString(path)}&hash={hash ?? Convert.ToHexStringLower(System.IO.Hashing.XxHash128.Hash(content))}&mtime=1600000000")
        {
            Content = new ByteArrayContent(content),
        };

    private static async Task AllowAsync(TestApp app)
    {
        var settings = app.Services.GetRequiredService<SettingsStore>();
        await settings.SaveAsync(settings.Current with { AcceptBackupUploads = true });
    }

    [Fact]
    public async Task Files_are_received_only_when_allowed_and_never_over_or_outside_anything()
    {
        await using var app = new TestApp();
        var outside = Path.Combine(Path.GetDirectoryName(app.Library)!, "outside");
        Directory.CreateDirectory(outside);
        if (OperatingSystem.IsLinux())
        {
            Directory.CreateSymbolicLink(Path.Combine(app.Library, "leads-out"), outside);
        }

        using var http = app.CreateClient();
        await app.ScanAsync(http);
        var content = Act.Bytes(1);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(Put("in/new.bin", content))).StatusCode);
        await AllowAsync(app);
        Assert.Equal(HttpStatusCode.Created, (await http.SendAsync(Put("in/new.bin", content))).StatusCode);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(app.Library, "in", "new.bin")));
        Assert.Equal(HttpStatusCode.Conflict, (await http.SendAsync(Put("in/new.bin", Act.Bytes(2)))).StatusCode);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(app.Library, "in", "new.bin")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await http.SendAsync(Put("in/other.bin", content, hash: "00"))).StatusCode);
        foreach (var path in new[] { "../outside/x", ".analyze-trash/1/x", "a//b", "/abs", "leads-out/x", "leads-out/deep/x" })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(Put(path, content))).StatusCode);
        }

        Assert.Empty(Directory.GetFileSystemEntries(outside));
        // Nothing half-received is left behind.
        Assert.Equal(["new.bin"], Directory.GetFiles(Path.Combine(app.Library, "in")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Missing_files_are_sent_to_the_backup_and_deleted_ones_brought_back()
    {
        await using var parent = new TestApp();
        await using var child = new TestApp
        {
            ExtraServices = s => s.AddHttpClient(ANalyze.Integrations.IntegrationHttp.Name).ConfigurePrimaryHttpMessageHandler(() => parent.Server.CreateHandler()),
        };
        Act.Write(Path.Combine(parent.Library, "docs", "deleted.bin"), Act.Bytes(7));
        Act.Write(Path.Combine(child.Library, "Photos", "2021", "fresh.bin"), Act.Bytes(8));
        using var ph = parent.CreateClient();
        using var ch = child.CreateClient();
        foreach (var app in new[] { parent, child })
        {
            var settings = app.Services.GetRequiredService<SettingsStore>();
            await settings.SaveAsync(settings.Current with { HashAllFiles = true });
        }

        await parent.ScanAsync(ph);
        await child.ScanAsync(ch);
        const string Api = "/api/v1/integrations/parent";
        (await ch.PutAsJsonAsync(Api, new
        {
            enabled = true, syncAfterScan = false,
            values = new { url = "http://parent", mappings = new[] { new { from = parent.Library, to = child.Library } } },
        })).EnsureSuccessStatusCode();
        (await ch.PostAsync(Api + "/sync", null)).EnsureSuccessStatusCode();
        await Act.WaitAsync(async () => (await ch.GetFromJsonAsync<JsonElement>(Api + "/extras")).GetProperty("total").GetInt32() == 1);

        // Restored where it would be here; undo removes it again.
        var extra = (await ch.GetFromJsonAsync<JsonElement>(Api + "/extras")).GetProperty("items")[0];
        Assert.Equal("docs/deleted.bin", extra.Text("relPath"));
        var plan = await Act.PostPlanAsync(ch, "/plans/restore-missing", new { ids = new[] { extra.GetProperty("id").GetInt64() } });
        await Act.ApplyAsync(child, ch, plan);
        var back = Path.Combine(child.Library, "docs", "deleted.bin");
        Assert.True(File.Exists(back), (await Act.ItemsAsync(ch, plan))["docs/deleted.bin"].ToString());
        Assert.Equal(Act.Bytes(7), File.ReadAllBytes(back));
        await Act.UndoAsync(child, ch, plan);
        Assert.False(File.Exists(back));

        // Sending needs the parent's consent.
        var missing = await Act.IdAsync(ch, "Photos/2021/fresh.bin");
        Assert.Equal(HttpStatusCode.Conflict, (await ch.PostAsJsonAsync(Api + "/send", new { entryIds = new[] { missing } })).StatusCode);
        await AllowAsync(parent);
        var sent = await ch.PostAsJsonAsync(Api + "/send", new { entryIds = new[] { missing } });
        Assert.True(sent.IsSuccessStatusCode, await sent.Content.ReadAsStringAsync());
        var there = Path.Combine(parent.Library, "Photos", "2021", "fresh.bin");
        await Act.WaitAsync(async () => (await ch.GetFromJsonAsync<JsonElement>(Api + "/files?q=fresh.bin")).GetProperty("items")[0].GetProperty("verified").GetBoolean());
        Assert.Equal(Act.Bytes(8), File.ReadAllBytes(there));
        Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(child.Library, "Photos", "2021", "fresh.bin")).Ticks / TimeSpan.TicksPerSecond, File.GetLastWriteTimeUtc(there).Ticks / TimeSpan.TicksPerSecond);
        // The parent scanned it on its own.
        await Act.WaitAsync(async () => (await ph.GetFromJsonAsync<JsonElement>("/api/v1/search?q=fresh.bin")).GetProperty("items").GetArrayLength() == 1);
    }
}

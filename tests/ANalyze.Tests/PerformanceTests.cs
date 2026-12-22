using System.Net.Http.Json;
using System.Text.Json;
using ANalyze.Domain;
using ANalyze.Infrastructure.Data;
using ANalyze.Scanner;
using ANalyze.Web.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ANalyze.Tests;

/// <summary>Work that is skipped or answered another way must still give the same result.</summary>
public class PerformanceTests
{
    private static long Run(TestApp app, string sql)
    {
        using var c = app.Services.GetRequiredService<DbSetup>().Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar() is { } v and not DBNull ? Convert.ToInt64(v) : 0;
    }

    private static async Task<(int? Category, CategorySource Source)> CategoryOf(TestApp app, string relPath)
    {
        await using var db = await app.Services.GetRequiredService<IDbContextFactory<AnalyzeDbContext>>().CreateDbContextAsync();
        var e = await db.Entries.AsNoTracking().SingleAsync(x => x.RelPath == relPath);
        return (e.CategoryId, e.CategorySource);
    }

    [Fact]
    public async Task A_scan_without_changes_stores_no_hash_again()
    {
        await using var app = new TestApp { UseSqlite = true };
        using var http = app.CreateClient();
        await app.ScanAsync(http);
        Run(app, "CREATE TABLE HashWrites (Id INTEGER); ");
        Run(app, "CREATE TRIGGER HashWritten AFTER UPDATE OF FullHash ON Entries BEGIN INSERT INTO HashWrites VALUES (new.Id); END");
        await app.ScanAsync(http);
        Assert.Equal(0, Run(app, "SELECT COUNT(*) FROM HashWrites"));

        // A new copy of a file hashed long ago is found, and only it is stored.
        File.Copy(Path.Combine(app.Library, "Movies/Heat (1995)/Heat.mkv"), Path.Combine(app.Library, "Heat copy.mkv"));
        await app.ScanAsync(http);
        var dups = await http.GetFromJsonAsync<JsonElement>("/api/v1/duplicates");
        Assert.Equal(2, dups.GetProperty("total").GetInt64());
        Assert.InRange(Run(app, "SELECT COUNT(DISTINCT Id) FROM HashWrites"), 1, 2);
    }

    [Fact]
    public async Task Only_changed_files_are_categorized_until_the_rules_change()
    {
        await using var app = new TestApp();
        using var http = app.CreateClient();
        await app.ScanAsync(http);
        const string movie = "Movies/Heat (1995)/Heat.mkv";
        var before = await CategoryOf(app, movie);
        Assert.NotNull(before.Category);

        // Tampered with behind the app's back: a scan that does not look at the file leaves it so.
        Run(app, $"UPDATE Entries SET CategoryId = NULL, CategorySource = 0 WHERE RelPath = '{movie}'");
        File.WriteAllText(Path.Combine(app.Library, "Movies/new.mkv"), "a new film");
        await app.ScanAsync(http);
        Assert.Equal(before, await CategoryOf(app, "Movies/new.mkv"));
        Assert.Null((await CategoryOf(app, movie)).Category);

        // Any change of the rules: every file is looked at again.
        (await http.PostAsJsonAsync("/api/v1/rules", new
        {
            name = "Tag heat", enabled = true, tags = new[] { "heat" }, stopProcessing = false,
            condition = new { match = "all", clauses = new[] { new { field = "name", op = "contains", value = "heat", negate = false } } },
        })).EnsureSuccessStatusCode();
        await app.ScanAsync(http);
        Assert.Equal(before, await CategoryOf(app, movie));
    }

    [Fact]
    public async Task Interrupted_categorizing_and_files_growing_old_are_not_missed()
    {
        await using var app = new TestApp();
        using var http = app.CreateClient();
        await app.ScanAsync(http);
        const string movie = "Movies/Heat (1995)/Heat.mkv";
        var before = await CategoryOf(app, movie);

        // A walk that changed something but was never followed by its processing leaves a dirty mark: all files again.
        Run(app, $"UPDATE Entries SET CategoryId = NULL, CategorySource = 0 WHERE RelPath = '{movie}'");
        Run(app, "UPDATE Settings SET Value = 'dirty:x' WHERE Key LIKE 'categorized:%'");
        await app.ScanAsync(http);
        Assert.Equal(before, await CategoryOf(app, movie));

        // "Not modified for 5+ years" (built-in rule) applies to an unchanged file once it is that old.
        var file = Path.Combine(app.Library, "mystery.qqq");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        File.SetLastWriteTimeUtc(file, DateTimeOffset.FromUnixTimeSeconds(now - (1826L * 86400) - 3600).UtcDateTime);
        await app.ScanAsync(http);
        Assert.Equal(1, Run(app, "SELECT COUNT(*) FROM Entries WHERE Name = 'mystery.qqq' AND Tags LIKE '%|stale|%'"));
        Run(app, "UPDATE Entries SET Tags = NULL WHERE Name = 'mystery.qqq'");
        // As if the last pass had been yesterday, before the file got that old.
        await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AnalyzeDbContext>>().CreateDbContextAsync())
        {
            var mark = await db.Settings.SingleAsync(s => s.Key.StartsWith("categorized:"));
            mark.Value = mark.Value.Split('|')[0] + "|" + (now - 86400);
            await db.SaveChangesAsync();
        }

        await app.ScanAsync(http);
        Assert.Equal(1, Run(app, "SELECT COUNT(*) FROM Entries WHERE Name = 'mystery.qqq' AND Tags LIKE '%|stale|%'"));
    }

    [Fact]
    public void Touched_files_of_two_walks_join_only_when_nothing_came_between()
    {
        var a = new TouchedFiles("rules|1", "dirty:a", [1]);
        Assert.Equal("rules|1", TouchedFiles.Merge(a, new TouchedFiles("dirty:a", "dirty:b", [2])).From);
        Assert.Null(TouchedFiles.Merge(a, new TouchedFiles(null, "dirty:b", [2])).From);
        Assert.Null(TouchedFiles.Merge(a, new TouchedFiles("dirty:a", "dirty:b", null)).Ids);
        Assert.Null(CategoryMarks.Baseline("dirty:z", a));
        Assert.Equal(1, CategoryMarks.Baseline("dirty:a", a)!.At);
    }

    [Fact]
    public async Task Every_insight_counts_what_its_search_lists()
    {
        await using var app = new TestApp();
        Directory.CreateDirectory(Path.Combine(app.Library, "proj/node_modules/x/node_modules"));
        File.WriteAllText(Path.Combine(app.Library, "setup.exe"), "MZ");
        File.WriteAllText(Path.Combine(app.Library, "disk.iso"), "iso");
        var old = Path.Combine(app.Library, "old.dat");
        File.WriteAllBytes(old, new byte[2 << 20]);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddYears(-7));
        using (var sparse = File.Create(Path.Combine(app.Library, "sparse.img")))
        {
            sparse.SetLength(5L << 30);
        }

        using var http = app.CreateClient();
        // The 5 GB file is only there for its size: do not hash it.
        (await http.PostAsJsonAsync("/api/v1/scan", new { skipHashing = true })).EnsureSuccessStatusCode();
        await Task.Delay(500);
        await TestApp.WaitIdleAsync(http);

        Run(app, "UPDATE Entries SET CorruptAt = 1 WHERE Name = 'mystery.qqq'");
        foreach (var root in new[] { "", "?rootId=1" })
        {
            var insights = await http.GetFromJsonAsync<JsonElement>("/api/v1/insights" + root);
            var keys = insights.EnumerateArray().Select(i => i.GetProperty("key").GetString()!).ToList();
            Assert.Superset(new HashSet<string> { "node_modules", "devjunk", "corrupt", "copynames", "stale", "diskimages", "installers", "emptyfiles", "emptydirs", "uncategorized" }, keys.ToHashSet());
            foreach (var i in insights.EnumerateArray())
            {
                var filter = i.GetProperty("filter").Deserialize<SearchFilter>(TestApp.Json);
                var found = await (await http.PostAsJsonAsync("/api/v1/search", filter, TestApp.Json)).Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal((i.GetProperty("key").GetString(), found.GetProperty("total").GetInt64(), found.GetProperty("totalSize").GetInt64()),
                    (i.GetProperty("key").GetString(), i.GetProperty("count").GetInt64(), i.GetProperty("bytes").GetInt64()));
            }
        }
    }

    [Fact]
    public async Task Search_pages_are_the_same_however_the_table_is_read()
    {
        await using var app = new TestApp();
        for (var i = 0; i < 120; i++)
        {
            File.WriteAllBytes(Path.Combine(app.Library, $"n{i:000}.txt"), new byte[i + 20]);
        }

        using var http = app.CreateClient();
        await app.ScanAsync(http);
        foreach (var query in new[] { "sort=size", "sort=size&asc=true", "sort=mtime", "q=n0&sort=size", "kind=text", "duplicates=true", "sort=name", "ext=txt" })
        {
            async Task<List<string?>> Names(string extra)
            {
                var r = await http.GetFromJsonAsync<JsonElement>($"/api/v1/search?{query}{extra}");
                return [.. r.GetProperty("items").EnumerateArray().Select(e => e.GetProperty(query.Contains("mtime") ? "mTime" : "size").ToString())];
            }

            // Everything in one page is sorted from a scan; two rows of many come from the index where there is one.
            var all = await Names("&limit=1000");
            Assert.Equal(all.Take(2), await Names("&limit=2"));
            Assert.Equal(all.Skip(2).Take(2), await Names($"&limit=2&offset=2&knownTotal={all.Count}"));
        }

        var next = await http.GetFromJsonAsync<JsonElement>("/api/v1/search?limit=2&offset=2&knownTotal=120");
        Assert.Equal(120, next.GetProperty("total").GetInt64());
        Assert.False(next.TryGetProperty("totalSize", out _));
    }

    [Fact]
    public async Task Overview_and_insights_survive_a_restart()
    {
        await using var app = new TestApp { UseSqlite = true };
        using var http = app.CreateClient();
        await app.ScanAsync(http);
        var text = await http.GetStringAsync("/api/v1/overview");
        var file = Assert.Single(Directory.GetFiles(Path.Combine(app.Data, "cache"), "overview*"));
        Assert.Contains("\"totals\"", File.ReadAllText(file));
        var summary = await http.GetFromJsonAsync<JsonElement>("/api/v1/summary");
        for (var i = 0; i < 50 && !summary.TryGetProperty("reclaimable", out _); i++)
        {
            await Task.Delay(100);
            summary = await http.GetFromJsonAsync<JsonElement>("/api/v1/summary");
        }

        Assert.Equal(600_000, summary.GetProperty("reclaimable").GetProperty("duplicates").GetProperty("bytes").GetInt64());

        // A new instance starts with the stored value at once and brings it up to date afterwards.
        var fresh = ActivatorUtilities.CreateInstance<Web.Infrastructure.Caches>(app.Services);
        var gate = new TaskCompletionSource<object>();
        var stored = await fresh.JsonAsync("overview:", () => gate.Task).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(text).RootElement, stored!.Value));
        gate.SetResult(new { });
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ANalyze.Infrastructure.Data;
using ANalyze.Web.Api;
using ANalyze.Web.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace ANalyze.Tests;

/// <summary>Search and duplicate results answered from memory are the ones the database would give.</summary>
public class SearchTests
{
    private static async Task<List<long>> Ids(HttpClient http, string query) =>
        [.. (await http.GetFromJsonAsync<JsonElement>("/api/v1/search?" + query)).GetProperty("items").EnumerateArray().Select(e => e.GetProperty("id").GetInt64())];

    [Fact]
    public async Task Pages_and_orders_of_a_filter_come_from_one_result()
    {
        await using var app = new TestApp();
        for (var i = 0; i < 60; i++)
        {
            var f = Path.Combine(app.Library, $"page {(i * 7) % 60:00}.dat");
            File.WriteAllBytes(f, new byte[100 + i]);
            File.SetLastWriteTimeUtc(f, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays((i * 11) % 60));
        }

        using var http = app.CreateClient();
        await app.ScanAsync(http);
        foreach (var (sort, field) in new[] { ("size", "size"), ("mtime", "mTime"), ("name", "name"), ("path", "relPath") })
        {
            foreach (var asc in new[] { true, false })
            {
                var r = await http.GetFromJsonAsync<JsonElement>($"/api/v1/search?q=page&sort={sort}&asc={asc}&limit=100");
                Assert.Equal(60, r.GetProperty("total").GetInt64());
                Assert.Equal(Enumerable.Range(100, 60).Sum(), r.GetProperty("totalSize").GetInt64());
                var rows = r.GetProperty("items").EnumerateArray().ToList();
                var values = rows.Select(e => e.GetProperty(field)).Select(v => v.ValueKind == JsonValueKind.Number ? v.GetInt64().ToString("d12") : v.GetString()!).ToList();
                Assert.Equal(asc ? values.Order(StringComparer.Ordinal) : values.OrderDescending(StringComparer.Ordinal), values);

                var paged = new List<long>();
                for (var offset = 0; offset < 60; offset += 25)
                {
                    paged.AddRange(await Ids(http, $"q=page&sort={sort}&asc={asc}&limit=25&offset={offset}&knownTotal=60"));
                }

                Assert.Equal(rows.Select(e => e.GetProperty("id").GetInt64()), paged);
            }
        }
    }

    [Fact]
    public async Task A_change_of_the_index_is_seen_by_the_next_search()
    {
        await using var app = new TestApp();
        using var http = app.CreateClient();
        await app.ScanAsync(http);
        var found = await Ids(http, "q=heat");
        Assert.NotEmpty(found);
        Assert.Empty(await Ids(http, "q=heat&uncategorized=true"));
        var cats = await http.GetFromJsonAsync<JsonElement>("/api/v1/categories");
        var other = cats.EnumerateArray().Last().GetProperty("id").GetInt32();
        Assert.DoesNotContain(found[0], await Ids(http, $"categoryId={other}"));
        (await http.PutAsJsonAsync($"/api/v1/entries/{found[0]}/category", new { categoryId = other })).EnsureSuccessStatusCode();
        Assert.Contains(found[0], await Ids(http, $"categoryId={other}"));

        File.WriteAllText(Path.Combine(app.Library, "heat notes.txt"), "new");
        await app.ScanAsync(http);
        Assert.Equal(found.Count + 1, (await Ids(http, "q=heat")).Count);
    }

    [Fact]
    public async Task Recent_results_are_dropped_on_changes_and_when_there_are_too_many()
    {
        var recent = new RecentResults();
        var reads = 0;
        Task<object> Get(object key, long bytes = 100, Action? during = null) => recent.GetAsync(key, () =>
        {
            reads++;
            during?.Invoke();
            return Task.FromResult((new object(), bytes));
        });

        Assert.Same(await Get(new SearchFilter { Q = "a" }), await Get(new SearchFilter { Q = "a" }));
        Assert.Equal(1, reads);
        recent.Clear();
        await Get(new SearchFilter { Q = "a" });
        Assert.Equal(2, reads);

        // Changed while it was read: not kept.
        await Get("b", during: recent.Clear);
        await Get("b");
        Assert.Equal(4, reads);

        // The one used longest ago goes first.
        reads = 0;
        await Get("1", 15 << 20);
        await Get("2", 15 << 20);
        await Get("1", 15 << 20);
        await Get("3", 15 << 20);
        await Get("1", 15 << 20);
        Assert.Equal(3, reads);
        await Get("2", 15 << 20);
        Assert.Equal(4, reads);
    }

    [Fact]
    public async Task An_abandoned_query_stops_reading()
    {
        await using var app = new TestApp { UseSqlite = true };
        using var c = app.Services.GetRequiredService<DbSetup>().Open();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        using var stop = c.InterruptOn(cts.Token);
        using var cmd = c.CreateCommand();
        // Endless, and without a row at which the reader could notice anything.
        cmd.CommandText = "WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n) SELECT i FROM n WHERE i < 0";
        var run = Task.Run(() => cmd.ExecuteScalar());
        Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20))));
        Assert.Equal(9, Assert.IsType<Microsoft.Data.Sqlite.SqliteException>(run.Exception!.InnerException).SqliteErrorCode);
    }

    [Fact]
    public async Task Large_duplicate_groups_are_cut_and_folders_paired()
    {
        await using var app = new TestApp();
        for (var d = 0; d < 3; d++)
        {
            var dir = Directory.CreateDirectory(Path.Combine(app.Library, "same" + d)).FullName;
            for (var i = 0; i < 12; i++)
            {
                File.WriteAllBytes(Path.Combine(dir, $"{i}.txt"), new byte[20_000]);
            }
        }

        using var http = app.CreateClient();
        await app.ScanAsync(http);
        foreach (var q in new[] { "", "&q=1.txt" })
        {
            var r = await http.GetFromJsonAsync<JsonElement>("/api/v1/duplicates?sort=copies&members=4" + q);
            var g = r.GetProperty("groups")[0];
            Assert.Equal(36, g.GetProperty("copies").GetInt32());
            Assert.Equal(4, g.GetProperty("members").GetArrayLength());
            Assert.True(g.GetProperty("more").GetBoolean());
            Assert.Equal(35 * 20_000, g.GetProperty("wasted").GetInt64());
            var all = await http.GetFromJsonAsync<JsonElement>($"/api/v1/duplicates/{g.GetProperty("hash").GetString()}/members");
            Assert.Equal(36, all.GetArrayLength());
        }

        var pairs = await http.GetFromJsonAsync<JsonElement>("/api/v1/duplicates/folders");
        var same = pairs.EnumerateArray().Where(p => p.GetProperty("a").GetProperty("relPath").GetString()!.StartsWith("same", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, same.Count);
        Assert.All(same, p => Assert.Equal((144L, 144L * 20_000), (p.GetProperty("sharedFiles").GetInt64(), p.GetProperty("sharedBytes").GetInt64())));
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/v1/duplicates?q=none")).StatusCode);
    }

    private readonly record struct Pair(UInt128 A, int B);

    [Fact]
    public async Task Duplicate_groups_survive_a_restart_and_a_waiting_refresh_is_hurried()
    {
        await using var app = new TestApp();
        _ = app.CreateClient();
        Caches New() => ActivatorUtilities.CreateInstance<Caches>(app.Services);
        var before = New();
        Pair[] items = [new(UInt128.MaxValue, 2), new(3, 4)];
        await before.ArrayAsync("pairs", () => items);

        // Stored values are there at once, while the new ones are being made.
        var after = New();
        after.FreshWait = TimeSpan.FromMilliseconds(50);
        using var gate = new ManualResetEventSlim();
        Pair[] Slow()
        {
            gate.Wait();
            return [new(1, 1)];
        }

        Assert.Equal(items, await after.ArrayAsync("pairs", Slow, fresh: true));
        Assert.True(after.IsRefreshing("pairs"));
        gate.Set();
        after.FreshWait = TimeSpan.FromSeconds(20);
        Assert.Equal([new Pair(1, 1)], await after.ArrayAsync("pairs", Slow, fresh: true));

        // During a job the next refresh waits its turn (a minute); once the job is over a request does not wait for that.
        after.JobChanged("scan", true);
        after.Invalidate();
        Assert.Equal([new Pair(1, 1)], await after.ArrayAsync<Pair>("pairs", () => [new Pair(2, 2)], fresh: true));
        after.JobChanged("scan", false);
        Assert.Equal([new Pair(2, 2)], await after.ArrayAsync<Pair>("pairs", () => [new Pair(3, 3)], fresh: true));

        // Another type or a damaged file is not read.
        Assert.Equal(5L, Assert.Single(await New().ArrayAsync<long>("pairs", () => [5L])));
    }
}

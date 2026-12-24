using System.Net.Http.Json;
using System.Text.Json;
using ANalyze.Infrastructure.Data;
using ANalyze.Scanner;
using ANalyze.Web.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace ANalyze.Tests;

public class WastedSpaceTests
{
    [Fact]
    public async Task Wasted_space_of_a_root_counts_only_what_can_be_freed_there()
    {
        var second = Path.Combine(Path.GetTempPath(), "analyze-second-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(second, "in"));
        try
        {
            await using var app = new TestApp { SecondRoot = second };
            // The sample photo has 3 copies in the first root; one more here. "pair" has both copies here, one with a second name.
            File.Copy(Path.Combine(app.Library, "Photos/2021/IMG_0001.jpg"), Path.Combine(second, "copy.jpg"));
            var pair = new byte[50_000];
            pair[0] = 1;
            File.WriteAllBytes(Path.Combine(second, "in/p1.bin"), pair);
            File.WriteAllBytes(Path.Combine(second, "p2.bin"), pair);
            if (OperatingSystem.IsLinux())
            {
                Infrastructure.Native.CreateHardLink(Path.Combine(second, "p2.bin"), Path.Combine(second, "p2-link.bin"));
            }

            // More copies than are read per group: counted by the database.
            for (var i = 0; i < 30; i++)
            {
                File.WriteAllBytes(Path.Combine(i < 25 ? app.Library : second, $"many{i}.bin"), new byte[4_000]);
            }

            using var http = app.CreateClient();
            await app.ScanAsync(http);
            var roots = await http.GetFromJsonAsync<JsonElement>("/api/v1/roots");
            int Id(string path) => roots.EnumerateArray().Single(r => r.GetProperty("path").GetString() == path).GetProperty("id").GetInt32();
            var (first, other) = (Id(app.Library), Id(second));
            Assert.Equal(roots[0].GetProperty("disk").GetString(), roots[1].GetProperty("disk").GetString());

            async Task Check(string query, long photo, long both, long many)
            {
                var d = await http.GetFromJsonAsync<JsonElement>("/api/v1/duplicates?members=4" + query);
                var bySize = d.GetProperty("groups").EnumerateArray().ToDictionary(g => g.GetProperty("size").GetInt64(), g => g.GetProperty("wasted").GetInt64());
                Assert.Equal((photo, both, many), (bySize.GetValueOrDefault(300_000), bySize.GetValueOrDefault(50_000), bySize.GetValueOrDefault(4_000)));
                Assert.Equal(photo + both + many, d.GetProperty("wasted").GetInt64());
            }

            await Check("", 3 * 300_000, 50_000, 29 * 4_000);
            // Another copy stays in the other root, so all three can go.
            await Check($"&rootId={first}", 3 * 300_000, 0, 25 * 4_000);
            await Check($"&rootId={other}", 300_000, 50_000, 5 * 4_000);
            await Check($"&rootId={other}&path=in", 0, 50_000, 0);
            await Check($"&rootId={other}&q=copy", 300_000, 0, 0);

            // What the plan for a root really removes adds up to the same.
            var plan = await http.PostAsJsonAsync("/api/v1/plans/dedupe", new { keep = "preferredFolder", op = "trash", rootId = other, preferredFolders = new[] { "Photos" }, minSize = 100_000 }, TestApp.Json);
            var id = (await plan.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
            var summary = (await http.GetFromJsonAsync<JsonElement>($"/api/v1/plans/{id}")).GetProperty("summary");
            Assert.Equal((1, 300_000L), (summary.GetProperty("included").GetInt32(), summary.GetProperty("bytes").GetInt64()));
        }
        finally
        {
            Directory.Delete(second, recursive: true);
        }
    }
}

public class SizeHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void History_is_thinned_to_days_and_then_weeks()
    {
        // Every 6 hours for 200 days.
        var scans = Enumerable.Range(1, 800).Select(i => ((long)i, Now.AddHours(-6 * (800 - i)))).ToList();
        var drop = SizeHistory.Superfluous(scans, Now).ToHashSet();
        var kept = scans.Where(s => !drop.Contains(s.Item1)).ToList();
        Assert.Equal(29, kept.Count(s => Now - s.Item2 <= TimeSpan.FromDays(7)));
        Assert.InRange(kept.Count(s => Now - s.Item2 > TimeSpan.FromDays(7) && Now - s.Item2 <= TimeSpan.FromDays(90)), 83, 84);
        Assert.InRange(kept.Count(s => Now - s.Item2 > TimeSpan.FromDays(90)), 15, 17);
        // Nothing more to do right after.
        Assert.Empty(SizeHistory.Superfluous(kept, Now));
    }

    [Fact]
    public void The_two_newest_scans_stay_however_old()
    {
        var at = Now.AddDays(-400);
        Assert.Equal([1L], SizeHistory.Superfluous([(1, at), (2, at.AddMinutes(1)), (3, at.AddMinutes(2)), (4, at.AddMinutes(3))], Now));
    }

    [Fact]
    public async Task A_scan_drops_superfluous_history_of_its_root_only()
    {
        await using var app = new TestApp();
        using var http = app.CreateClient();
        await app.ScanAsync(http);
        using (var c = app.Services.GetRequiredService<DbSetup>().Open())
        {
            // Two scans a minute apart, long ago, of root 1 and of another one.
            var conv = new Microsoft.EntityFrameworkCore.Storage.ValueConversion.DateTimeOffsetToBinaryConverter();
            foreach (var (scan, root) in new[] { (-4, 1), (-3, 1), (-2, 999), (-1, 999) })
            {
                foreach (var path in new[] { "", "Photos" })
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = "INSERT INTO DirSizeHistory (ScanId, EntryId, RootId, RelPath, TotalSize, FileCount, At) VALUES (@s, @e, @r, @p, 1, 1, @at)";
                    cmd.Parameters.AddWithValue("@s", (long)scan);
                    cmd.Parameters.AddWithValue("@e", path.Length == 0 ? 1L : 2L);
                    cmd.Parameters.AddWithValue("@r", root);
                    cmd.Parameters.AddWithValue("@p", path);
                    cmd.Parameters.AddWithValue("@at", conv.ConvertToProvider(new DateTimeOffset(2020, 1, 1, 10, scan + 10, 0, TimeSpan.Zero)));
                    cmd.ExecuteNonQuery();
                }
            }
        }

        await app.ScanAsync(http);
        using var check = app.Services.GetRequiredService<DbSetup>().Open();
        using var q = check.CreateCommand();
        q.CommandText = "SELECT ScanId, COUNT(*) FROM DirSizeHistory WHERE ScanId < 0 GROUP BY ScanId ORDER BY ScanId";
        using var r = q.ExecuteReader();
        var left = new List<(long, long)>();
        while (r.Read())
        {
            left.Add((r.GetInt64(0), r.GetInt64(1)));
        }

        Assert.Equal([(-3L, 2L), (-2L, 2L), (-1L, 2L)], left);
    }
}

public class MountTableTests
{
    [Fact]
    public void Mounts_of_one_disk_or_pool_get_the_same_id()
    {
        var disks = MountTable.Parse([
            "100 90 8:1 /films /library rw,relatime master:1 - ext4 /dev/sda1 rw",
            "101 90 8:1 /my\\040music /my\\040music rw,relatime - ext4 /dev/sda1 rw",
            "102 90 0:50 / /a rw - zfs main/media rw",
            "103 90 0:51 / /b rw shared:2 - zfs main/photos/raw rw",
            "104 90 0:60 / / rw - overlay overlay rw",
            "105 90 0:61 / /tmp rw - overlay overlay rw",
            "broken",
        ]);
        Assert.Equal(disks["/library"], disks["/my music"]);
        Assert.Equal(disks["/a"], disks["/b"]);
        Assert.NotEqual(disks["/"], disks["/tmp"]);
    }
}

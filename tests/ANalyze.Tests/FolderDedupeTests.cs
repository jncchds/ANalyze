using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace ANalyze.Tests;

public class FolderDedupeTests
{
    private static byte[] Bytes(int seed, int size = 20_000)
    {
        var b = new byte[size];
        new Random(seed).NextBytes(b);
        return b;
    }

    private static async Task<long> FolderAsync(HttpClient http, string relPath)
    {
        var r = await http.GetFromJsonAsync<JsonElement>("/api/v1/search?dirs=true&limit=1000");
        return r.GetProperty("items").EnumerateArray().Single(e => e.GetProperty("relPath").GetString() == relPath).GetProperty("id").GetInt64();
    }

    private static async Task<(int Id, Dictionary<string, JsonElement> Items)> PlanAsync(HttpClient http, object body)
    {
        var res = await http.PostAsJsonAsync("/api/v1/duplicates/compare/plan", body, TestApp.Json);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        var id = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        var plan = await http.GetFromJsonAsync<JsonElement>($"/api/v1/plans/{id}");
        return (id, plan.GetProperty("page").GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("sourcePath").GetString()!));
    }

    /// <summary>keep/ and copy/: same.bin and sub/deep.bin alike, one renamed, one changed, one only in the copy, one hard link.</summary>
    private static void Create(TestApp app)
    {
        void Write(string rel, byte[] content)
        {
            var p = Path.Combine(app.Library, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllBytes(p, content);
        }

        foreach (var side in new[] { "keep", "copy" })
        {
            Write(side + "/same.bin", Bytes(11));
            Write(side + "/sub/deep.bin", Bytes(12));
            Write(side + "/changed.bin", Bytes(side == "keep" ? 13 : 14));
            Write(side + "/empty.bin", []);
        }

        Write("keep/original.bin", Bytes(15));
        Write("copy/sub/renamed.bin", Bytes(15));
        Write("copy/extra.bin", Bytes(16));
        Write("keep/linked.bin", Bytes(17));
        if (OperatingSystem.IsLinux())
        {
            Infrastructure.Native.CreateHardLink(Path.Combine(app.Library, "keep/linked.bin"), Path.Combine(app.Library, "copy/linked.bin"));
        }
    }

    [Fact]
    public async Task Copies_of_the_kept_folder_go_and_everything_else_stays()
    {
        await using var app = new TestApp();
        Create(app);
        using var http = app.CreateClient();
        await app.ScanAsync(http);
        var (keep, copy) = (await FolderAsync(http, "keep"), await FolderAsync(http, "copy"));

        var (id, items) = await PlanAsync(http, new { keep, other = copy, op = "trash" });
        Assert.Equal(["copy/same.bin", "copy/sub/deep.bin", "copy/sub/renamed.bin"], items.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("keep/original.bin", items["copy/sub/renamed.bin"].GetProperty("keepPath").GetString());
        Assert.All(items.Values, i => Assert.True(i.GetProperty("included").GetBoolean()));

        // The other direction, only renamed files left out, and a subfolder.
        Assert.Equal(["keep/original.bin", "keep/same.bin", "keep/sub/deep.bin"], (await PlanAsync(http, new { keep = copy, other = keep, op = "trash" })).Items.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["copy/same.bin", "copy/sub/deep.bin"], (await PlanAsync(http, new { keep, other = copy, op = "trash", moved = false })).Items.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["copy/sub/deep.bin", "copy/sub/renamed.bin"], (await PlanAsync(http, new { keep, other = copy, op = "trash", dir = "sub" })).Items.Keys.Order(StringComparer.Ordinal));

        // Changed after the scan (same size): the check at apply skips it.
        var before = File.GetLastWriteTimeUtc(Path.Combine(app.Library, "copy/same.bin"));
        File.WriteAllBytes(Path.Combine(app.Library, "copy/same.bin"), Bytes(99));
        File.SetLastWriteTimeUtc(Path.Combine(app.Library, "copy/same.bin"), before);
        (await http.PostAsync($"/api/v1/plans/{id}/apply", null)).EnsureSuccessStatusCode();
        var plan = await app.WaitPlanAsync(http, id, "done", "failed");
        Assert.Equal(2, plan.GetProperty("summary").GetProperty("done").GetInt32());
        foreach (var f in new[] { "keep/same.bin", "keep/sub/deep.bin", "keep/original.bin", "keep/changed.bin", "copy/same.bin", "copy/changed.bin", "copy/extra.bin", "copy/empty.bin" })
        {
            Assert.True(File.Exists(Path.Combine(app.Library, f)), f);
        }

        Assert.False(File.Exists(Path.Combine(app.Library, "copy/sub/deep.bin")));
        Assert.False(File.Exists(Path.Combine(app.Library, "copy/sub/renamed.bin")));

        (await http.PostAsync($"/api/v1/plans/{id}/undo", null)).EnsureSuccessStatusCode();
        await app.WaitPlanAsync(http, id, "undone");
        Assert.True(File.Exists(Path.Combine(app.Library, "copy/sub/deep.bin")));
    }

    [Fact]
    public async Task Hard_links_drafts_and_refusals()
    {
        await using var app = new TestApp();
        Create(app);
        using var http = app.CreateClient();
        await app.ScanAsync(http);
        var (keep, copy) = (await FolderAsync(http, "keep"), await FolderAsync(http, "copy"));
        var sub = await FolderAsync(http, "copy/sub");

        // One folder inside the other: the outer one is taken without the inner one's files.
        File.WriteAllBytes(Path.Combine(app.Library, "copy/deep again.bin"), Bytes(12));
        await app.ScanAsync(http);
        var (nested, inner) = await PlanAsync(http, new { keep = copy, other = sub, op = "trash" });
        Assert.Equal("copy/deep again.bin", Assert.Single(inner).Value.GetProperty("keepPath").GetString());
        Assert.Equal("copy/sub/deep.bin", inner.Keys.Single());

        // Added to that draft; a file it has already gets the new action.
        var res = await http.PostAsJsonAsync("/api/v1/duplicates/compare/plan", new { keep, other = copy, op = "hardlink", planId = nested }, TestApp.Json);
        Assert.Equal(nested, (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32());
        var merged = await http.GetFromJsonAsync<JsonElement>($"/api/v1/plans/{nested}");
        Assert.Equal(4, merged.GetProperty("page").GetProperty("items").GetArrayLength());
        Assert.All(merged.GetProperty("page").GetProperty("items").EnumerateArray(), i => Assert.Equal("hardlink", i.GetProperty("op").GetString()));

        if (OperatingSystem.IsLinux())
        {
            var (id, _) = await PlanAsync(http, new { keep, other = copy, op = "hardlink" });
            (await http.PostAsync($"/api/v1/plans/{id}/apply", null)).EnsureSuccessStatusCode();
            await app.WaitPlanAsync(http, id, "done", "failed");
            Assert.Equal(Infrastructure.Native.LStat(Path.Combine(app.Library, "keep/same.bin")).Inode, Infrastructure.Native.LStat(Path.Combine(app.Library, "copy/same.bin")).Inode);

            // Now they share storage: nothing left to do, and the comparison says so.
            var cmp = await http.GetFromJsonAsync<JsonElement>($"/api/v1/duplicates/compare?a={keep}&b={copy}");
            Assert.All(cmp.GetProperty("files").EnumerateArray().Where(f => f.GetProperty("path").GetString() is "same.bin" or "linked.bin"), f => Assert.True(f.GetProperty("linked").GetBoolean()));
            Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/v1/duplicates/compare/plan", new { keep, other = copy, op = "trash" }, TestApp.Json)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync("/api/v1/duplicates/compare/plan", new { keep, other = keep, op = "trash" }, TestApp.Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync("/api/v1/duplicates/compare/plan", new { keep, other = 999_999, op = "trash" }, TestApp.Json)).StatusCode);
    }
}

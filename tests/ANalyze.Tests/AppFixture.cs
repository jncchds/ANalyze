using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ANalyze.Ai;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ANalyze.Tests;

/// <summary>Runs the real app against a generated temporary library and data folder.</summary>
public sealed class TestApp : WebApplicationFactory<Program>
{
    public string Library { get; } = Path.Combine(Path.GetTempPath(), "analyze-test-" + Guid.NewGuid().ToString("N")[..8], "lib");
    public string Data { get; }
    public bool ReadOnly { get; init; }
    public Func<IList<ChatMessage>, string>? AiReply { get; init; }

    /// <summary>Another folder to analyze next to <see cref="Library"/>.</summary>
    public string? SecondRoot { get; init; }

    /// <summary>Extra service registrations (e.g. a fake integration).</summary>
    public Action<IServiceCollection>? ExtraServices { get; init; }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    /// <summary>
    /// Set to a PostgreSQL connection string without a database (e.g. "Host=127.0.0.1;Username=analyze;Password=…") to run
    /// every test against PostgreSQL: each app gets its own database, dropped afterwards. Unset: SQLite.
    /// </summary>
    public static readonly string? Postgres = Environment.GetEnvironmentVariable("ANALYZE_TEST_POSTGRES");

    /// <summary>PostgreSQL runs: ANalyze__Database__ImportFrom.</summary>
    public string? ImportFrom { get; init; }

    /// <summary>Always SQLite, also when the suite runs against PostgreSQL.</summary>
    public bool UseSqlite { get; init; }

    private string? _pgDatabase;

    public TestApp()
    {
        Data = Path.Combine(Path.GetDirectoryName(Library)!, "data");
        Directory.CreateDirectory(Library);
        Samples.Create(Library);
    }

    public static string PgConnection(string database) =>
        new Npgsql.NpgsqlConnectionStringBuilder(Postgres) { Database = database, Pooling = true }.ConnectionString;

    /// <summary>A new empty PostgreSQL database (name returned); <see cref="DropPgDatabase"/> removes it.</summary>
    public static string CreatePgDatabase()
    {
        var name = "analyze_test_" + Guid.NewGuid().ToString("N")[..12];
        using var admin = new Npgsql.NpgsqlConnection(PgConnection("postgres"));
        admin.Open();
        using var cmd = new Npgsql.NpgsqlCommand($"CREATE DATABASE {name}", admin);
        cmd.ExecuteNonQuery();
        return name;
    }

    public static void DropPgDatabase(string name)
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        using var admin = new Npgsql.NpgsqlConnection(PgConnection("postgres"));
        admin.Open();
        using var cmd = new Npgsql.NpgsqlCommand($"DROP DATABASE IF EXISTS {name} WITH (FORCE)", admin);
        cmd.ExecuteNonQuery();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ANalyze:Roots:0", Library);
        if (SecondRoot is not null)
        {
            Directory.CreateDirectory(SecondRoot);
            builder.UseSetting("ANalyze:Roots:1", SecondRoot);
        }

        builder.UseSetting("ANalyze:DataDir", Data);
        builder.UseSetting("ANalyze:ReadOnly", ReadOnly ? "true" : "false");
        if (Postgres is not null && !UseSqlite)
        {
            _pgDatabase ??= CreatePgDatabase();
            builder.UseSetting("ANalyze:Database:Provider", "postgres");
            builder.UseSetting("ANalyze:Database:ConnectionString", PgConnection(_pgDatabase));
            if (ImportFrom is not null)
            {
                builder.UseSetting("ANalyze:Database:ImportFrom", ImportFrom);
            }
        }

        builder.ConfigureServices(s =>
        {
            if (AiReply is not null)
            {
                s.RemoveAll<IAiClientFactory>();
                s.AddSingleton<IAiClientFactory>(new FakeAiFactory(AiReply));
            }

            ExtraServices?.Invoke(s);
        });
    }

    protected override Microsoft.Extensions.Hosting.IHost CreateHost(Microsoft.Extensions.Hosting.IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        // Tests check what a finished job changed; on a busy machine that may take longer than a user should wait.
        host.Services.GetRequiredService<Web.Infrastructure.Caches>().FreshWait = TimeSpan.FromSeconds(20);
        return host;
    }

    public async Task ScanAsync(HttpClient http)
    {
        var before = await LastScanId(http);
        (await http.PostAsJsonAsync("/api/v1/scan", new { })).EnsureSuccessStatusCode();
        for (var i = 0; i < 200; i++)
        {
            await Task.Delay(100);
            var scans = await http.GetFromJsonAsync<JsonElement>("/api/v1/scans?limit=1");
            if (scans.GetArrayLength() > 0 && scans[0].GetProperty("id").GetInt64() > before && scans[0].GetProperty("status").GetString() is "failed")
            {
                throw new InvalidOperationException("Scan failed: " + scans[0]);
            }

            if (scans.GetArrayLength() > 0 && scans[0].GetProperty("id").GetInt64() > before && scans[0].GetProperty("status").GetString() is "completed")
            {
                await WaitIdleAsync(http);
                return;
            }
        }

        throw new TimeoutException("Scan did not finish");
    }

    /// <summary>Waits until no scan walks and the background processing after it (types, hashes, duplicates…) is done.</summary>
    public static async Task WaitIdleAsync(HttpClient http)
    {
        for (var i = 0; i < 600; i++)
        {
            var s = await http.GetFromJsonAsync<JsonElement>("/api/v1/scan/status");
            if (!s.GetProperty("scanning").GetBoolean() && !s.GetProperty("processing").GetBoolean())
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException("Background processing did not finish");
    }

    private static async Task<long> LastScanId(HttpClient http)
    {
        var scans = await http.GetFromJsonAsync<JsonElement>("/api/v1/scans?limit=1");
        return scans.GetArrayLength() > 0 ? scans[0].GetProperty("id").GetInt64() : 0;
    }

    public async Task<JsonElement> WaitPlanAsync(HttpClient http, int id, params string[] states)
    {
        for (var i = 0; i < 200; i++)
        {
            await Task.Delay(100);
            var p = await http.GetFromJsonAsync<JsonElement>($"/api/v1/plans/{id}");
            if (states.Contains(p.GetProperty("plan").GetProperty("status").GetString()))
            {
                // Rescans triggered by the plan run right after; give them a moment, then wait for their background processing.
                await Task.Delay(500);
                await WaitIdleAsync(http);
                return await http.GetFromJsonAsync<JsonElement>($"/api/v1/plans/{id}");
            }
        }

        throw new TimeoutException("Plan did not finish");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (_pgDatabase is not null)
        {
            DropPgDatabase(_pgDatabase);
        }

        try
        {
            Directory.Delete(Path.GetDirectoryName(Library)!, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class FakeAiFactory(Func<IList<ChatMessage>, string> reply) : IAiClientFactory
    {
        public IChatClient Create(Infrastructure.Settings.AiSettings settings) => new FakeChat(reply);
    }

    private sealed class FakeChat(Func<IList<ChatMessage>, string> reply) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply(messages.ToList()))));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

/// <summary>A small tree with known duplicates, hard links, junk, empty folders and a broken link.</summary>
public static class Samples
{
    public static void Create(string root)
    {
        void Write(string rel, byte[] content)
        {
            var p = Path.Combine(root, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllBytes(p, content);
        }

        var photo = Bytes(300_000, 1);
        Write("Photos/2021/IMG_0001.jpg", photo);
        Write("Backup/Photos/IMG_0001.jpg", photo);
        Write("Photos/2021/IMG_0001 (1).jpg", photo);
        Write("Photos/2021/IMG_0002.jpg", Bytes(300_000, 2));
        Write("Movies/Heat (1995)/Heat.mkv", Bytes(2_000_000, 3));
        Write("proj/node_modules/lib/index.js", "module.exports = 1\n"u8.ToArray());
        Write("proj/README.md", "# readme\n"u8.ToArray());
        Write("Downloads/file.iso.part", Bytes(10_000, 4));
        Write("Thumbs.db", []);
        Write("mystery.qqq", Bytes(1_000, 5));
        Directory.CreateDirectory(Path.Combine(root, "empty/inner"));
        if (OperatingSystem.IsLinux())
        {
            Infrastructure.Native.CreateHardLink(Path.Combine(root, "Photos/2021/IMG_0002.jpg"), Path.Combine(root, "Photos/link.jpg"));
            File.CreateSymbolicLink(Path.Combine(root, "broken"), "/nonexistent/target");
        }
    }

    private static byte[] Bytes(int size, int seed)
    {
        var b = new byte[size];
        new Random(seed).NextBytes(b);
        return b;
    }
}

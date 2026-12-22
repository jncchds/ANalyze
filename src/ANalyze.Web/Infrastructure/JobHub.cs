using System.Text.Json;
using ANalyze.Infrastructure;
using ANalyze.Infrastructure.Data;
using ANalyze.Infrastructure.Jobs;
using Microsoft.AspNetCore.SignalR;
using ANalyze.Infrastructure.Logging;
using Microsoft.Extensions.Options;

namespace ANalyze.Web.Infrastructure;

/// <summary>Pushes live job progress (scan, apply, AI) to the UI.</summary>
public sealed class JobHub(JobBoard board) : Hub
{
    public IReadOnlyCollection<JobProgress> GetStatus() => board.All;
}

public sealed class JobHubObserver(IHubContext<JobHub> hub, Caches caches) : IJobObserver
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> _phases = new();

    public void OnProgress(JobProgress progress)
    {
        var phaseChanged = _phases.TryGetValue(progress.Kind, out var before) && before != progress.Phase;
        _phases[progress.Kind] = progress.Phase;
        caches.JobChanged(progress.Kind, progress.IsActive);
        if (!progress.IsActive || phaseChanged)
        {
            // Cached summaries (sidebar counters, overview) are stale once a job finishes or moves on to its next step.
            caches.Invalidate();
        }

        _ = hub.Clients.All.SendAsync("progress", progress);
    }
}

/// <summary>
/// Results of whole-index aggregates (overview, insights, sidebar counters), served stale-while-revalidate: once computed, a value is
/// returned at once even when stale, while one background computation per key brings it up to date and then tells the UI
/// ("refreshed" with the key) to fetch it again. On a slow or busy disk (a scan running) the pages stay usable instead of waiting
/// for, and piling up, aggregates over millions of rows. Only the very first request for a key waits, and values cached with
/// <see cref="JsonAsync"/> are kept in <c>DataDir/cache</c>, so that a restart starts with the last ones.
/// </summary>
public sealed class Caches(IHubContext<JobHub> hub, DbSetup database, IOptions<AnalyzeOptions> options,
    IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json, ILogger<Caches> log)
{
    /// <summary>A value as it is sent to the client.</summary>
    public sealed record Json(JsonElement Value);

    private sealed record Stored(string Version, string Database, JsonElement Value);

    private static readonly string AppVersion = typeof(Caches).Assembly.GetName().Version?.ToString() ?? "";

    /// <summary>How long <see cref="GetAsync"/> waits for a fresh value before it answers with the stale one, when asked to.</summary>
    private static readonly TimeSpan FreshWait = TimeSpan.FromSeconds(5);
    /// <summary>A fresh value is recomputed after this long anyway (changes that no job reports).</summary>
    private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

    /// <summary>A stale value is recomputed at most this often, so a long scan's many steps do not keep the disks busy with aggregates.</summary>
    public TimeSpan MinGap { get; set; } = TimeSpan.FromSeconds(60);

    private sealed class Slot
    {
        public object? Value;
        public long Version = -1;
        public DateTimeOffset At;
        public Task? Running;

        /// <summary>A request got no value: tell the UI when there is one.</summary>
        public bool Announce;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Slot> _slots = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _activeJobs = new();
    private long _version;

    /// <summary>Keeps track of whether any job runs or waits.</summary>
    public void JobChanged(string kind, bool active)
    {
        if (active)
        {
            _activeJobs[kind] = true;
        }
        else
        {
            _activeJobs.TryRemove(kind, out _);
        }
    }

    /// <summary>Marks every cached value stale; each is recomputed in the background on its next request.</summary>
    public void Invalidate() => Interlocked.Increment(ref _version);

    /// <summary>
    /// The value as JSON, also stored on disk (keys must come from a small fixed set). With <paramref name="wait"/> the first request
    /// gets null when there is no value after that long; the UI is told ("refreshed") once there is.
    /// </summary>
    public async Task<JsonElement?> JsonAsync(string key, Func<Task<object>> factory, TimeSpan? wait = null)
    {
        var file = Path.Combine(options.Value.DataDir, "cache", string.Concat(key.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')) + ".json");
        var slot = _slots.GetOrAdd(key, _ => new Slot { Value = Load(file) });
        var value = GetAsync(key, async () =>
        {
            var v = new Json(JsonSerializer.SerializeToElement(await factory(), json.Value.SerializerOptions));
            Save(file, v);
            return v;
        });
        if (wait is { } w && await Task.WhenAny(value, Task.Delay(w)) != value)
        {
            lock (slot)
            {
                if (slot.Value is not Json)
                {
                    slot.Announce = true;
                    // Its error is logged by the refresh; nobody waits for it here any more.
                    _ = value.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    return null;
                }
            }
        }

        return (await value).Value;
    }

    private Json? Load(string file)
    {
        try
        {
            return File.Exists(file) && JsonSerializer.Deserialize<Stored>(File.ReadAllBytes(file)) is { } s && s.Version == AppVersion && s.Database == database.Describe()
                ? new Json(s.Value)
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void Save(string file, Json value)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var tmp = file + ".tmp";
            File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(new Stored(AppVersion, database.Describe(), value.Value)));
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogDebug(e, "Could not store {File}", file);
        }
    }

    /// <param name="fresh">
    /// While no job runs, a stale value is brought up to date before answering (for at most a few seconds): what a finished plan
    /// changed shows at once. While one runs the stale value is returned as usual.
    /// </param>
    public async Task<T> GetAsync<T>(string key, Func<Task<T>> factory, bool fresh = false)
        where T : class
    {
        var slot = _slots.GetOrAdd(key, _ => new Slot());
        fresh = fresh && _activeJobs.IsEmpty;
        Task running;
        lock (slot)
        {
            var now = DateTimeOffset.UtcNow;
            var stale = slot.Version != Interlocked.Read(ref _version) || now - slot.At > MaxAge;
            if (stale && slot.Running is null)
            {
                // A value computed less than MinGap ago is kept that long before the next computation starts.
                var wait = slot.Value is null || fresh ? TimeSpan.Zero : slot.At + MinGap - now;
                slot.Running = Task.Run(() => RefreshAsync(key, slot, factory, wait));
            }

            if (slot.Value is T value && !(fresh && stale))
            {
                return value;
            }

            running = slot.Running!;
            fresh = slot.Value is T;
        }

        if (fresh)
        {
            await Task.WhenAny(running, Task.Delay(FreshWait));
            lock (slot)
            {
                return (T)slot.Value!;
            }
        }

        // Nothing computed yet: wait for the computation (its error, if any, goes to this request).
        await running;
        lock (slot)
        {
            return (T)slot.Value!;
        }
    }

    private async Task RefreshAsync<T>(string key, Slot slot, Func<Task<T>> factory, TimeSpan wait)
        where T : class
    {
        var hadValue = slot.Value is not null;
        bool announce;
        try
        {
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait);
            }

            // Invalidations during the computation leave the result stale, so the next request starts another.
            var version = Interlocked.Read(ref _version);
            var v = await factory();
            lock (slot)
            {
                (slot.Value, slot.Version, slot.At) = (v, version, DateTimeOffset.UtcNow);
            }
        }
        catch (Exception e) when (hadValue)
        {
            // The stale value stays; the next request tries again.
            log.LogWarning(e, "Refreshing {Key} failed", key);
            return;
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Computing {Key} failed", key);
            throw;
        }
        finally
        {
            lock (slot)
            {
                slot.Running = null;
                announce = hadValue || slot.Announce;
                slot.Announce = false;
            }
        }

        if (announce)
        {
            _ = hub.Clients.All.SendAsync("refreshed", key);
        }
    }
}

/// <summary>Sends new activity log lines to the UI ("logs" event), batched twice a second.</summary>
public sealed class LogPusher(ActivityLog activity, IHubContext<JobHub> hub) : BackgroundService
{
    private readonly System.Threading.Channels.Channel<LogLine> _queue =
        System.Threading.Channels.Channel.CreateBounded<LogLine>(new System.Threading.Channels.BoundedChannelOptions(5000)
        {
            FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        activity.Written += Enqueue;
        try
        {
            while (await _queue.Reader.WaitToReadAsync(stoppingToken))
            {
                await Task.Delay(500, stoppingToken);
                var batch = new List<LogLine>();
                while (_queue.Reader.TryRead(out var l))
                {
                    batch.Add(l);
                }

                await hub.Clients.All.SendAsync("logs", batch, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
        finally
        {
            activity.Written -= Enqueue;
        }
    }

    private void Enqueue(LogLine line) => _queue.Writer.TryWrite(line);
}

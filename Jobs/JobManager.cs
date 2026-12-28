using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using IarServ.Archive;
using IarServ.Assets;
using IarServ.Data;

namespace IarServ.Jobs;

public sealed class Job : IArchiveProgress
{
    private readonly object _lock = new();
    private readonly List<string> _missing = new();
    private int _objects, _assets, _filtered;

    public string Id { get; init; } = "";
    public Guid Avatar { get; init; }
    public ArchiveOptions Options { get; init; } = new();
    public DateTime Created { get; init; } = DateTime.UtcNow;
    public DateTime? Finished { get; set; }
    public string State { get; set; } = "running";   // running | done | failed
    public string? Error { get; set; }
    public long? Bytes { get; set; }

    [JsonIgnore] public ILogger? Logger { get; set; }
    [JsonIgnore] public CancellationTokenSource Cts { get; } = new();

    public int Objects { get => _objects; set => _objects = value; }
    public int Assets { get => _assets; set => _assets = value; }
    public int Filtered { get => _filtered; set => _filtered = value; }

    public List<string> Missing
    {
        get { lock (_lock) return _missing.ToList(); }
        set { lock (_lock) { _missing.Clear(); _missing.AddRange(value); } }
    }

    void IArchiveProgress.ItemSaved() => Interlocked.Increment(ref _objects);
    void IArchiveProgress.ItemFiltered() => Interlocked.Increment(ref _filtered);
    void IArchiveProgress.AssetSaved() => Interlocked.Increment(ref _assets);
    void IArchiveProgress.AssetMissing(Guid id) { lock (_lock) _missing.Add(id.ToString("D")); }
    void IArchiveProgress.Log(string message) => Logger?.LogInformation("[job {Id}] {Message}", Id, message);

    /// <summary>The GET /jobs/{id} body.</summary>
    public object ToStatus() => new
    {
        id = Id,
        avatar = Avatar,
        state = State,
        objects = Objects,
        assets = Assets,
        missing = Missing,
        filtered = Filtered,
        path = Options.Path,
        bytes = Bytes,
        error = Error,
        created = Created,
        finished = Finished,
    };
}

/// <summary>Runs archive jobs in the background, keeps their files on disk, and expires them.</summary>
public sealed class JobManager : BackgroundService
{
    private readonly IarServOptions _opt;
    private readonly IInventorySource _inventory;
    private readonly IAssetSource _assets;
    private readonly ILogger<JobManager> _log;
    private readonly ConcurrentDictionary<string, Job> _jobs = new();
    private readonly SemaphoreSlim _slots;
    private readonly string _dir;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public JobManager(IarServOptions opt, IInventorySource inventory, IAssetSource assets, ILogger<JobManager> log)
    {
        _opt = opt;
        _inventory = inventory;
        _assets = assets;
        _log = log;
        _slots = new SemaphoreSlim(Math.Max(1, opt.MaxConcurrentJobs));
        _dir = Path.GetFullPath(opt.WorkDir);
        Directory.CreateDirectory(_dir);
        LoadFinishedJobs();
    }

    public Job? Get(string id) => _jobs.TryGetValue(id, out var j) ? j : null;
    public string FilePath(Job j) => Path.Combine(_dir, j.Id + ".iar");

    public Job Start(Guid avatar, ArchiveOptions options)
    {
        var job = new Job
        {
            Id = Guid.NewGuid().ToString("N"),
            Avatar = avatar,
            Options = options,
            Logger = _log,
        };
        _jobs[job.Id] = job;
        _ = Task.Run(() => RunAsync(job));
        return job;
    }

    public bool Delete(string id)
    {
        if (!_jobs.TryRemove(id, out var job)) return false;
        job.Cts.Cancel();
        TryDelete(FilePath(job));
        TryDelete(Path.Combine(_dir, job.Id + ".json"));
        return true;
    }

    private async Task RunAsync(Job job)
    {
        var ct = job.Cts.Token;
        string final = FilePath(job);
        string part = final + ".part";
        try
        {
            await _slots.WaitAsync(ct);
            try
            {
                _log.LogInformation("[job {Id}] saving inventory of {Avatar} path {Path}", job.Id, job.Avatar, job.Options.Path);
                var req = new InventoryArchiveWriteRequest(_inventory, _assets, job.Avatar, job.Options, job, _opt.AssetFetchConcurrency);

                await using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: false))
                await using (var gz = new GZipStream(fs, CompressionLevel.SmallestSize))
                {
                    await req.ExecuteAsync(gz, ct);
                }

                File.Move(part, final, overwrite: true);
                job.Bytes = new FileInfo(final).Length;
                job.State = "done";
                _log.LogInformation("[job {Id}] done: {Objects} items, {Assets} assets, {Missing} missing, {Bytes} bytes",
                    job.Id, job.Objects, job.Assets, job.Missing.Count, job.Bytes);
            }
            finally { _slots.Release(); }
        }
        catch (Exception e)
        {
            job.State = "failed";
            job.Error = e is OperationCanceledException ? "cancelled" : e.Message;
            _log.LogError(e is InventoryArchiverException or OperationCanceledException ? null : e,
                "[job {Id}] failed: {Error}", job.Id, job.Error);
            TryDelete(part);
        }
        finally
        {
            job.Finished = DateTime.UtcNow;
            if (_jobs.ContainsKey(job.Id)) Persist(job);
        }
    }

    // ---- persistence: finished jobs survive a restart ----

    private void Persist(Job job)
    {
        try { File.WriteAllText(Path.Combine(_dir, job.Id + ".json"), JsonSerializer.Serialize(job, JsonOpts)); }
        catch (Exception e) { _log.LogWarning("could not persist job {Id}: {Error}", job.Id, e.Message); }
    }

    private void LoadFinishedJobs()
    {
        foreach (var f in Directory.EnumerateFiles(_dir, "*.part")) TryDelete(f);
        foreach (var f in Directory.EnumerateFiles(_dir, "*.json"))
        {
            try
            {
                var job = JsonSerializer.Deserialize<Job>(File.ReadAllText(f));
                if (job is null || string.IsNullOrEmpty(job.Id)) continue;
                if (job.State == "running") { job.State = "failed"; job.Error = "service restarted"; }
                if (job.State == "done" && !File.Exists(FilePath(job))) { job.State = "failed"; job.Error = "archive file missing"; }
                job.Logger = _log;
                _jobs[job.Id] = job;
            }
            catch (Exception e) { _log.LogWarning("ignoring job record {File}: {Error}", f, e.Message); }
        }
        if (!_jobs.IsEmpty) _log.LogInformation("loaded {Count} finished job(s) from {Dir}", _jobs.Count, _dir);
    }

    // ---- expiry ----

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_opt.JobRetentionHours <= 0) return;
        var keep = TimeSpan.FromHours(_opt.JobRetentionHours);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            foreach (var job in _jobs.Values)
                if (job.Finished is { } f && DateTime.UtcNow - f > keep)
                {
                    _log.LogInformation("[job {Id}] expired", job.Id);
                    Delete(job.Id);
                }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }
}

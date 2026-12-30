// IarServ - standalone OpenSimulator Inventory Archiver service.
//
//   POST   /{avatar-uuid}        start an IAR save job          -> 202 {"id": "...", "state": "running"}
//   GET    /jobs/{id}            job status                     -> {"state":"running|done|failed","objects":N,"assets":N,"missing":[...]}
//   GET    /jobs/{id}/file       stream the finished .iar (409 until done)
//   DELETE /jobs/{id}            cancel / remove a job and its file
//   GET    /health
//
// Options for POST go in the query string or a JSON body:
//   path=/Clothing/*  noassets=true  skipbadassets=true  perm=CT  creators=true
//   exclude=<name|uuid> (repeatable)  excludefolder=<name|uuid> (repeatable)

using System.Text.Json;
using IarServ;
using IarServ.Archive;
using IarServ.Assets;
using IarServ.Data;
using IarServ.Jobs;
using IarServ.Snapshots;

// CLI modes use the same private appsettings/environment configuration.
string[] cli = args.Length > 0 && (args[0] is "snapshot" or "restore-snapshot") ? args : [];
if (cli.Length > 0) args = [];
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

var opt = new IarServOptions();
builder.Configuration.GetSection("IarServ").Bind(opt);

if (cli.Length > 0 && cli[0] == "restore-snapshot")
{
    Environment.ExitCode = await SnapshotCommands.RestoreAsync(opt, cli);
    return;
}

builder.WebHost.UseUrls(opt.Listen.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
builder.Services.AddSingleton(opt);
builder.Services.AddHttpClient("assets", c => c.Timeout = TimeSpan.FromSeconds(Math.Max(5, opt.Assets.HttpTimeoutSeconds)));
bool remoteInventory = string.Equals(opt.Inventory.Provider, "kittycat", StringComparison.OrdinalIgnoreCase);
bool remoteAssets = string.Equals(opt.Assets.Source, "kittycat", StringComparison.OrdinalIgnoreCase);
if (remoteInventory != remoteAssets)
    throw new InvalidOperationException("Kittycat inventory and assets must use the same remote grid; set both providers to kittycat.");
if (remoteInventory)
{
    if (string.IsNullOrWhiteSpace(opt.ApiKey) || opt.ApiKey == opt.Kittycat.ApiKey)
        throw new InvalidOperationException("A separate IarServ.ApiKey is required in Kittycat mode.");
    builder.Services.AddHttpClient("kittycat", c =>
    {
        c.Timeout = TimeSpan.FromSeconds(Math.Clamp(opt.Kittycat.TimeoutSeconds, 5, 1800));
        c.MaxResponseContentBufferSize = 128L * 1024 * 1024;
    })
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = System.Net.DecompressionMethods.GZip |
                                     System.Net.DecompressionMethods.Deflate
        });
    builder.Services.AddSingleton(sp => new KittycatClient(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient("kittycat"), opt.Kittycat));
    builder.Services.AddSingleton<IInventorySource, KittycatInventorySource>();
    builder.Services.AddSingleton<IAssetSource, KittycatAssetSource>();
}
else
{
    builder.Services.AddSingleton(new Db(opt.Inventory.Provider, opt.Inventory.ConnectionString));
    builder.Services.AddSingleton<IInventorySource, InventoryStore>();
    builder.Services.AddSingleton(sp => AssetSourceFactory.Create(opt, sp.GetRequiredService<IHttpClientFactory>()));
}
builder.Services.AddSingleton<JobManager>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<JobManager>());

var app = builder.Build();
if (cli.Length > 0)
{
    Environment.ExitCode = await SnapshotCommands.BackupAsync(opt, cli,
        app.Services.GetRequiredService<IInventorySource>(), app.Services.GetRequiredService<IAssetSource>());
    await app.DisposeAsync();
    return;
}
var log = app.Logger;
log.LogInformation("IarServ listening on {Listen}; inventory {Provider}; assets from {Assets}",
    opt.Listen, opt.Inventory.Provider, app.Services.GetRequiredService<IAssetSource>().Describe());
if (string.IsNullOrEmpty(opt.ApiKey) && !opt.Listen.Contains("127.0.0.1") && !opt.Listen.Contains("localhost"))
    log.LogWarning("IarServ is reachable off-host with no ApiKey set; anyone who can reach it can export any avatar's inventory");

// ---- optional shared-secret auth ----
if (!string.IsNullOrEmpty(opt.ApiKey))
{
    app.Use(async (ctx, next) =>
    {
        string? key = ctx.Request.Headers["X-Api-Key"];
        string auth = ctx.Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(key) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            key = auth[7..].Trim();
        if (ctx.Request.Path == "/health" || FixedTimeEquals(key, opt.ApiKey)) { await next(); return; }
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await ctx.Response.WriteAsJsonAsync(new { error = "unauthorized" });
    });
}

app.MapGet("/health", () => Results.Ok(new { ok = true }));

app.MapPost("/{avatar}", async (string avatar, HttpRequest req, JobManager jobs, IInventorySource inv, CancellationToken ct) =>
{
    if (!Guid.TryParse(avatar, out var avatarId) || avatarId == Guid.Empty)
        return Results.BadRequest(new { error = "path must be an avatar UUID" });

    ArchiveOptions options;
    try { options = await ReadOptionsAsync(req, ct); }
    catch (Exception e) when (e is JsonException or FormatException)
    {
        return Results.BadRequest(new { error = "bad options: " + e.Message });
    }

    if (await inv.GetRootFolderAsync(avatarId, ct) is null)
        return Results.NotFound(new { error = $"no inventory for avatar {avatarId}" });

    var job = jobs.Start(avatarId, options);
    return Results.Accepted($"/jobs/{job.Id}", new { id = job.Id, state = job.State });
});

app.MapGet("/jobs/{id}", (string id, JobManager jobs) =>
    jobs.Get(id) is { } job ? Results.Ok(job.ToStatus()) : Results.NotFound(new { error = "no such job" }));

app.MapGet("/jobs/{id}/file", (string id, JobManager jobs) =>
{
    if (jobs.Get(id) is not { } job) return Results.NotFound(new { error = "no such job" });
    if (job.State != "done")
        return Results.Json(new { error = "archive not ready", state = job.State }, statusCode: StatusCodes.Status409Conflict);
    var path = jobs.FilePath(job);
    if (!File.Exists(path)) return Results.NotFound(new { error = "archive file is gone" });
    return Results.File(path, "application/octet-stream",
        fileDownloadName: $"{job.Avatar:D}-{job.Created:yyyyMMdd-HHmmss}.iar", enableRangeProcessing: true);
});

app.MapDelete("/jobs/{id}", (string id, JobManager jobs) =>
    jobs.Delete(id) ? Results.NoContent() : Results.NotFound(new { error = "no such job" }));

app.Run();

// ---------------------------------------------------------------------------

static async Task<ArchiveOptions> ReadOptionsAsync(HttpRequest req, CancellationToken ct)
{
    var o = new ArchiveOptions();

    if (req.HasJsonContentType() && req.ContentLength != 0)
    {
        o = await req.ReadFromJsonAsync<ArchiveOptions>(
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, ct) ?? new ArchiveOptions();
    }

    var q = req.Query;
    if (q.TryGetValue("path", out var p) && !string.IsNullOrEmpty(p)) o.Path = p!;
    if (q.ContainsKey("noassets")) o.NoAssets = Flag(q["noassets"]);
    if (q.ContainsKey("skipbadassets")) o.SkipBadAssets = Flag(q["skipbadassets"]);
    if (q.ContainsKey("creators")) o.Creators = Flag(q["creators"]);
    if (q.TryGetValue("perm", out var perm)) o.Perm = perm;
    foreach (var e in q["exclude"]) if (!string.IsNullOrEmpty(e)) o.Exclude.Add(e);
    foreach (var f in q["excludefolder"]) if (!string.IsNullOrEmpty(f)) o.ExcludeFolders.Add(f);

    if (!string.IsNullOrEmpty(o.Perm) && o.Perm.ToUpperInvariant().Any(c => c is not ('C' or 'T' or 'M')))
        throw new FormatException("perm may only contain C, T and M");
    if (string.IsNullOrWhiteSpace(o.Path)) o.Path = "/";
    return o;
}

// "?noassets" and "?noassets=true|1|yes" are on; "=false|0|no" is off.
static bool Flag(Microsoft.Extensions.Primitives.StringValues v)
{
    string s = v.ToString().Trim().ToLowerInvariant();
    return s is "" or "1" or "true" or "yes" or "on";
}

static bool FixedTimeEquals(string? a, string b) =>
    a is not null && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
        System.Text.Encoding.UTF8.GetBytes(a), System.Text.Encoding.UTF8.GetBytes(b));

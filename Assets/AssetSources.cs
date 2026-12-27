using System.IO.Compression;
using System.Net;
using System.Xml;
using IarServ.Data;

namespace IarServ.Assets;

public sealed record AssetData(Guid Id, sbyte Type, byte[] Data);

/// <summary>Stand-in for IAssetService.Get / AssetsExist.</summary>
public interface IAssetSource
{
    Task<AssetData?> GetAsync(Guid id, CancellationToken ct);
    Task<bool> ExistsAsync(Guid id, CancellationToken ct);
    string Describe();
}

public static class AssetSourceFactory
{
    public static IAssetSource Create(IarServOptions o, IHttpClientFactory http)
    {
        var a = o.Assets;
        Db AssetDb() => new(
            string.IsNullOrWhiteSpace(a.Provider) ? o.Inventory.Provider : a.Provider,
            string.IsNullOrWhiteSpace(a.ConnectionString) ? o.Inventory.ConnectionString : a.ConnectionString);

        return (a.Source ?? "db").Trim().ToLowerInvariant() switch
        {
            "db" or "database" or "mysql" or "pgsql" => new DbAssetSource(AssetDb()),
            "fsassets" or "fs" => new FsAssetSource(AssetDb(), a.FsBaseDir, a.FsSpoolDir),
            "http" or "robust" => new RobustHttpAssetSource(http.CreateClient("assets"), a.Url),
            _ => throw new InvalidOperationException($"Unknown Assets.Source '{a.Source}' (use db, fsassets or http)")
        };
    }
}

/// <summary>Classic AssetService: the `assets` table (MySQL or PostgreSQL).</summary>
public sealed class DbAssetSource : IAssetSource
{
    private readonly Db _db;
    public DbAssetSource(Db db) => _db = db;
    public string Describe() => $"db assets table ({_db.Provider})";

    public async Task<AssetData?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {_db.Q("assetType")}, {_db.Q("data")} FROM {_db.Q("assets")} WHERE {_db.Q("id")} = @id";
        await _db.AddUuidAsync(cmd, "@id", id, "assets", "id", ct);
        using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        sbyte type = (sbyte)Db.I(r.GetValue(0));
        byte[] data = r.IsDBNull(1) ? Array.Empty<byte>() : (byte[])r.GetValue(1);
        return new AssetData(id, type, data);
    }

    public async Task<bool> ExistsAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT 1 FROM {_db.Q("assets")} WHERE {_db.Q("id")} = @id";
        await _db.AddUuidAsync(cmd, "@id", id, "assets", "id", ct);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }
}

/// <summary>
/// FSAssets: metadata in the `fsassets` table, content as gzip files named by SHA256 hash.
/// Tries the spool directory, then both on-disk layouts OpenSim has used
/// (abc/def/HASH.gz in current core, ab/cd/ef/ghij/HASH.gz in the older one).
/// </summary>
public sealed class FsAssetSource : IAssetSource
{
    private readonly Db _db;
    private readonly string _base;
    private readonly string _spool;

    public FsAssetSource(Db db, string baseDir, string spoolDir)
    {
        if (string.IsNullOrWhiteSpace(baseDir))
            throw new InvalidOperationException("Assets.FsBaseDir is required for fsassets");
        _db = db; _base = baseDir; _spool = spoolDir ?? "";
    }

    public string Describe() => $"fsassets ({_db.Provider}, base {_base})";

    private async Task<(sbyte type, string hash)?> MetaAsync(Guid id, CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {_db.Q("type")}, {_db.Q("hash")} FROM {_db.Q("fsassets")} WHERE {_db.Q("id")} = @id";
        await _db.AddUuidAsync(cmd, "@id", id, "fsassets", "id", ct);
        using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return ((sbyte)Db.I(r.GetValue(0)), Db.S(r.GetValue(1)).Trim());
    }

    public async Task<bool> ExistsAsync(Guid id, CancellationToken ct) => await MetaAsync(id, ct) is not null;

    public async Task<AssetData?> GetAsync(Guid id, CancellationToken ct)
    {
        var meta = await MetaAsync(id, ct);
        if (meta is null) return null;
        var (type, hash) = meta.Value;
        if (hash.Length < 10) return null;

        if (_spool.Length > 0)
        {
            string spoolFile = Path.Combine(_spool, hash + ".asset");
            if (File.Exists(spoolFile)) return new AssetData(id, type, await File.ReadAllBytesAsync(spoolFile, ct));
        }

        foreach (string dir in new[]
                 {
                     Path.Combine(_base, hash[..3], hash[3..6]),
                     Path.Combine(_base, hash[..2], hash[2..4], hash[4..6], hash[6..10]),
                 })
        {
            string f = Path.Combine(dir, hash);
            if (File.Exists(f + ".gz"))
            {
                await using var fs = File.OpenRead(f + ".gz");
                await using var gz = new GZipStream(fs, CompressionMode.Decompress);
                using var ms = new MemoryStream();
                await gz.CopyToAsync(ms, ct);
                return new AssetData(id, type, ms.ToArray());
            }
            if (File.Exists(f))
                return new AssetData(id, type, await File.ReadAllBytesAsync(f, ct));
        }
        return null;
    }
}

/// <summary>
/// Robust asset service over HTTP: GET {url}/assets/{id} returns an XML-serialised AssetBase.
/// The payload is the base64 &lt;Data&gt; element — never the XML envelope itself.
/// </summary>
public sealed class RobustHttpAssetSource : IAssetSource
{
    private readonly HttpClient _http;
    private readonly string _url;

    public RobustHttpAssetSource(HttpClient http, string url)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("Assets.Url is required for http");
        _http = http; _url = url.TrimEnd('/');
    }

    public string Describe() => $"robust http {_url}";

    public async Task<AssetData?> GetAsync(Guid id, CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"{_url}/assets/{id:D}", HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        await using var s = await resp.Content.ReadAsStreamAsync(ct);
        return ParseAssetBase(id, s);
    }

    public async Task<bool> ExistsAsync(Guid id, CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"{_url}/assets/{id:D}/metadata", HttpCompletionOption.ResponseHeadersRead, ct);
        if (!resp.IsSuccessStatusCode) return false;
        // Robust answers 200 with an empty body for some misses.
        return resp.Content.Headers.ContentLength is null or > 0;
    }

    internal static AssetData? ParseAssetBase(Guid id, Stream s)
    {
        byte[]? data = null;
        sbyte type = AssetTypes.Unknown;
        bool sawRoot = false;
        try
        {
            using var xr = XmlReader.Create(s, new XmlReaderSettings { IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Prohibit });
            xr.Read();
            while (!xr.EOF)
            {
                if (xr.NodeType == XmlNodeType.Element && xr.Depth == 0)
                    sawRoot = xr.LocalName == "AssetBase";
                else if (xr.NodeType == XmlNodeType.Element && xr.Depth == 1 && xr.LocalName == "Data")
                {
                    // ReadElementContentAsString advances past the element itself.
                    data = Convert.FromBase64String(xr.ReadElementContentAsString());
                    continue;
                }
                else if (xr.NodeType == XmlNodeType.Element && xr.Depth == 1 && xr.LocalName == "Type")
                {
                    if (sbyte.TryParse(xr.ReadElementContentAsString(), out var t)) type = t;
                    continue;
                }
                xr.Read();
            }
        }
        catch (XmlException) { return null; }
        if (!sawRoot || data is null) return null;
        return new AssetData(id, type, data);
    }
}

using System.Text.Json;
using MySqlConnector;

namespace IarServ.Snapshots;

internal sealed class AssetIndex(string connectionString, string repository, Guid grid) : IAssetIndex
{
    public async Task<MySqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new MySqlConnection(connectionString);
        try { await c.OpenAsync(ct); return c; }
        catch { await c.DisposeAsync(); throw; }
    }

    // Single writer for one repository. Different grids share the content index.
    // Hold this connection for the entire run; disposing it releases the named lock.
    public async Task<MySqlConnection> LockAsync(CancellationToken ct)
    {
        var c = await OpenAsync(ct);
        try
        {
            using var q = c.CreateCommand();
            q.CommandText = "SELECT GET_LOCK(@name, 0)";
            q.Parameters.AddWithValue("@name", repository);
            if (Convert.ToInt32(await q.ExecuteScalarAsync(ct)) != 1)
                throw new InvalidOperationException("Another snapshot is running for this B2 repository.");
            return c;
        }
        catch { await c.DisposeAsync(); throw; }
    }

    public async Task ReleaseAsync(MySqlConnection connection)
    {
        using var q = connection.CreateCommand();
        q.CommandText = "SELECT RELEASE_LOCK(@name)";
        q.Parameters.AddWithValue("@name", repository);
        await q.ExecuteScalarAsync(CancellationToken.None);
    }

    public async Task<IndexedAsset?> FindAsync(Guid id, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        using var q = c.CreateCommand();
        q.CommandText = "SELECT record_json FROM kittycat_grid_assets_v1 WHERE repository=@r AND grid_id=@g AND asset_id=@id";
        Bind(q, id);
        var result = await q.ExecuteScalarAsync(ct);
        if (result is null) return null;
        var record = JsonSerializer.Deserialize<IndexedAsset>((string)result)
            ?? throw new InvalidDataException("Invalid cached asset record.");
        if (record.Asset.Id != id || record.Asset.Length < 0)
            throw new InvalidDataException("Cached asset record ID or length mismatch.");
        _ = B2Store.AssetKey(record.Asset.Sha256);
        var storage = AssetCodec.Validate(record.Asset.Codec, record.Asset.StoredLength, record.Asset.Length);
        return record with { Asset = record.Asset with { StoredLength = storage.StoredLength } };
    }

    public async Task<BlobStorage?> FindBlobAsync(string sha, int length, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        using var q = c.CreateCommand();
        q.CommandText = "SELECT bytes,codec,stored_bytes FROM kittycat_blobs_v1 WHERE repository=@r AND sha256=@sha";
        q.Parameters.AddWithValue("@r", repository);
        q.Parameters.AddWithValue("@sha", sha);
        await using var row = await q.ExecuteReaderAsync(ct);
        if (!await row.ReadAsync(ct)) return null;
        if (Convert.ToInt64(row.GetValue(0)) != length) throw new InvalidDataException("Cached blob length mismatch.");
        int? stored = row.IsDBNull(2) ? null : Convert.ToInt32(row.GetValue(2));
        return AssetCodec.Validate(row.GetString(1), stored, length);
    }

    public async Task AddBlobAsync(string sha, int length, BlobStorage storage, CancellationToken ct)
    {
        _ = AssetCodec.Validate(storage.Codec, storage.StoredLength, length);
        await using var c = await OpenAsync(ct);
        using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO kittycat_blobs_v1(repository,sha256,bytes,codec,stored_bytes) VALUES(@r,@sha,@bytes,@codec,@stored)";
        q.Parameters.AddWithValue("@r", repository);
        q.Parameters.AddWithValue("@sha", sha);
        q.Parameters.AddWithValue("@bytes", length);
        q.Parameters.AddWithValue("@codec", storage.Codec);
        q.Parameters.AddWithValue("@stored", storage.StoredLength);
        await q.ExecuteNonQueryAsync(ct);
    }

    public async Task AddAssetAsync(IndexedAsset entry, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        using var q = c.CreateCommand();
        q.CommandText = "INSERT INTO kittycat_grid_assets_v1(repository,grid_id,asset_id,record_json) VALUES(@r,@g,@id,@json)";
        Bind(q, entry.Asset.Id);
        q.Parameters.AddWithValue("@json", JsonSerializer.Serialize(entry));
        await q.ExecuteNonQueryAsync(ct);
    }

    public async Task<(string Fingerprint, string Key)?> LatestAsync(Guid avatar, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        using var q = c.CreateCommand();
        q.CommandText = "SELECT fingerprint,object_key FROM kittycat_snapshots_v1 WHERE repository=@r AND grid_id=@g AND avatar_id=@a ORDER BY created_utc DESC,snapshot_id DESC LIMIT 1";
        q.Parameters.AddWithValue("@r", repository);
        q.Parameters.AddWithValue("@g", grid.ToString("D"));
        q.Parameters.AddWithValue("@a", avatar.ToString("D"));
        await using var row = await q.ExecuteReaderAsync(ct);
        return await row.ReadAsync(ct) ? (row.GetString(0), row.GetString(1)) : null;
    }

    public async Task AddSnapshotAsync(SnapshotManifest m, string key, string fingerprint, CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        using var q = c.CreateCommand();
        q.CommandText = """
            INSERT INTO kittycat_snapshots_v1(repository,grid_id,avatar_id,snapshot_id,created_utc,fingerprint,object_key,asset_count,missing_count)
            VALUES(@r,@g,@a,@s,@t,@f,@key,@assets,@missing)
            """;
        q.Parameters.AddWithValue("@r", repository);
        q.Parameters.AddWithValue("@g", grid.ToString("D"));
        q.Parameters.AddWithValue("@a", m.Avatar.ToString("D"));
        q.Parameters.AddWithValue("@s", m.SnapshotId.ToString("D"));
        q.Parameters.AddWithValue("@t", m.Created.UtcDateTime);
        q.Parameters.AddWithValue("@f", fingerprint);
        q.Parameters.AddWithValue("@key", key);
        q.Parameters.AddWithValue("@assets", m.Assets.Count);
        q.Parameters.AddWithValue("@missing", m.Missing.Length);
        await q.ExecuteNonQueryAsync(ct);
    }

    private void Bind(MySqlCommand q, Guid id)
    {
        q.Parameters.AddWithValue("@r", repository);
        q.Parameters.AddWithValue("@g", grid.ToString("D"));
        q.Parameters.AddWithValue("@id", id.ToString("D"));
    }
}

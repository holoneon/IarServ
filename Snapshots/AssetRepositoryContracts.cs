namespace IarServ.Snapshots;

public interface IAssetIndex
{
    Task<IndexedAsset?> FindAsync(Guid id, CancellationToken ct);
    Task<bool> HasBlobAsync(string sha, int length, CancellationToken ct);
    Task AddBlobAsync(string sha, int length, CancellationToken ct);
    Task AddAssetAsync(IndexedAsset entry, CancellationToken ct);
}

public interface IAssetBlobStore
{
    Task<bool> EnsureAssetAsync(string sha, byte[] data, CancellationToken ct);
}

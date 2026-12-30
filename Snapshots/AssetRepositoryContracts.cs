namespace IarServ.Snapshots;

public interface IAssetIndex
{
    Task<IndexedAsset?> FindAsync(Guid id, CancellationToken ct);
    Task<BlobStorage?> FindBlobAsync(string sha, int length, CancellationToken ct);
    Task AddBlobAsync(string sha, int length, BlobStorage storage, CancellationToken ct);
    Task AddAssetAsync(IndexedAsset entry, CancellationToken ct);
}

public interface IAssetBlobStore
{
    Task<BlobWriteResult> EnsureAssetAsync(string sha, byte[] data, CancellationToken ct);
}

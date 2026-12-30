using IarServ.Archive;
using IarServ.Assets;

namespace IarServ.Snapshots;

public sealed class SnapshotWalker(IAssetIndex index, IAssetBlobStore b2, IAssetSource source, int concurrency)
{
    private readonly SemaphoreSlim[] _hashLocks = Enumerable.Range(0, 256).Select(_ => new SemaphoreSlim(1)).ToArray();
    private int _cached, _downloaded, _uploaded;
    private long _uploadedOriginalBytes, _uploadedStoredBytes;
    public int Cached => _cached;
    public int Downloaded => _downloaded;
    public int Uploaded => _uploaded;
    public long UploadedOriginalBytes => Interlocked.Read(ref _uploadedOriginalBytes);
    public long UploadedStoredBytes => Interlocked.Read(ref _uploadedStoredBytes);

    public async Task FillAsync(SnapshotManifest manifest, IEnumerable<Guid> roots, CancellationToken ct)
    {
        var queue = new Queue<Guid>();
        var seen = new HashSet<Guid>();
        var definite = new HashSet<Guid>();
        var notFound = new HashSet<Guid>();
        void Enqueue(Guid id, bool required)
        {
            if (id == Guid.Empty) return;
            if (required) definite.Add(id);
            if (seen.Add(id)) queue.Enqueue(id);
        }
        foreach (var id in roots) Enqueue(id, true);
        int checkedCount = 0;
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var batch = new List<Guid>(Math.Clamp(concurrency, 1, 16));
            while (batch.Count < Math.Clamp(concurrency, 1, 16) && queue.Count > 0) batch.Add(queue.Dequeue());
            var results = await Task.WhenAll(batch.Select(id => GetAsync(id, ct)));
            for (int i = 0; i < batch.Count; i++)
            {
                var record = results[i];
                if (record is null) notFound.Add(batch[i]);
                else
                {
                    manifest.Assets.Add(record.Asset);
                    if (record.Warning != null) manifest.Unparsed.Add(record.Asset.Id);
                    foreach (var id in record.Definite) Enqueue(id, true);
                    foreach (var id in record.Possible) Enqueue(id, false);
                }
                if (++checkedCount % 1000 == 0)
                    Console.WriteLine($"Checked {checkedCount}: cached={Cached}, downloaded={Downloaded}, uploaded={Uploaded}, queued={queue.Count}");
            }
        }
        // A UUID first encountered as a possible reference may later become required.
        manifest.Missing = notFound.Where(definite.Contains).Order().ToArray();
        manifest.Assets.Sort((x, y) => x.Id.CompareTo(y.Id));
        manifest.Unparsed.Sort();
    }

    private async Task<IndexedAsset?> GetAsync(Guid id, CancellationToken ct)
    {
        var indexed = await index.FindAsync(id, ct);
        if (indexed != null)
        {
            Interlocked.Increment(ref _cached);
            return indexed;
        }

        AssetData? asset;
        for (int attempt = 1; ; attempt++)
        {
            try { asset = await source.GetAsync(id, ct); break; }
            catch (Exception e) when (attempt < 3 && e is not OperationCanceledException)
            {
                Console.Error.WriteLine($"Asset {id} fetch failed, retry {attempt}: {e.Message}");
                await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), ct);
            }
        }
        if (asset is null) return null; // retry on the next snapshot
        if (asset.Id != id) throw new InvalidDataException($"Asset source returned wrong UUID for {id}.");
        Interlocked.Increment(ref _downloaded);
        var hash = B2Store.Hash(asset.Data);
        var definite = new HashSet<Guid>();
        var possible = new HashSet<Guid>();
        string? warning = null;
        try { UuidGatherer.Extract(asset, definite, possible); }
        catch (Exception e)
        {
            warning = e.Message;
            Console.Error.WriteLine($"Could not fully parse asset {id}: {warning}");
        }
        if (!ArchiveConstants.ASSET_TYPE_TO_EXTENSION.ContainsKey(asset.Type))
            warning = $"Unsupported IAR asset type {asset.Type}";

        // Different UUIDs may contain identical bytes. Only one uploader per hash
        // in the active worker. Database named lock serializes workers.
        var stripe = _hashLocks[Convert.ToByte(hash[..2], 16)];
        BlobStorage storage;
        await stripe.WaitAsync(ct);
        try
        {
            var existing = await index.FindBlobAsync(hash, asset.Data.Length, ct);
            if (existing is null)
            {
                var result = await b2.EnsureAssetAsync(hash, asset.Data, ct);
                storage = AssetCodec.Validate(result.Storage.Codec, result.Storage.StoredLength, asset.Data.Length);
                if (result.Uploaded)
                {
                    Interlocked.Increment(ref _uploaded);
                    Interlocked.Add(ref _uploadedOriginalBytes, asset.Data.Length);
                    Interlocked.Add(ref _uploadedStoredBytes, storage.StoredLength);
                }
                await index.AddBlobAsync(hash, asset.Data.Length, storage, ct);
            }
            else storage = existing;
        }
        finally { stripe.Release(); }
        var record = new IndexedAsset(new AssetReference(id, asset.Type, hash, asset.Data.Length)
            { Codec = storage.Codec, StoredLength = storage.StoredLength },
            definite.Where(x => x != Guid.Empty).Order().ToArray(),
            possible.Where(x => x != Guid.Empty && !definite.Contains(x)).Order().ToArray(), warning);
        await index.AddAssetAsync(record, ct);
        return record;
    }
}

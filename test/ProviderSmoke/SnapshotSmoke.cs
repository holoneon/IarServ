using System.Collections.Concurrent;
using System.Text;
using IarServ.Assets;
using IarServ.Data;
using IarServ.Snapshots;

internal static class SnapshotSmoke
{
    public static async Task RunAsync()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), texture = Guid.NewGuid(), missing = Guid.NewGuid();
        var wearable = Encoding.UTF8.GetBytes($"textures 2\n0 {texture:D}\n1 {missing:D}\n");
        var source = new Source(new Dictionary<Guid, AssetData>
        {
            [a] = new(a, AssetTypes.Clothing, wearable),
            [b] = new(b, AssetTypes.Clothing, wearable),
            [texture] = new(texture, AssetTypes.Texture, [1, 2, 3]),
        });
        var index = new Index();
        var blobs = new Blobs();
        var first = new SnapshotManifest();
        var walker = new SnapshotWalker(index, blobs, source, 2);
        await walker.FillAsync(first, [a, b], CancellationToken.None);
        Require(first.Assets.Count == 3 && first.Missing.SequenceEqual(new[] { missing }), "recursive dependencies/missing");
        Require(walker.Downloaded == 3 && walker.Uploaded == 2 && blobs.Payloads.Count == 2, "deduplicate identical content");
        int reads = source.Reads;
        var second = new SnapshotManifest();
        var again = new SnapshotWalker(index, blobs, source, 2);
        await again.FillAsync(second, [a, b], CancellationToken.None);
        Require(second.Assets.SequenceEqual(first.Assets) && second.Missing.SequenceEqual(first.Missing), "same snapshot closure");
        Require(again.Cached == 3 && again.Downloaded == 0 && again.Uploaded == 0 && source.Reads == reads + 1,
            "cached dependency traversal; only retry missing UUID");
        source.Assets[missing] = new(missing, AssetTypes.Texture, [4, 5]);
        var recovered = new SnapshotManifest();
        await new SnapshotWalker(index, blobs, source, 2).FillAsync(recovered, [a, b], CancellationToken.None);
        Require(recovered.Assets.Count == 4 && recovered.Missing.Length == 0, "previously missing asset recovered");
        Console.WriteLine("Snapshot smoke test passed.");
    }

    private static void Require(bool condition, string desc)
    {
        if (!condition) throw new InvalidOperationException("Snapshot smoke failed: " + desc);
    }

    private sealed class Source(Dictionary<Guid, AssetData> assets) : IAssetSource
    {
        private int _reads;
        public int Reads => _reads;
        public Dictionary<Guid, AssetData> Assets => assets;
        public Task<AssetData?> GetAsync(Guid id, CancellationToken ct)
        { Interlocked.Increment(ref _reads); return Task.FromResult(assets.GetValueOrDefault(id)); }
        public Task<bool> ExistsAsync(Guid id, CancellationToken ct) => Task.FromResult(assets.ContainsKey(id));
        public string Describe() => "test";
    }

    private sealed class Index : IAssetIndex
    {
        private readonly ConcurrentDictionary<Guid, IndexedAsset> _ids = new();
        private readonly ConcurrentDictionary<string, int> _hashes = new();
        public Task<IndexedAsset?> FindAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(_ids.GetValueOrDefault(id));
        public Task<bool> HasBlobAsync(string sha, int length, CancellationToken ct) =>
            Task.FromResult(_hashes.TryGetValue(sha, out var len) && len == length);
        public Task AddBlobAsync(string sha, int length, CancellationToken ct)
        { Require(_hashes.TryAdd(sha, length), "duplicate blob"); return Task.CompletedTask; }
        public Task AddAssetAsync(IndexedAsset entry, CancellationToken ct)
        { Require(_ids.TryAdd(entry.Asset.Id, entry), "duplicate asset UUID"); return Task.CompletedTask; }
    }

    private sealed class Blobs : IAssetBlobStore
    {
        public ConcurrentDictionary<string, byte[]> Payloads { get; } = new();
        public Task<bool> EnsureAssetAsync(string sha, byte[] data, CancellationToken ct) =>
            Task.FromResult(Payloads.TryAdd(sha, data));
    }
}

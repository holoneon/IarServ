using System.Collections.Concurrent;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using IarServ.Assets;
using IarServ.Data;
using IarServ.Snapshots;

internal static class SnapshotSmoke
{
    public static async Task RunAsync()
    {
        CheckCodecs();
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
        Require(walker.UploadedOriginalBytes == wearable.Length + 3 &&
            walker.UploadedStoredBytes == blobs.Payloads.Values.Sum(x => (long)x.Data.Length),
            "unique original and stored byte counts");
        foreach (var reference in first.Assets)
        {
            var stored = blobs.Payloads[reference.Sha256];
            Require(reference.Codec == stored.Storage.Codec && reference.StoredLength == stored.Data.Length,
                "recipe records actual codec and encoded length");
            Require(AssetCodec.DecodeAndVerify(stored.Data, reference.Codec, reference.Length, reference.Sha256)
                .SequenceEqual(source.Assets[reference.Id].Data), "recipe restores original bytes");
        }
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

    private static void CheckCodecs()
    {
        var original = Enumerable.Repeat((byte)'A', 32768).ToArray();
        string hash = Convert.ToHexStringLower(SHA256.HashData(original));
        var compressed = AssetCodec.Encode(original);
        Require(compressed.Storage.Codec == AssetCodec.Zstd && compressed.Data.Length < original.Length,
            "compressible payload selects zstd");
        Require(AssetCodec.DecodeAndVerify(compressed.Data, compressed.Storage.Codec, original.Length, hash)
            .SequenceEqual(original), "zstd round trip");
        byte[] tiny = [42];
        var raw = AssetCodec.Encode(tiny);
        Require(raw.Storage.Codec == AssetCodec.Raw && raw.Data.SequenceEqual(tiny),
            "raw stored when compression expands data");
        Require(AssetCodec.DecodeAndVerify(raw.Data, AssetCodec.Raw, 1,
            Convert.ToHexStringLower(SHA256.HashData(tiny))).SequenceEqual(tiny), "raw round trip");
        Require(AssetCodec.Validate(AssetCodec.Raw, null, 1).StoredLength == 1, "v1 raw fallback");
        var oldRecipe = JsonSerializer.Deserialize<AssetReference>(
            JsonSerializer.Serialize(new { Id = Guid.NewGuid(), Type = (sbyte)0, Sha256 = hash, Length = original.Length }))!;
        Require(oldRecipe.Codec == AssetCodec.Raw && oldRecipe.StoredLength is null, "legacy manifest deserializes");
        bool rejected = false;
        try { AssetCodec.DecodeAndVerify(compressed.Data, AssetCodec.Zstd, original.Length, new string('0', 64)); }
        catch (InvalidDataException) { rejected = true; }
        Require(rejected, "hash mismatch rejected");
        rejected = false;
        try { AssetCodec.DecodeAndVerify(compressed.Data, AssetCodec.Zstd, original.Length - 1, hash); }
        catch (Exception e) when (e is InvalidDataException or ZstdSharp.ZstdException) { rejected = true; }
        Require(rejected, "incorrect decompressed size rejected");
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
        private readonly ConcurrentDictionary<string, (int Length, BlobStorage Storage)> _hashes = new();
        public Task<IndexedAsset?> FindAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(_ids.GetValueOrDefault(id));
        public Task<BlobStorage?> FindBlobAsync(string sha, int length, CancellationToken ct) =>
            Task.FromResult(_hashes.TryGetValue(sha, out var blob) && blob.Length == length ? blob.Storage : null);
        public Task AddBlobAsync(string sha, int length, BlobStorage storage, CancellationToken ct)
        { Require(_hashes.TryAdd(sha, (length, storage)), "duplicate blob"); return Task.CompletedTask; }
        public Task AddAssetAsync(IndexedAsset entry, CancellationToken ct)
        { Require(_ids.TryAdd(entry.Asset.Id, entry), "duplicate asset UUID"); return Task.CompletedTask; }
    }

    private sealed class Blobs : IAssetBlobStore
    {
        public ConcurrentDictionary<string, (BlobStorage Storage, byte[] Data)> Payloads { get; } = new();
        public Task<BlobWriteResult> EnsureAssetAsync(string sha, byte[] data, CancellationToken ct)
        {
            var encoded = AssetCodec.Encode(data);
            bool uploaded = Payloads.TryAdd(sha, encoded);
            return Task.FromResult(new BlobWriteResult(Payloads[sha].Storage, uploaded));
        }
    }
}

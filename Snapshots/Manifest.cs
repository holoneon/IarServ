using System.Text;
using IarServ.Archive;
using IarServ.Data;

namespace IarServ.Snapshots;

// Format v2: all IAR entries (except assets), original inventory rows, immutable
// binary payload references, and explicit gaps. No dependency on MariaDB for restore.
public sealed record InventoryEntry(string Path, byte[] Data);
public sealed record AssetReference(Guid Id, sbyte Type, string Sha256, int Length)
{
    // Old v1 manifests omitted these properties and stored raw bytes.
    public string Codec { get; init; } = AssetCodec.Raw;
    public int? StoredLength { get; init; }
}
public sealed record BlobStorage(string Codec, int StoredLength);
public sealed record BlobWriteResult(BlobStorage Storage, bool Uploaded);
public sealed record IndexedAsset(AssetReference Asset, Guid[] Definite, Guid[] Possible, string? Warning);
public sealed class SnapshotManifest
{
    public int Version { get; init; } = 2;
    public Guid GridId { get; init; }
    public Guid Avatar { get; init; }
    public Guid SnapshotId { get; init; }
    public DateTimeOffset Created { get; init; }
    public InventoryFolder[] Folders { get; init; } = [];
    public InventoryItem[] Items { get; init; } = [];
    public List<InventoryEntry> Entries { get; init; } = [];
    public List<AssetReference> Assets { get; init; } = [];
    public Guid[] Missing { get; set; } = [];
    public List<Guid> Unparsed { get; init; } = [];
    public int UnreachableItems { get; init; }
}

internal sealed class EntryCapture : IArchiveEntryWriter
{
    public List<InventoryEntry> Entries { get; } = [];
    public void WriteDir(string path) => WriteFile(path.EndsWith('/') ? path : path + "/", Array.Empty<byte>());
    public void WriteFile(string path, string data) => WriteFile(path, Encoding.UTF8.GetBytes(data));
    public void WriteFile(string path, byte[] data) => Entries.Add(new(path, data));
    public void Close() { }
}

internal sealed class SnapshotProgress : IArchiveProgress
{
    public int Items { get; private set; }
    public void ItemSaved() => Items++;
    public void ItemFiltered() { }
    public void AssetSaved() { }
    public void AssetMissing(Guid id) { }
    public void Log(string message) => Console.WriteLine(message);
}

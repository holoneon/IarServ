using System.Formats.Tar;
using System.Xml.Linq;
using IarServ.Archive;
using IarServ.Assets;
using IarServ.Data;

var principal = Guid.NewGuid();
var rootId = Guid.NewGuid();
var creator = Guid.NewGuid();
var itemId = Guid.NewGuid();
var assetId = Guid.NewGuid();
var root = new InventoryFolder
{
    ID = rootId, Owner = principal, Name = InventoryFolder.ROOT_FOLDER_NAME,
};
var item = new InventoryItem
{
    ID = itemId, Owner = principal, Folder = rootId,
    Name = "Test", AssetID = assetId, AssetType = AssetTypes.Texture,
    InvType = AssetTypes.Texture, CreatorIdentification = creator.ToString(),
};
var asset = new AssetData(assetId, AssetTypes.Texture, new byte[] { 1, 2, 3 });
var source = new FakeInventorySource(principal, root, item, creator);
var assetSource = new FakeAssetSource(asset);
var progress = new Progress();
var archive = new InventoryArchiveWriteRequest(source, assetSource, principal,
    new ArchiveOptions(), progress, 1);

using var output = new MemoryStream();
await archive.ExecuteAsync(output, CancellationToken.None);
output.Position = 0;
using var reader = new TarReader(output);
var control = reader.GetNextEntry();
Require(control?.Name == "archive.xml", "control file is first");
var inv = reader.GetNextEntry();
Require(inv?.Name.StartsWith("inventory/") == true, "inventory follows");
var xml = XDocument.Load(inv!.DataStream!);
Require(xml.Root?.Element("ID")?.Value == itemId.ToString("D"), "item UUID preserved");
Require(xml.Root?.Element("CreatorUUID")?.Value == "ospa:n=Test Creator", "creator resolved");
Require(xml.Root?.Element("AssetID")?.Value == assetId.ToString("D"), "asset UUID preserved");
var entry = reader.GetNextEntry();
Require(entry?.Name.StartsWith("assets/" + assetId.ToString("D")) == true, "asset follows inventory");
using var payload = new MemoryStream();
entry!.DataStream!.CopyTo(payload);
Require(payload.ToArray().SequenceEqual(asset.Data), "asset bytes preserved");
Require(reader.GetNextEntry() is null, "no extra entries");
Require(progress.Items == 1 && progress.Assets == 1 && progress.Missing == 0, "progress counts");
Require(source.RootRequests == 1 && source.TreeRequests == 1 && source.CreatorRequests == 1,
    "archiver uses injected inventory provider");
var captureWriter = new CaptureWriter();
var captureProgress = new Progress();
var captureRequest = new InventoryArchiveWriteRequest(source, assetSource, principal,
    new ArchiveOptions { Creators = true }, captureProgress, 1);
var beforeCapture = assetSource.Reads;
var capturedTree = await captureRequest.CaptureInventoryAsync(captureWriter, CancellationToken.None);
Require(captureWriter.Entries.Count == 2 && captureWriter.Entries[0].Path == "archive.xml",
    "snapshot captures only control and inventory");
Require(assetSource.Reads == beforeCapture && capturedTree.AllItems.Single().ID == itemId,
    "snapshot inventory capture needs no asset fetching");
Console.WriteLine("Provider smoke test passed.");
await KittycatProviderSmoke.RunAsync();
await SnapshotSmoke.RunAsync();

static void Require(bool condition, string description)
{
    if (!condition) throw new InvalidOperationException("Failed: " + description);
}

sealed class FakeInventorySource(Guid principal, InventoryFolder root, InventoryItem item, Guid creator) : IInventorySource
{
    public int RootRequests { get; private set; }
    public int TreeRequests { get; private set; }
    public int CreatorRequests { get; private set; }
    public Task<InventoryFolder?> GetRootFolderAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RootRequests++;
        if (id != principal) throw new InvalidOperationException("Unexpected principal");
        return Task.FromResult<InventoryFolder?>(root);
    }
    public Task<InventoryTree> LoadTreeAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        TreeRequests++;
        if (id != principal) throw new InvalidOperationException("Unexpected principal");
        return Task.FromResult(InventoryTree.FromRows(new[] { root }, new[] { item }));
    }
    public Task<UserAccount?> GetUserAccountAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CreatorRequests++;
        return Task.FromResult<UserAccount?>(id == creator
            ? new UserAccount { PrincipalID = creator, FirstName = "Test", LastName = "Creator" }
            : null);
    }
}

sealed class FakeAssetSource(AssetData asset) : IAssetSource
{
    public int Reads { get; private set; }
    public Task<AssetData?> GetAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Reads++;
        return Task.FromResult<AssetData?>(id == asset.Id ? asset : null);
    }
    public Task<bool> ExistsAsync(Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(id == asset.Id);
    }
    public string Describe() => "in-memory test assets";
}

sealed class Progress : IArchiveProgress
{
    public int Items { get; private set; }
    public int Assets { get; private set; }
    public int Missing { get; private set; }
    public void ItemSaved() => Items++;
    public void ItemFiltered() { }
    public void AssetSaved() => Assets++;
    public void AssetMissing(Guid id) => Missing++;
    public void Log(string message) { }
}

sealed class CaptureWriter : IArchiveEntryWriter
{
    public List<(string Path, byte[] Data)> Entries { get; } = new();
    public void WriteDir(string path) => WriteFile(path, Array.Empty<byte>());
    public void WriteFile(string path, string data) => WriteFile(path, System.Text.Encoding.UTF8.GetBytes(data));
    public void WriteFile(string path, byte[] data) => Entries.Add((path, data));
    public void Close() { }
}

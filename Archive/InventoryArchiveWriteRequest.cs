using System.Xml;
using IarServ.Assets;
using IarServ.Data;

namespace IarServ.Archive;

/// <summary>Options from "save iar" that make sense for a service.</summary>
public sealed class ArchiveOptions
{
    /// <summary>Inventory path; "/" = whole inventory (contents of My Inventory). Trailing "/*" = folder contents only.</summary>
    public string Path { get; set; } = "/";
    public bool NoAssets { get; set; }
    public bool SkipBadAssets { get; set; }
    /// <summary>--perm: any of C, T, M. Items lacking those current permissions are skipped.</summary>
    public string? Perm { get; set; }
    /// <summary>-c / --creators: keep foreign creator data.</summary>
    public bool Creators { get; set; }
    /// <summary>-e / --exclude: item names or UUIDs.</summary>
    public List<string> Exclude { get; set; } = new();
    /// <summary>-f / --excludefolder: folder names or UUIDs.</summary>
    public List<string> ExcludeFolders { get; set; } = new();
}

/// <summary>Progress sink the job record implements.</summary>
public interface IArchiveProgress
{
    void ItemSaved();
    void ItemFiltered();
    void AssetSaved();
    void AssetMissing(Guid id);
    void Log(string message);
}

/// <summary>
/// Standalone port of OpenSim.Region.CoreModules.Avatar.Inventory.Archiver.InventoryArchiveWriteRequest.
///
/// Same archive layout and ordering the loader insists on: archive.xml, then every inventory/ entry,
/// then every assets/ entry. Differences from the region module:
///  - inventory comes from the Robust tables, loaded once into memory;
///  - assets are fetched once each, in parallel batches, and written as they arrive, with references
///    followed breadth-first (OpenSim fetches every asset twice: once to gather, once to write);
///  - unresolvable references are collected in a "missing" list instead of only being logged.
/// </summary>
public sealed class InventoryArchiveWriteRequest
{
    private const string STAR_WILDCARD = "*";

    private readonly IInventorySource _inventory;
    private readonly IAssetSource _assets;
    private readonly Guid _principal;
    private readonly ArchiveOptions _options;
    private readonly IArchiveProgress _progress;
    private readonly int _fetchConcurrency;

    private IArchiveEntryWriter _writer = null!;
    private InventoryTree _tree = null!;
    private readonly Dictionary<Guid, UserAccount?> _users = new();

    // asset gathering state
    private readonly Queue<Guid> _queue = new();
    private readonly HashSet<Guid> _seen = new();            // queued or processed
    private readonly HashSet<Guid> _definite = new();        // refs that must exist
    private readonly HashSet<Guid> _possibleNotFound = new(); // possible refs that were absent
    private readonly HashSet<Guid> _missing = new();

    public int AssetsWritten { get; private set; }
    public int PossibleNotAssets => _possibleNotFound.Count;

    public InventoryArchiveWriteRequest(IInventorySource inventory, IAssetSource assets, Guid principal,
        ArchiveOptions options, IArchiveProgress progress, int fetchConcurrency)
    {
        _inventory = inventory;
        _assets = assets;
        _principal = principal;
        _options = options;
        _progress = progress;
        _fetchConcurrency = Math.Max(1, fetchConcurrency);
    }

    public async Task ExecuteAsync(Stream saveStream, CancellationToken ct)
    {
        _writer = new TarArchiveWriter(saveStream);
        bool saveAssets = !_options.NoAssets || _options.SkipBadAssets;
        await WriteInventoryAsync(saveAssets, ct, false);
        if (saveAssets)
        {
            _progress.Log($"Items reference {_queue.Count} assets directly; following references");
            await GatherAndWriteAssetsAsync(ct);
            _progress.Log($"Wrote {AssetsWritten} assets, {_missing.Count} missing, {_possibleNotFound.Count} possible references were not assets");
        }
        else
            _progress.Log("Not saving assets (noassets)");
        _writer.Close();
    }

    // Only inventory/control entries and root asset IDs; no source assets are fetched.
    public async Task<InventoryTree> CaptureInventoryAsync(IArchiveEntryWriter writer, CancellationToken ct)
    {
        if (_options.SkipBadAssets || _options.NoAssets)
            throw new InvalidOperationException("Snapshot requires full inventory.");
        _writer = writer;
        await WriteInventoryAsync(true, ct, true);
        _writer.Close();
        return _tree;
    }

    private async Task WriteInventoryAsync(bool saveAssets, CancellationToken ct, bool snapshot)
    {
        string? filter = string.IsNullOrWhiteSpace(_options.Perm) ? null : _options.Perm.ToUpperInvariant();

        // Ordinary IAR mode retains its existing provider contract. Snapshot mode
        // selects the root from the same inventory read as the manifest's rows.
        var rootFolder = snapshot ? null : await _inventory.GetRootFolderAsync(_principal, ct);
        _tree = await _inventory.LoadTreeAsync(_principal, ct);
        if (snapshot)
        {
            var roots = _tree.GetFolders(Guid.Empty);
            rootFolder = roots.FirstOrDefault(f => f.Name == InventoryFolder.ROOT_FOLDER_NAME) ?? roots.FirstOrDefault();
        }
        if (rootFolder is null)
            throw new InventoryArchiverException($"No inventory root folder for avatar {_principal}");
        _progress.Log($"Loaded inventory: {_tree.FolderCount} folders, {_tree.ItemCount} items");

        // ---- path resolution, as in Execute() ----
        string invPath = _options.Path ?? "/";
        bool saveFolderContentsOnly = false;
        string[] components = invPath.Split(InventoryArchiveUtils.PATH_DELIMITER, StringSplitOptions.RemoveEmptyEntries);
        int maxComponentIndex = components.Length - 1;

        if (maxComponentIndex >= 0 && components[maxComponentIndex] == STAR_WILDCARD)
        {
            saveFolderContentsOnly = true;
            maxComponentIndex--;
        }
        else if (maxComponentIndex == -1)
        {
            // "/" means the contents of My Inventory, not the root folder itself.
            saveFolderContentsOnly = true;
        }

        invPath = string.Join(InventoryArchiveUtils.PATH_DELIMITER, components.Take(maxComponentIndex + 1));

        InventoryFolder? inventoryFolder = null;
        InventoryItem? inventoryItem = null;
        if (invPath.Length == 0)
            inventoryFolder = rootFolder;
        else
        {
            var candidates = InventoryArchiveUtils.FindFoldersByPath(_tree, rootFolder, invPath);
            if (candidates.Count > 0) inventoryFolder = candidates[0];
        }

        if (inventoryFolder is null)
            inventoryItem = InventoryArchiveUtils.FindItemByPath(_tree, rootFolder, invPath);

        if (inventoryFolder is null && inventoryItem is null)
            throw new InventoryArchiverException($"Aborted save.  Could not find inventory path {invPath}");

        // Control file must be first.
        _writer.WriteFile(ArchiveConstants.CONTROL_FILE_PATH, CreateControlFile(saveAssets));

        if (inventoryFolder is not null)
        {
            _progress.Log($"Saving folder {inventoryFolder.Name} {inventoryFolder.ID} at {(invPath.Length == 0 ? "/" : invPath)}");
            await SaveInvFolderAsync(inventoryFolder, ArchiveConstants.INVENTORY_PATH, !saveFolderContentsOnly, saveAssets, filter, ct);
        }
        else
        {
            _progress.Log($"Saving item {inventoryItem!.Name} {inventoryItem.ID} at {invPath}");
            await SaveInvItemAsync(inventoryItem, ArchiveConstants.INVENTORY_PATH, saveAssets, filter, ct);
        }

    }

    // ---------------------------------------------------------------- inventory

    private async Task SaveInvFolderAsync(InventoryFolder folder, string path, bool saveThisFolderItself,
        bool saveAssets, string? filter, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (Matches(_options.ExcludeFolders, folder.Name, folder.ID))
        {
            _progress.Log($"Skipping folder {folder.Name} at {path}");
            return;
        }

        if (saveThisFolderItself)
        {
            path += InventoryArchiveUtils.CreateArchiveFolderName(folder);
            _writer.WriteDir(path); // record empty folders too
        }

        foreach (var child in _tree.GetFolders(folder.ID))
            await SaveInvFolderAsync(child, path, true, saveAssets, filter, ct);

        foreach (var item in _tree.GetItems(folder.ID))
            await SaveInvItemAsync(item, path, saveAssets, filter, ct);
    }

    private async Task SaveInvItemAsync(InventoryItem item, string path, bool saveAssets, string? filter, CancellationToken ct)
    {
        if (Matches(_options.Exclude, item.Name, item.ID))
        {
            _progress.ItemFiltered();
            return;
        }

        if (!CanUserArchiveObject(item, filter))
        {
            _progress.Log($"Insufficient permissions, skipping item {item.Name} {item.ID} at {path}");
            _progress.ItemFiltered();
            return;
        }

        sbyte assetType = (sbyte)item.AssetType;

        // Links point at item ids, not assets.
        if (saveAssets && assetType != AssetTypes.Link && assetType != AssetTypes.LinkFolder && item.AssetID != Guid.Empty)
        {
            if (_options.SkipBadAssets)
            {
                var asset = await _assets.GetAsync(item.AssetID, ct);
                if (asset is null || asset.Data.Length == 0)
                {
                    _progress.Log($"{(asset is null ? "missing" : "empty")} asset {item.AssetID} on item {item.Name} ({item.ID}) - item skipped");
                    _missing.Add(item.AssetID);
                    _progress.AssetMissing(item.AssetID);
                    _progress.ItemFiltered();
                    return;
                }
            }
            EnqueueDefinite(item.AssetID);
        }

        var creator = item.CreatorIdAsUuid;
        if (creator != Guid.Empty && !_users.ContainsKey(creator))
            _users[creator] = await _inventory.GetUserAccountAsync(creator, ct);

        _writer.WriteFile(path + InventoryArchiveUtils.CreateArchiveItemName(item),
            UserInventoryItemSerializer.Serialize(item, _options, id => _users.GetValueOrDefault(id)));
        _progress.ItemSaved();
    }

    private static bool CanUserArchiveObject(InventoryItem item, string? filter)
    {
        if (filter is null) return true;
        bool canCopy = (item.CurrentPermissions & PermissionMask.Copy) != 0;
        bool canTransfer = (item.CurrentPermissions & PermissionMask.Transfer) != 0;
        bool canMod = (item.CurrentPermissions & PermissionMask.Modify) != 0;
        if (filter.Contains('C') && !canCopy) return false;
        if (filter.Contains('T') && !canTransfer) return false;
        if (filter.Contains('M') && !canMod) return false;
        return true;
    }

    private static bool Matches(List<string> list, string name, Guid id) =>
        list.Count > 0 && (list.Contains(name) || list.Contains(id.ToString("D")));

    // ---------------------------------------------------------------- assets

    private void EnqueueDefinite(Guid id)
    {
        if (id == Guid.Empty) return;
        _definite.Add(id);
        if (_seen.Add(id)) _queue.Enqueue(id);
        else if (_possibleNotFound.Remove(id)) MarkMissing(id); // seen earlier as "possible" and absent
    }

    private void EnqueuePossible(Guid id)
    {
        if (id == Guid.Empty) return;
        if (_seen.Add(id)) _queue.Enqueue(id);
    }

    private void MarkMissing(Guid id)
    {
        if (_missing.Add(id)) _progress.AssetMissing(id);
    }

    private async Task GatherAndWriteAssetsAsync(CancellationToken ct)
    {
        int batchSize = _fetchConcurrency * 4;
        using var gate = new SemaphoreSlim(_fetchConcurrency);
        var defs = new List<Guid>();
        var poss = new List<Guid>();

        while (_queue.Count > 0)
        {
            var batch = new List<Guid>(batchSize);
            while (batch.Count < batchSize && _queue.Count > 0) batch.Add(_queue.Dequeue());

            var fetches = batch.Select(async id =>
            {
                await gate.WaitAsync(ct);
                try { return (id, asset: await FetchWithRetryAsync(id, ct)); }
                finally { gate.Release(); }
            }).ToList();
            var results = await Task.WhenAll(fetches);

            // Write sequentially in batch order (tar is a single stream).
            foreach (var (id, asset) in results)
            {
                if (asset is null)
                {
                    if (_definite.Contains(id)) MarkMissing(id);
                    else _possibleNotFound.Add(id);
                    continue;
                }

                WriteAsset(asset);

                defs.Clear(); poss.Clear();
                try { UuidGatherer.Extract(asset, defs, poss); }
                catch (Exception e) { _progress.Log($"Could not parse asset {id} (type {asset.Type}): {e.Message}"); }
                foreach (var d in defs) EnqueueDefinite(d);
                foreach (var p in poss) EnqueuePossible(p);
            }
        }
    }

    private async Task<AssetData?> FetchWithRetryAsync(Guid id, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return await _assets.GetAsync(id, ct); }
            catch (Exception e) when (attempt < 3 && e is not OperationCanceledException)
            {
                _progress.Log($"Asset {id} fetch failed (attempt {attempt}): {e.Message}");
                await Task.Delay(500 * attempt, ct);
            }
        }
    }

    /// <summary>AssetsArchiver.WriteData: assets/{uuid}{extension}.</summary>
    private void WriteAsset(AssetData asset)
    {
        if (!ArchiveConstants.ASSET_TYPE_TO_EXTENSION.TryGetValue(asset.Type, out var ext))
        {
            _progress.Log($"Unrecognized asset type {asset.Type} with uuid {asset.Id}. This asset will be saved but not reloaded");
            ext = "";
        }
        _writer.WriteFile(ArchiveConstants.ASSETS_PATH + asset.Id.ToString("D") + ext, asset.Data);
        AssetsWritten++;
        _progress.AssetSaved();
    }

    // ---------------------------------------------------------------- control file

    /// <summary>Version 0.3 (no --home), same as OpenSim's default.</summary>
    private static string CreateControlFile(bool saveAssets)
    {
        var sw = new StringWriter();
        using (var xtw = XmlWriter.Create(sw, new XmlWriterSettings { Indent = true }))
        {
            xtw.WriteStartDocument();
            xtw.WriteStartElement("archive");
            xtw.WriteAttributeString("major_version", "0");
            xtw.WriteAttributeString("minor_version", "3");
            xtw.WriteElementString("assets_included", saveAssets ? "True" : "False");
            xtw.WriteEndElement();
        }
        return sw.ToString();
    }
}

public sealed class InventoryArchiverException : Exception
{
    public InventoryArchiverException(string message) : base(message) { }
}

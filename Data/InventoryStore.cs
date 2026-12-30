using System.Data.Common;

namespace IarServ.Data;

/// <summary>
/// Reads the Robust XInventory tables (inventoryfolders / inventoryitems) and UserAccounts
/// directly. Stands in for IInventoryService + IUserAccountService in the region-side code.
/// </summary>
public sealed class InventoryStore : IInventorySource
{
    private readonly Db _db;
    public InventoryStore(Db db) => _db = db;

    /// <summary>Same selection rule as XInventoryService.GetRootFolder.</summary>
    public async Task<InventoryFolder?> GetRootFolderAsync(Guid principalId, CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT {FolderCols} FROM {_db.Q("inventoryfolders")} " +
            $"WHERE {_db.Q("agentID")} = @a AND {_db.Q("parentFolderID")} = @p";
        await _db.AddUuidAsync(cmd, "@a", principalId, "inventoryfolders", "agentID", ct);
        await _db.AddUuidAsync(cmd, "@p", Guid.Empty, "inventoryfolders", "parentFolderID", ct);

        var roots = new List<InventoryFolder>();
        using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) roots.Add(ReadFolder(r));

        if (roots.Count == 0) return null;
        return roots.FirstOrDefault(f => f.Name == InventoryFolder.ROOT_FOLDER_NAME) ?? roots[0];
    }

    /// <summary>
    /// Loads every folder and item owned by the principal in two queries and indexes them by parent.
    /// Much cheaper than OpenSim's per-folder GetFolderContent round trips on large inventories.
    /// </summary>
    public async Task<InventoryTree> LoadTreeAsync(Guid principalId, CancellationToken ct)
    {
        var tree = new InventoryTree();
        await using var conn = await _db.OpenAsync(ct);

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT {FolderCols} FROM {_db.Q("inventoryfolders")} WHERE {_db.Q("agentID")} = @a";
            await _db.AddUuidAsync(cmd, "@a", principalId, "inventoryfolders", "agentID", ct);
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) tree.AddFolder(ReadFolder(r));
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT {ItemCols} FROM {_db.Q("inventoryitems")} WHERE {_db.Q("avatarID")} = @a";
            await _db.AddUuidAsync(cmd, "@a", principalId, "inventoryitems", "avatarID", ct);
            using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) tree.AddItem(ReadItem(r));
        }

        tree.Sort();
        return tree;
    }

    public async Task<UserAccount?> GetUserAccountAsync(Guid principalId, CancellationToken ct)
    {
        await using var conn = await _db.OpenAsync(ct);
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"SELECT {_db.Q("PrincipalID")}, {_db.Q("FirstName")}, {_db.Q("LastName")} " +
            $"FROM {_db.Q("UserAccounts")} WHERE {_db.Q("PrincipalID")} = @p";
        await _db.AddUuidAsync(cmd, "@p", principalId, "UserAccounts", "PrincipalID", ct);
        using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new UserAccount
        {
            PrincipalID = Db.G(r.GetValue(0)),
            FirstName = Db.S(r.GetValue(1)),
            LastName = Db.S(r.GetValue(2)),
        };
    }

    private string FolderCols => string.Join(", ", new[]
        { "folderID", "agentID", "parentFolderID", "folderName", "type", "version" }.Select(_db.Q));

    private string ItemCols => string.Join(", ", new[]
    {
        "inventoryID", "assetID", "assetType", "invType", "parentFolderID", "avatarID",
        "inventoryName", "inventoryDescription", "inventoryNextPermissions", "inventoryCurrentPermissions",
        "inventoryBasePermissions", "inventoryEveryOnePermissions", "inventoryGroupPermissions",
        "salePrice", "saleType", "creationDate", "groupID", "groupOwned", "flags", "creatorID"
    }.Select(_db.Q));

    private static InventoryFolder ReadFolder(DbDataReader r) => new()
    {
        ID = Db.G(r.GetValue(0)),
        Owner = Db.G(r.GetValue(1)),
        ParentID = Db.G(r.GetValue(2)),
        Name = Db.S(r.GetValue(3)),
        Type = (short)Db.I(r.GetValue(4)),
        Version = Db.I(r.GetValue(5)),
    };

    private static InventoryItem ReadItem(DbDataReader r) => new()
    {
        ID = Db.G(r.GetValue(0)),
        AssetID = Db.G(r.GetValue(1)),
        AssetType = Db.I(r.GetValue(2)),
        InvType = Db.I(r.GetValue(3)),
        Folder = Db.G(r.GetValue(4)),
        Owner = Db.G(r.GetValue(5)),
        Name = Db.S(r.GetValue(6)),
        Description = Db.S(r.GetValue(7)),
        NextPermissions = Db.U(r.GetValue(8)),
        CurrentPermissions = Db.U(r.GetValue(9)),
        BasePermissions = Db.U(r.GetValue(10)),
        EveryOnePermissions = Db.U(r.GetValue(11)),
        GroupPermissions = Db.U(r.GetValue(12)),
        SalePrice = Db.I(r.GetValue(13)),
        SaleType = (byte)Db.I(r.GetValue(14)),
        CreationDate = Db.I(r.GetValue(15)),
        GroupID = Db.G(r.GetValue(16)),
        GroupOwned = Db.B(r.GetValue(17)),
        Flags = Db.U(r.GetValue(18)),
        CreatorIdentification = Db.S(r.GetValue(19)),
    };
}

/// <summary>In-memory view of one user's inventory; answers GetFolderContent without DB round trips.</summary>
public sealed class InventoryTree
{
    private readonly Dictionary<Guid, List<InventoryFolder>> _childFolders = new();
    private readonly Dictionary<Guid, List<InventoryItem>> _childItems = new();
    private static readonly List<InventoryFolder> NoFolders = new();
    private static readonly List<InventoryItem> NoItems = new();

    public IEnumerable<InventoryFolder> AllFolders => _childFolders.Values.SelectMany(x => x);
    public IEnumerable<InventoryItem> AllItems => _childItems.Values.SelectMany(x => x);

    public int FolderCount { get; private set; }
    public int ItemCount { get; private set; }

    /// <summary>Create a sorted tree from rows supplied by a non-SQL provider.</summary>
    public static InventoryTree FromRows(IEnumerable<InventoryFolder> folders, IEnumerable<InventoryItem> items)
    {
        var tree = new InventoryTree();
        foreach (var folder in folders) tree.AddFolder(folder);
        foreach (var item in items) tree.AddItem(item);
        tree.Sort();
        return tree;
    }

    internal void AddFolder(InventoryFolder f)
    {
        if (!_childFolders.TryGetValue(f.ParentID, out var list)) _childFolders[f.ParentID] = list = new();
        list.Add(f);
        FolderCount++;
    }

    internal void AddItem(InventoryItem i)
    {
        if (!_childItems.TryGetValue(i.Folder, out var list)) _childItems[i.Folder] = list = new();
        list.Add(i);
        ItemCount++;
    }

    internal void Sort()
    {
        foreach (var l in _childFolders.Values) l.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        foreach (var l in _childItems.Values) l.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
    }

    public IReadOnlyList<InventoryFolder> GetFolders(Guid parent) =>
        _childFolders.TryGetValue(parent, out var l) ? l : NoFolders;

    public IReadOnlyList<InventoryItem> GetItems(Guid parent) =>
        _childItems.TryGetValue(parent, out var l) ? l : NoItems;
}

namespace IarServ.Data;

/// <summary>Inventory and creator records supplied by the remote read-only PHP shim.</summary>
public sealed class KittycatInventorySource(KittycatClient client) : IInventorySource
{
    public async Task<InventoryFolder?> GetRootFolderAsync(Guid principalId, CancellationToken ct)
    {
        var folder = await client.ReadAsync<InventoryFolder>("root", principalId, ct);
        if (folder is not null && (folder.Owner != principalId || folder.ID == Guid.Empty ||
                                   folder.ParentID != Guid.Empty))
            throw new InvalidDataException("Kittycat returned an invalid inventory root.");
        return folder;
    }

    public async Task<InventoryTree> LoadTreeAsync(Guid principalId, CancellationToken ct)
    {
        var snapshot = await client.ReadAsync<Snapshot>("inventory", principalId, ct)
            ?? throw new InvalidDataException("Kittycat inventory is missing.");
        if (snapshot.Avatar != principalId || snapshot.Folders is null || snapshot.Items is null)
            throw new InvalidDataException("Kittycat returned an invalid inventory snapshot.");
        var folderIds = new HashSet<Guid>();
        var itemIds = new HashSet<Guid>();
        foreach (var folder in snapshot.Folders)
            if (folder is null || folder.Owner != principalId || folder.ID == Guid.Empty ||
                !folderIds.Add(folder.ID))
                throw new InvalidDataException("Kittycat returned an invalid or duplicate folder.");
        foreach (var item in snapshot.Items)
            if (item is null || item.Owner != principalId || item.ID == Guid.Empty ||
                !itemIds.Add(item.ID))
                throw new InvalidDataException("Kittycat returned an invalid or duplicate item.");
        if (!snapshot.Folders.Any(f => f.ParentID == Guid.Empty))
            throw new InvalidDataException("Kittycat snapshot contains no inventory root.");
        // Prevent recursion through a malformed reachable folder graph.
        var parents = snapshot.Folders.ToDictionary(f => f.ID, f => f.ParentID);
        var visited = new HashSet<Guid>();
        foreach (var folder in snapshot.Folders)
        {
            var chain = new HashSet<Guid>();
            var id = folder.ID;
            while (id != Guid.Empty && !visited.Contains(id) && parents.TryGetValue(id, out var parent))
            {
                if (!chain.Add(id)) throw new InvalidDataException("Kittycat returned a folder cycle.");
                id = parent;
            }
            visited.UnionWith(chain);
        }
        return InventoryTree.FromRows(snapshot.Folders, snapshot.Items.Select(i => i.ToItem()));
    }

    public async Task<UserAccount?> GetUserAccountAsync(Guid principalId, CancellationToken ct)
    {
        var account = await client.ReadAsync<UserAccount>("creator", principalId, ct);
        if (account is not null && account.PrincipalID != principalId)
            throw new InvalidDataException("Kittycat returned the wrong creator.");
        return account;
    }

    private sealed class Snapshot
    {
        public Snapshot() { }
        public Guid Avatar { get; init; }
        public InventoryFolder[]? Folders { get; init; }
        public WireItem[]? Items { get; init; }
    }

    // CreatorIdentification is a setter-only property on InventoryItem. Use a wire DTO
    // explicitly rather than relying on JSON handling of that property.
    private sealed class WireItem
    {
        public WireItem() { }
        public Guid ID { get; init; }
        public Guid AssetID { get; init; }
        public int AssetType { get; init; }
        public int InvType { get; init; }
        public Guid Folder { get; init; }
        public Guid Owner { get; init; }
        public string Name { get; init; } = "";
        public string Description { get; init; } = "";
        public uint NextPermissions { get; init; }
        public uint CurrentPermissions { get; init; }
        public uint BasePermissions { get; init; }
        public uint EveryOnePermissions { get; init; }
        public uint GroupPermissions { get; init; }
        public int SalePrice { get; init; }
        public byte SaleType { get; init; }
        public int CreationDate { get; init; }
        public Guid GroupID { get; init; }
        public bool GroupOwned { get; init; }
        public uint Flags { get; init; }
        public string CreatorIdentification { get; init; } = "";

        public InventoryItem ToItem() => new()
        {
            ID = ID, AssetID = AssetID, AssetType = AssetType, InvType = InvType,
            Folder = Folder, Owner = Owner, Name = Name, Description = Description,
            NextPermissions = NextPermissions, CurrentPermissions = CurrentPermissions,
            BasePermissions = BasePermissions, EveryOnePermissions = EveryOnePermissions,
            GroupPermissions = GroupPermissions, SalePrice = SalePrice, SaleType = SaleType,
            CreationDate = CreationDate, GroupID = GroupID, GroupOwned = GroupOwned,
            Flags = Flags, CreatorIdentification = CreatorIdentification
        };
    }
}

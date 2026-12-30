namespace IarServ.Data;

/// <summary>Port of the bits of OpenSim's InventoryFolderBase the archiver needs.</summary>
public sealed class InventoryFolder
{
    public const string ROOT_FOLDER_NAME = "My Inventory";

    public Guid ID { get; init; }
    public Guid Owner { get; init; }
    public Guid ParentID { get; init; }
    public string Name { get; init; } = "";
    public short Type { get; init; }
    public int Version { get; init; }
}

/// <summary>Port of the bits of OpenSim's InventoryItemBase the archiver needs.</summary>
public sealed class InventoryItem
{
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

    /// <summary>
    /// CreatorId as OpenSim splits it out of the creatorID column, which holds
    /// either "uuid" or (for HG content) "uuid;homeurl;name".
    /// </summary>
    public string CreatorId { get; private set; } = "";
    public string CreatorData { get; private set; } = "";

    public Guid CreatorIdAsUuid => Guid.TryParse(CreatorId, out var g) ? g : Guid.Empty;

    /// <summary>Mirror of InventoryItemBase.CreatorIdentification setter.</summary>
    public string CreatorIdentification
    {
        get => string.IsNullOrEmpty(CreatorData) ? CreatorId : CreatorId + ";" + CreatorData;
        init
        {
            if (string.IsNullOrEmpty(value)) { CreatorId = Guid.Empty.ToString(); return; }
            string[] parts = value.Split(';');
            CreatorId = parts[0];
            if (parts.Length > 1)
                CreatorData = parts.Length > 2 ? parts[1] + ";" + parts[2] : parts[1];
        }
    }
}

public sealed class UserAccount
{
    public Guid PrincipalID { get; init; }
    public string FirstName { get; init; } = "";
    public string LastName { get; init; } = "";
}

/// <summary>OpenSim/LibOMV asset type codes used by the archiver.</summary>
public static class AssetTypes
{
    public const sbyte Unknown = -1;
    public const sbyte OSMaterial = -2;   // OpenSimAssetType.Material (legacy materials)
    public const sbyte Texture = 0;
    public const sbyte Sound = 1;
    public const sbyte CallingCard = 2;
    public const sbyte Landmark = 3;
    public const sbyte Clothing = 5;
    public const sbyte Object = 6;
    public const sbyte Notecard = 7;
    public const sbyte Folder = 8;
    public const sbyte LSLText = 10;
    public const sbyte LSLBytecode = 11;
    public const sbyte TextureTGA = 12;
    public const sbyte Bodypart = 13;
    public const sbyte SoundWAV = 17;
    public const sbyte ImageTGA = 18;
    public const sbyte ImageJPEG = 19;
    public const sbyte Animation = 20;
    public const sbyte Gesture = 21;
    public const sbyte Simstate = 22;
    public const sbyte Link = 24;
    public const sbyte LinkFolder = 25;
    public const sbyte Mesh = 49;
    public const sbyte Settings = 56;
    public const sbyte Material = 57;
}

/// <summary>OpenSim.Framework.PermissionMask subset.</summary>
public static class PermissionMask
{
    public const uint Transfer = 1 << 13;
    public const uint Modify = 1 << 14;
    public const uint Copy = 1 << 15;
}

using IarServ.Data;

namespace IarServ.Archive;

/// <summary>Subset of OpenSim.Framework.Serialization.ArchiveConstants used when writing IARs.</summary>
public static class ArchiveConstants
{
    public const string CONTROL_FILE_PATH = "archive.xml";
    public const string ASSETS_PATH = "assets/";
    public const string INVENTORY_PATH = "inventory/";
    public const string ASSET_EXTENSION_SEPARATOR = "_";
    public const string INVENTORY_NODE_NAME_COMPONENT_SEPARATOR = "__";

    public static readonly IReadOnlyDictionary<sbyte, string> ASSET_TYPE_TO_EXTENSION = new Dictionary<sbyte, string>
    {
        [AssetTypes.Animation] = "_animation.bvh",
        [AssetTypes.Bodypart] = "_bodypart.txt",
        [AssetTypes.CallingCard] = "_callingcard.txt",
        [AssetTypes.Clothing] = "_clothing.txt",
        [AssetTypes.Folder] = "_folder.txt",
        [AssetTypes.Gesture] = "_gesture.txt",
        [AssetTypes.ImageJPEG] = "_image.jpg",
        [AssetTypes.ImageTGA] = "_image.tga",
        [AssetTypes.Landmark] = "_landmark.txt",
        [AssetTypes.LSLBytecode] = "_bytecode.lso",
        [AssetTypes.LSLText] = "_script.lsl",
        [AssetTypes.Mesh] = "_mesh.llmesh",
        [AssetTypes.Notecard] = "_notecard.txt",
        [AssetTypes.Object] = "_object.xml",
        [AssetTypes.Simstate] = "_simstate.bin",
        [AssetTypes.Sound] = "_sound.ogg",
        [AssetTypes.SoundWAV] = "_sound.wav",
        [AssetTypes.Texture] = "_texture.jp2",
        [AssetTypes.TextureTGA] = "_texture.tga",
        [AssetTypes.OSMaterial] = "_material.xml",
        [AssetTypes.Settings] = "_settings.bin",
        [AssetTypes.Material] = "_material.bin",
    };
}

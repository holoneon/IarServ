using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using IarServ.Assets;
using IarServ.Data;

namespace IarServ.Archive;

/// <summary>
/// Reference extraction from OpenSim's UuidGatherer, reworked to run without a Scene.
///
/// Returns two kinds of references from an asset:
///   definite - the format says this is an asset id (wearable textures, prim textures, task inventory,
///              sculpt/mesh, sounds, notecard embedded items). Not found => reported as missing.
///   possible - a UUID found by scanning text (scripts, gestures, notecard bodies, LLSD settings/materials).
///              Not found => silently ignored, the same as OpenSim's possibleNotAssetCount.
/// </summary>
public static partial class UuidGatherer
{
    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex UuidRegex();

    public static void Extract(AssetData asset, ICollection<Guid> definite, ICollection<Guid> possible)
    {
        switch (asset.Type)
        {
            case AssetTypes.Bodypart:
            case AssetTypes.Clothing:
                WearableTextures(Text(asset.Data), definite);
                break;
            case AssetTypes.Object:
                ObjectReferences(asset.Data, definite, possible);
                break;
            case AssetTypes.Notecard:
                NotecardReferences(Text(asset.Data), definite, possible);
                break;
            case AssetTypes.Gesture:
            case AssetTypes.LSLText:
            case AssetTypes.Settings:
            case AssetTypes.Material:
            case AssetTypes.OSMaterial:
                ScanText(Text(asset.Data), possible);
                break;
            // Textures, sounds, animations, meshes, landmarks, calling cards, bytecode: no references.
        }
    }

    private static string Text(byte[] d) => Encoding.UTF8.GetString(d);

    private static void ScanText(string text, ICollection<Guid> into)
    {
        foreach (Match m in UuidRegex().Matches(text))
            if (Guid.TryParse(m.Value, out var g) && g != Guid.Empty) into.Add(g);
    }

    // ---- wearables: "textures N" followed by N lines of "<index> <uuid>" ----
    private static void WearableTextures(string text, ICollection<Guid> into)
    {
        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string l = lines[i].Trim();
            if (!l.StartsWith("textures ", StringComparison.Ordinal)) continue;
            if (!int.TryParse(l[9..].Trim(), out int n)) continue;
            for (int j = 1; j <= n && i + j < lines.Length; j++)
            {
                string[] parts = lines[i + j].Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && Guid.TryParse(parts[1], out var g) && g != Guid.Empty) into.Add(g);
            }
            break;
        }
    }

    // ---- notecards: embedded inventory "asset_id <uuid>" is definite; body text is scanned ----
    private static void NotecardReferences(string text, ICollection<Guid> definite, ICollection<Guid> possible)
    {
        int bodyStart = text.IndexOf("Text length ", StringComparison.Ordinal);
        string header = bodyStart >= 0 ? text[..bodyStart] : "";
        string body = bodyStart >= 0 ? text[bodyStart..] : text;

        foreach (string raw in header.Split('\n'))
        {
            string l = raw.Trim();
            if (!l.StartsWith("asset_id", StringComparison.Ordinal)) continue;
            string v = l[8..].Trim();
            if (Guid.TryParse(v, out var g) && g != Guid.Empty) definite.Add(g);
        }
        ScanText(body, possible);
    }

    // ---- objects: walk SceneObjectGroup / CoalescedObject XML ----
    private static readonly HashSet<string> UuidHolders = new(StringComparer.Ordinal)
    {
        "SoundID", "CollisionSound", "SculptTexture", "ProjectionTextureUUID"
    };

    private static void ObjectReferences(byte[] data, ICollection<Guid> definite, ICollection<Guid> possible)
    {
        var stack = new List<string>();
        Guid taskAsset = Guid.Empty;
        int taskType = AssetTypes.Unknown;

        try
        {
            // OpenSim serialises objects through a StringWriter, so the declaration says utf-16 while the
            // stored bytes are UTF-8. Decode first and parse from a string so the declaration is ignored.
            string xml = Encoding.UTF8.GetString(data).TrimStart('﻿');
            using var xr = XmlReader.Create(new StringReader(xml),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, IgnoreComments = true });
            while (xr.Read())
            {
                switch (xr.NodeType)
                {
                    case XmlNodeType.Element:
                        if (xr.LocalName == "TaskInventoryItem") { taskAsset = Guid.Empty; taskType = AssetTypes.Unknown; }
                        if (!xr.IsEmptyElement) stack.Add(xr.LocalName);
                        break;

                    case XmlNodeType.EndElement:
                        if (xr.LocalName == "TaskInventoryItem" && taskAsset != Guid.Empty
                            && taskType != AssetTypes.Link && taskType != AssetTypes.LinkFolder)
                            definite.Add(taskAsset);
                        if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                        break;

                    case XmlNodeType.Text:
                    case XmlNodeType.CDATA:
                        HandleObjectText(stack, xr.Value, definite, possible, ref taskAsset, ref taskType);
                        break;
                }
            }
        }
        catch (Exception e) when (e is XmlException or FormatException)
        {
            // Malformed object XML: fall back to a text scan so nothing is silently dropped.
            ScanText(Encoding.UTF8.GetString(data), possible);
        }
    }

    private static void HandleObjectText(List<string> stack, string value, ICollection<Guid> definite,
        ICollection<Guid> possible, ref Guid taskAsset, ref int taskType)
    {
        if (stack.Count == 0) return;
        string el = stack[^1];
        string parent = stack.Count > 1 ? stack[^2] : "";
        string v = value.Trim();
        if (v.Length == 0) return;

        bool inTask = stack.Contains("TaskInventoryItem");
        if (inTask)
        {
            // <AssetID><UUID>..</UUID></AssetID> and <Type>n</Type> directly under TaskInventoryItem
            if ((el == "AssetID" || parent == "AssetID") && Guid.TryParse(v, out var a)) { taskAsset = a; return; }
            if (el == "Type" && parent == "TaskInventoryItem" && int.TryParse(v, out int t)) { taskType = t; return; }
            return;
        }

        switch (el)
        {
            case "TextureEntry":
                TextureEntryTextures(Convert.FromBase64String(v), definite);
                return;
            case "ExtraParams":
                ExtraParamsReferences(Convert.FromBase64String(v), definite);
                return;
            case "ParticleSystem":
                ParticleTexture(Convert.FromBase64String(v), definite);
                return;
            case "MatOvrd":
                // GLTF material overrides: JSON fragments containing texture ids.
                ScanText(Encoding.Latin1.GetString(Convert.FromBase64String(v)), possible);
                return;
            case "DynAttrs":
                // Legacy materials (OpenSim.Materials NormMap/SpecMap) live in this LLSD blob.
                ScanText(v, possible);
                return;
        }

        if (UuidHolders.Contains(el) || UuidHolders.Contains(parent))
        {
            if (Guid.TryParse(v, out var g) && g != Guid.Empty) definite.Add(g);
            return;
        }

        if (stack.Contains("DynAttrs")) ScanText(v, possible);
    }

    private static Guid ReadUuid(ReadOnlySpan<byte> b) => new(b[..16], bigEndian: true);

    /// <summary>LibOMV TextureEntry: default texture, then (face bitfield, uuid) pairs until a zero bitfield.</summary>
    internal static void TextureEntryTextures(byte[] te, ICollection<Guid> into)
    {
        if (te.Length < 16) return;
        AddNonZero(ReadUuid(te), into);
        int pos = 16;
        while (pos < te.Length)
        {
            ulong bits = 0;
            byte b;
            do
            {
                b = te[pos++];
                bits = (bits << 7) | (uint)(b & 0x7F);
            } while ((b & 0x80) != 0 && pos < te.Length);

            if (bits == 0 || pos + 16 > te.Length) break;
            AddNonZero(ReadUuid(te.AsSpan(pos)), into);
            pos += 16;
        }
    }

    /// <summary>PrimitiveBaseShape.ExtraParams: sculpt/mesh (0x30), projector (0x40), GLTF render materials (0x80).</summary>
    internal static void ExtraParamsReferences(byte[] ep, ICollection<Guid> into)
    {
        if (ep.Length < 1) return;
        int count = ep[0], pos = 1;
        for (int k = 0; k < count && pos + 6 <= ep.Length; k++)
        {
            ushort type = BinaryPrimitives.ReadUInt16LittleEndian(ep.AsSpan(pos));
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(ep.AsSpan(pos + 2));
            pos += 6;
            if (size < 0 || pos + size > ep.Length) break;
            var seg = ep.AsSpan(pos, size);
            switch (type)
            {
                case 0x30: // sculpt / mesh
                case 0x40: // light image (projector)
                    if (seg.Length >= 16) AddNonZero(ReadUuid(seg), into);
                    break;
                case 0x80: // render material: count, then (te_index, uuid)
                    if (seg.Length >= 1)
                    {
                        int n = seg[0];
                        for (int j = 0; j < n && 1 + j * 17 + 17 <= seg.Length; j++)
                            AddNonZero(ReadUuid(seg[(2 + j * 17)..]), into);
                    }
                    break;
            }
            pos += size;
        }
    }

    /// <summary>LibOMV ParticleSystem: texture id at byte 36 of the 68-byte system block.</summary>
    internal static void ParticleTexture(byte[] ps, ICollection<Guid> into)
    {
        const int SysDataSize = 68, LegacySize = 86, TexOffset = 36;
        int start;
        if (ps.Length == LegacySize) start = 0;
        else if (ps.Length > LegacySize && BinaryPrimitives.ReadInt32LittleEndian(ps) == SysDataSize) start = 4;
        else return;
        if (start + TexOffset + 16 <= ps.Length) AddNonZero(ReadUuid(ps.AsSpan(start + TexOffset)), into);
    }

    private static void AddNonZero(Guid g, ICollection<Guid> into)
    {
        if (g != Guid.Empty) into.Add(g);
    }
}

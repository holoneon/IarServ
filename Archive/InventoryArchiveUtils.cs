using System.Text;
using IarServ.Data;

namespace IarServ.Archive;

/// <summary>
/// Port of OpenSim's InventoryArchiveUtils, working against an in-memory InventoryTree
/// instead of IInventoryService. Path rules (escaping, first-match on duplicate names) are unchanged.
/// </summary>
public static class InventoryArchiveUtils
{
    public const char ESCAPE_CHARACTER = '\\';
    public const char PATH_DELIMITER = '/';

    public static List<InventoryFolder> FindFoldersByPath(InventoryTree tree, InventoryFolder startFolder, string path)
    {
        var found = new List<InventoryFolder>();
        if (path.Length == 0) { found.Add(startFolder); return found; }

        path = path.Trim();
        if (path == PATH_DELIMITER.ToString()) { found.Add(startFolder); return found; }

        path = path.TrimStart(PATH_DELIMITER);
        string[] components = SplitEscapedPath(path);
        components[0] = UnescapePath(components[0]);

        foreach (var folder in tree.GetFolders(startFolder.ID))
        {
            if (folder.Name == components[0])
            {
                if (components.Length > 1)
                    found.AddRange(FindFoldersByPath(tree, folder, components[1]));
                else
                    found.Add(folder);
            }
        }
        return found;
    }

    public static InventoryItem? FindItemByPath(InventoryTree tree, InventoryFolder startFolder, string path)
    {
        var items = FindItemsByPath(tree, startFolder, path);
        return items.Count != 0 ? items[0] : null;
    }

    public static List<InventoryItem> FindItemsByPath(InventoryTree tree, InventoryFolder startFolder, string path)
    {
        var found = new List<InventoryItem>();
        path = path.TrimStart(PATH_DELIMITER);
        string[] components = SplitEscapedPath(path);
        components[0] = UnescapePath(components[0]);

        if (components.Length == 1)
        {
            foreach (var item in tree.GetItems(startFolder.ID))
                if (item.Name == components[0]) found.Add(item);
        }
        else
        {
            foreach (var folder in tree.GetFolders(startFolder.ID))
                if (folder.Name == components[0])
                    found.AddRange(FindItemsByPath(tree, folder, components[1]));
        }
        return found;
    }

    public static string[] SplitEscapedPath(string path)
    {
        bool singleEscapeChar = false;
        for (int i = 0; i < path.Length; i++)
        {
            if (path[i] == ESCAPE_CHARACTER && !singleEscapeChar)
                singleEscapeChar = true;
            else
            {
                if (PATH_DELIMITER == path[i] && !singleEscapeChar)
                    return new[] { path.Remove(i), path[(i + 1)..] };
                singleEscapeChar = false;
            }
        }
        return new[] { path };
    }

    public static string UnescapePath(string path)
    {
        var sb = new StringBuilder();
        bool singleEscapeChar = false;
        for (int i = 0; i < path.Length; i++)
        {
            singleEscapeChar = path[i] == ESCAPE_CHARACTER && !singleEscapeChar;
            if (singleEscapeChar)
            {
                if (PATH_DELIMITER == path[i]) sb.Append(PATH_DELIMITER);
            }
            else sb.Append(path[i]);
        }
        return sb.ToString();
    }

    /// <summary>Only &amp; and / are escaped, so archive paths stay filesystem-safe.</summary>
    public static string EscapeArchivePath(string path) => path.Replace("&", "&amp;").Replace("/", "&#47;");

    public static string CreateArchiveFolderName(InventoryFolder f) =>
        $"{EscapeArchivePath(f.Name)}{ArchiveConstants.INVENTORY_NODE_NAME_COMPONENT_SEPARATOR}{f.ID:D}/";

    public static string CreateArchiveItemName(InventoryItem i) =>
        $"{EscapeArchivePath(i.Name)}{ArchiveConstants.INVENTORY_NODE_NAME_COMPONENT_SEPARATOR}{i.ID:D}.xml";
}

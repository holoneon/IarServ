using System.Text;
using System.Xml;
using IarServ.Data;

namespace IarServ.Archive;

/// <summary>
/// Port of OpenSim.Framework.Serialization.External.UserInventoryItemSerializer.Serialize
/// plus OspResolver.MakeOspa. Element order and value formatting match OpenSim so the
/// result loads with "load iar".
/// </summary>
public static class UserInventoryItemSerializer
{
    public static byte[] Serialize(InventoryItem item, ArchiveOptions options, Func<Guid, UserAccount?> lookupUser)
    {
        using var ms = new MemoryStream();
        var settings = new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(false) };
        using (var w = XmlWriter.Create(ms, settings))
        {
            w.WriteStartDocument();
            w.WriteStartElement("InventoryItem");

            w.WriteElementString("Name", item.Name);
            w.WriteElementString("ID", item.ID.ToString("D"));
            w.WriteElementString("InvType", item.InvType.ToString());
            w.WriteElementString("CreatorUUID", MakeOspa(item.CreatorIdAsUuid, lookupUser));
            w.WriteElementString("CreationDate", item.CreationDate.ToString());
            w.WriteElementString("Owner", item.Owner.ToString("D"));
            w.WriteElementString("Description", item.Description);
            w.WriteElementString("AssetType", item.AssetType.ToString());
            w.WriteElementString("AssetID", item.AssetID.ToString("D"));
            w.WriteElementString("SaleType", item.SaleType.ToString());
            w.WriteElementString("SalePrice", item.SalePrice.ToString());
            w.WriteElementString("BasePermissions", item.BasePermissions.ToString());
            w.WriteElementString("CurrentPermissions", item.CurrentPermissions.ToString());
            w.WriteElementString("EveryOnePermissions", item.EveryOnePermissions.ToString());
            w.WriteElementString("NextPermissions", item.NextPermissions.ToString());
            w.WriteElementString("Flags", item.Flags.ToString());
            w.WriteElementString("GroupID", item.GroupID.ToString("D"));
            w.WriteElementString("GroupOwned", item.GroupOwned ? "True" : "False");

            // -c / --creators: keep foreign (HG) creator information.
            if (options.Creators && !string.IsNullOrEmpty(item.CreatorData))
                w.WriteElementString("CreatorData", item.CreatorData);

            w.WriteEndElement();
            w.WriteEndDocument();
        }
        return ms.ToArray();
    }

    /// <summary>OspResolver.MakeOspa: "ospa:n=First Last" when the creator is local, else the bare UUID.</summary>
    public static string MakeOspa(Guid userId, Func<Guid, UserAccount?> lookupUser)
    {
        var account = userId == Guid.Empty ? null : lookupUser(userId);
        return account is null ? userId.ToString("D") : $"ospa:n={account.FirstName} {account.LastName}";
    }
}

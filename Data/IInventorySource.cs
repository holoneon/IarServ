namespace IarServ.Data;

/// <summary>
/// Read-only inventory and creator lookup contract used by the archiver.
/// Implementations must return only the requested principal's inventory.
/// User-account lookup is limited to the creator metadata needed by the archive.
/// </summary>
public interface IInventorySource
{
    Task<InventoryFolder?> GetRootFolderAsync(Guid principalId, CancellationToken ct);
    Task<InventoryTree> LoadTreeAsync(Guid principalId, CancellationToken ct);
    Task<UserAccount?> GetUserAccountAsync(Guid principalId, CancellationToken ct);
}

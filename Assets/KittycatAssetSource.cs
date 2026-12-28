using System.Net;
using IarServ.Data;

namespace IarServ.Assets;

/// <summary>Fetches assets from the same enrolled grid's private ROBUST asset service via its PHP shim.</summary>
public sealed class KittycatAssetSource(KittycatClient client) : IAssetSource
{
    public async Task<AssetData?> GetAsync(Guid id, CancellationToken ct)
    {
        using var response = await client.GetAsync("asset", id, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return RobustHttpAssetSource.ParseAssetBase(id, stream)
            ?? throw new InvalidDataException("Kittycat returned an invalid asset response.");
    }

    public async Task<bool> ExistsAsync(Guid id, CancellationToken ct)
    {
        using var response = await client.GetAsync("asset-exists", id, ct);
        return response.StatusCode != HttpStatusCode.NotFound;
    }

    public string Describe() => "Kittycat HTTPS asset proxy";
}

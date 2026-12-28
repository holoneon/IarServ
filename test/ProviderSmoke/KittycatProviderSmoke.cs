using System.Net;
using System.Text;
using System.Text.Json;
using IarServ;
using IarServ.Assets;
using IarServ.Data;

internal static class KittycatProviderSmoke
{
    public static async Task RunAsync()
    {
        var avatar = Guid.NewGuid();
        var root = Guid.NewGuid();
        var item = Guid.NewGuid();
        var creator = Guid.NewGuid();
        var asset = Guid.NewGuid();
        var denied = Guid.NewGuid();
        var key = new string('a', 64);
        var folder = new { id = root, owner = avatar, parentId = Guid.Empty, name = "My Inventory", type = 8, version = 1 };
        var row = new
        {
            id = item, assetId = asset, assetType = 0, invType = 0, folder = root,
            owner = avatar, name = "Remote", currentPermissions = uint.MaxValue,
            creatorIdentification = creator.ToString() + ";http://grid.example;Remote Creator"
        };
        using var http = new HttpClient(new FakeHandler(request =>
        {
            Require(request.Headers.GetValues("X-Kittycat-Key").Single() == key, "API key header");
            Require(request.RequestUri?.Scheme == "https", "HTTPS");
            var query = request.RequestUri!.Query;
            if (query.Contains(denied.ToString("D")))
                return Reply(HttpStatusCode.Forbidden, "{}");
            if (query.Contains("op=root&"))
                return Json(folder);
            if (query.Contains("op=inventory&"))
                return Json(new { avatar, folders = new[] { folder }, items = new[] { row } });
            if (query.Contains("op=creator&"))
                return Json(new { principalId = creator, firstName = "Remote", lastName = "Creator" });
            if (query.Contains("op=asset-exists&"))
                return Reply(HttpStatusCode.NoContent, "");
            if (query.Contains("op=asset&"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<AssetBase><Type>0</Type><Data>AQID</Data></AssetBase>",
                        Encoding.UTF8, "application/xml")
                };
            return Reply(HttpStatusCode.NotFound, "{}");
        }));
        var client = new KittycatClient(http, new KittycatOptions
        {
            Url = "https://grid.example/kittycat.php", ApiKey = key
        });
        var inv = new KittycatInventorySource(client);
        var assets = new KittycatAssetSource(client);
        var ct = CancellationToken.None;
        Require((await inv.GetRootFolderAsync(avatar, ct))?.ID == root, "root round trip");
        var tree = await inv.LoadTreeAsync(avatar, ct);
        var saved = tree.GetItems(root).Single();
        Require(saved.ID == item && saved.AssetID == asset && saved.CurrentPermissions == uint.MaxValue &&
                saved.CreatorIdAsUuid == creator && saved.CreatorData == "http://grid.example;Remote Creator",
                "inventory and creator metadata preserved");
        Require((await inv.GetUserAccountAsync(creator, ct))?.FirstName == "Remote", "creator lookup");
        var got = await assets.GetAsync(asset, ct);
        Require(got is not null && got.Type == 0 && got.Data.SequenceEqual(new byte[] { 1, 2, 3 }),
            "asset bytes preserved");
        Require(await assets.ExistsAsync(asset, ct), "asset existence");
        try
        {
            await assets.GetAsync(denied, ct);
            throw new InvalidOperationException("Expected a denied request to throw.");
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Forbidden) { }
        try
        {
            _ = new KittycatClient(http, new KittycatOptions { Url = "http://grid.example/kittycat.php", ApiKey = key });
            throw new Exception("Expected plaintext HTTP to be rejected.");
        }
        catch (InvalidOperationException) { }
        Console.WriteLine("Kittycat remote provider smoke test passed.");
    }

    private static HttpResponseMessage Json(object value) => Reply(HttpStatusCode.OK, JsonSerializer.Serialize(value));
    private static HttpResponseMessage Reply(HttpStatusCode code, string body) => new(code)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Kittycat smoke test failed: " + message);
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(reply(request));
        }
    }
}

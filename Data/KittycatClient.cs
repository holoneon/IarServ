using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace IarServ.Data;

/// <summary>One configured grid per worker. No credentials in URLs or redirects.</summary>
public sealed class KittycatClient
{
    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly string _key;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public KittycatClient(HttpClient http, KittycatOptions options)
    {
        if (!Uri.TryCreate(options.Url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException("Kittycat.Url must be an absolute HTTPS endpoint without a query, fragment or credentials.");
        if (options.ApiKey.Length != 64 || !options.ApiKey.All(Uri.IsHexDigit))
            throw new InvalidOperationException("Kittycat.ApiKey must be a 64-character hexadecimal secret.");
        _endpoint = uri;
        _key = options.ApiKey;
        _http = http;
    }

    public async Task<HttpResponseMessage> GetAsync(string operation, Guid id, CancellationToken ct)
    {
        var uri = new UriBuilder(_endpoint)
        {
            Query = "op=" + Uri.EscapeDataString(operation) + "&id=" + id.ToString("D")
        }.Uri;
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Add("X-Kittycat-Key", _key);
        var response = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound || response.IsSuccessStatusCode)
            return response;
        var status = response.StatusCode;
        response.Dispose();
        throw new HttpRequestException($"Kittycat {operation} failed (HTTP {(int)status}).", null, status);
    }

    public async Task<T?> ReadAsync<T>(string operation, Guid id, CancellationToken ct) where T : class
    {
        using var response = await GetAsync(operation, id, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct)
            ?? throw new InvalidDataException($"Kittycat returned an empty {operation} response.");
    }
}

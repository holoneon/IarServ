using System.Net;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace IarServ.Snapshots;

internal sealed class B2Store : IDisposable, IAssetBlobStore
{
    private readonly AmazonS3Client _s3;
    private readonly string _bucket;
    public string Repository { get; }

    public B2Store(SnapshotOptions o)
    {
        if (!Uri.TryCreate(o.Endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.Port != 443 || uri.AbsolutePath != "/" ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !uri.Host.Equals("s3." + o.Region + ".backblazeb2.com", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(o.Bucket) || string.IsNullOrWhiteSpace(o.AccessKey) ||
            string.IsNullOrWhiteSpace(o.SecretKey))
            throw new InvalidOperationException("Snapshots requires a private B2 bucket, HTTPS B2 S3 endpoint, matching region and application key.");
        _bucket = o.Bucket;
        Repository = Hash(System.Text.Encoding.UTF8.GetBytes(uri.Host.ToLowerInvariant() + "/" + _bucket));
        _s3 = new AmazonS3Client(o.AccessKey, o.SecretKey, new AmazonS3Config
        {
            ServiceURL = uri.GetLeftPart(UriPartial.Authority),
            AuthenticationRegion = o.Region,
            ForcePathStyle = true,
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        });
    }

    public static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    public static string AssetKey(string hash)
    {
        if (hash.Length != 64 || !hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new InvalidDataException("Invalid SHA-256 in asset reference.");
        return $"kittycat/v1/assets/sha256/{hash[..2]}/{hash}";
    }

    // Keep one stable object key per original SHA-256, independent of codec.
    // A crash after PUT and before SQL can be recovered from B2 metadata.
    public async Task<BlobWriteResult> EnsureAssetAsync(string hash, byte[] data, CancellationToken ct)
    {
        if (data.Length > AssetCodec.MaxAssetBytes) throw new InvalidDataException("Asset exceeds the supported size limit.");
        var key = AssetKey(hash);
        try
        {
            using var existing = await _s3.GetObjectAsync(new GetObjectRequest
                { BucketName = _bucket, Key = key }, ct);
            var codecKey = existing.Metadata.Keys.FirstOrDefault(k =>
                k.Equals("kittycat-codec", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("x-amz-meta-kittycat-codec", StringComparison.OrdinalIgnoreCase));
            string codec = codecKey is null ? AssetCodec.Raw : existing.Metadata[codecKey];
            using var memory = new MemoryStream();
            var buffer = new byte[65536];
            int n;
            while ((n = await existing.ResponseStream.ReadAsync(buffer.AsMemory(), ct)) != 0)
            {
                if (memory.Length + n > data.Length)
                    throw new InvalidDataException("Existing B2 asset exceeds expected size.");
                memory.Write(buffer, 0, n);
            }
            byte[] stored = memory.ToArray();
            _ = AssetCodec.DecodeAndVerify(stored, codec, data.Length, hash);
            return new(new(codec, stored.Length), false);
        }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            var encoded = AssetCodec.Encode(data);
            await PutAsync(key, encoded.Data, encoded.Storage.Codec == AssetCodec.Zstd
                ? "application/zstd" : "application/octet-stream", ct, encoded.Storage.Codec);
            return new(encoded.Storage, true);
        }
    }

    public async Task PutAsync(string key, byte[] data, string contentType, CancellationToken ct, string? codec = null)
    {
        using var input = new MemoryStream(data, writable: false);
        var request = new PutObjectRequest
        {
            BucketName = _bucket, Key = key, InputStream = input,
            ContentType = contentType, UseChunkEncoding = false,
            AutoCloseStream = false,
        };
        // Signed payload, HTTPS and SDK integrity checks remain enabled.
        request.Metadata.Add("sha256", Hash(data));
        if (codec != null) request.Metadata.Add("kittycat-codec", codec);
        await _s3.PutObjectAsync(request, ct);
    }

    public async Task<byte[]> ReadAssetAsync(AssetReference asset, CancellationToken ct)
    {
        var storage = AssetCodec.Validate(asset.Codec, asset.StoredLength, asset.Length);
        using var response = await _s3.GetObjectAsync(new GetObjectRequest
            { BucketName = _bucket, Key = AssetKey(asset.Sha256) }, ct);
        var bytes = new byte[storage.StoredLength];
        await response.ResponseStream.ReadExactlyAsync(bytes, ct);
        var extra = new byte[1];
        if (await response.ResponseStream.ReadAsync(extra.AsMemory(), ct) != 0)
            throw new InvalidDataException($"B2 asset {asset.Id} failed stored length verification.");
        return AssetCodec.DecodeAndVerify(bytes, storage.Codec, asset.Length, asset.Sha256);
    }

    public async Task<bool> HasManifestAsync(string key, CancellationToken ct)
    {
        try { _ = await ReadManifestAsync(key, ct); return true; }
        catch (AmazonS3Exception e) when (e.StatusCode == HttpStatusCode.NotFound) { return false; }
    }

    public async Task<byte[]> ReadManifestAsync(string key, CancellationToken ct)
    {
        using var response = await _s3.GetObjectAsync(new GetObjectRequest
            { BucketName = _bucket, Key = key }, ct);
        using var memory = new MemoryStream();
        var buffer = new byte[65536];
        int n;
        while ((n = await response.ResponseStream.ReadAsync(buffer.AsMemory(), ct)) != 0)
        {
            if (memory.Length + n > 256L * 1024 * 1024)
                throw new InvalidDataException("Snapshot manifest exceeds 256 MiB compressed.");
            memory.Write(buffer, 0, n);
        }
        var bytes = memory.ToArray();
        // Manifest names include their SHA256; always verify before decoding.
        var expected = key.Split('/')[^1].Split('.')[0];
        if (Hash(bytes) != expected) throw new InvalidDataException("Manifest SHA-256 mismatch.");
        return bytes;
    }
    public void Dispose() => _s3.Dispose();
}

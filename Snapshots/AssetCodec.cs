using System.Security.Cryptography;
using ZstdSharp;

namespace IarServ.Snapshots;

/// <summary>A single immutable raw payload, optionally represented as a standard Zstandard frame.</summary>
public static class AssetCodec
{
    public const string Raw = "raw";
    public const string Zstd = "zstd";
    public const int MaxAssetBytes = 128 * 1024 * 1024;
    public const int CompressionLevel = 3;

    public static (BlobStorage Storage, byte[] Data) Encode(byte[] raw)
    {
        if (raw.Length > MaxAssetBytes) throw new InvalidDataException("Asset exceeds the supported size limit.");
        if (raw.Length == 0) return (new BlobStorage(Raw, 0), raw);
        using var compressor = new Compressor(CompressionLevel);
        var compressed = compressor.Wrap(raw);
        // Compression choice is based on actual byte size, not the asset type.
        return compressed.Length < raw.Length
            ? (new BlobStorage(Zstd, compressed.Length), compressed.ToArray())
            : (new BlobStorage(Raw, raw.Length), raw);
    }

    public static BlobStorage Validate(string codec, int? storedLength, int originalLength)
    {
        if (originalLength < 0 || originalLength > MaxAssetBytes)
            throw new InvalidDataException("Invalid original asset length.");
        if (codec == Raw)
        {
            if (storedLength is not null && storedLength != originalLength)
                throw new InvalidDataException("Invalid raw asset length.");
            return new(Raw, originalLength);
        }
        if (codec == Zstd && storedLength is int n && n > 0 && n < originalLength)
            return new(Zstd, n);
        throw new InvalidDataException("Invalid asset compression or stored length.");
    }

    public static byte[] DecodeAndVerify(byte[] stored, string codec, int originalLength, string originalSha256)
    {
        var storage = Validate(codec, stored.Length, originalLength);
        byte[] raw;
        if (storage.Codec == Raw) raw = stored;
        else
        {
            // Allocate only the exact bounded length in the recipe; never trust
            // a frame's advertised decompressed size to allocate memory.
            raw = new byte[originalLength];
            using var decompressor = new Decompressor();
            if (decompressor.Unwrap(stored.AsSpan(), raw.AsSpan()) != originalLength)
                throw new InvalidDataException("Zstandard asset decompressed to an unexpected size.");
        }
        if (Convert.ToHexStringLower(SHA256.HashData(raw)) != originalSha256)
            throw new InvalidDataException("Asset SHA-256 mismatch after decoding.");
        return raw;
    }
}

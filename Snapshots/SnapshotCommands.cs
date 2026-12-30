using System.IO.Compression;
using System.Text.Json;
using IarServ.Archive;
using IarServ.Assets;
using IarServ.Data;

namespace IarServ.Snapshots;

internal static class SnapshotCommands
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<int> BackupAsync(IarServOptions options, string[] args, IInventorySource inventory, IAssetSource assets)
    {
        if (args.Length != 2 || !Guid.TryParse(args[1], out var avatar) || avatar == Guid.Empty)
        {
            Console.Error.WriteLine("Usage: snapshot AVATAR_UUID");
            return 2;
        }
        return await WithCancellationAsync(async ct =>
        {
            var o = options.Snapshots;
            if (!Guid.TryParse(o.GridId, out var grid) || grid == Guid.Empty)
                throw new InvalidOperationException("Snapshots.GridId must be a stable, nonzero grid UUID.");
            if (string.IsNullOrWhiteSpace(o.ConnectionString))
                throw new InvalidOperationException("Snapshots.ConnectionString is required.");
            using var b2 = new B2Store(o);
            var index = new AssetIndex(o.ConnectionString, b2.Repository, grid);
            await using var writerLock = await index.LockAsync(ct);
            try
            {
                var capture = new EntryCapture();
                var progress = new SnapshotProgress();
                var timestamp = DateTimeOffset.UtcNow;
                var request = new InventoryArchiveWriteRequest(inventory, assets, avatar,
                    new ArchiveOptions { Creators = true }, progress, 1);
                var tree = await request.CaptureInventoryAsync(capture, ct);
                var manifest = new SnapshotManifest
                {
                    GridId = grid, Avatar = avatar, SnapshotId = Guid.NewGuid(), Created = timestamp,
                    Folders = tree.AllFolders.OrderBy(f => f.ID).ToArray(),
                    Items = tree.AllItems.OrderBy(i => i.ID).ToArray(),
                    Entries = capture.Entries,
                    UnreachableItems = tree.ItemCount - progress.Items,
                };
                // Include even orphaned inventory rows' payloads in the durable manifest;
                // existing IAR traversal can only export items reachable from the root.
                var roots = manifest.Items
                    .Where(i => i.AssetType != AssetTypes.Link && i.AssetType != AssetTypes.LinkFolder)
                    .Select(i => i.AssetID);
                var walk = new SnapshotWalker(index, b2, assets, Math.Clamp(options.AssetFetchConcurrency, 1, 16));
                await walk.FillAsync(manifest, roots, ct);

                // Fingerprint the full snapshot's meaningful contents, excluding timestamp/ID.
                // Sorting paths makes duplicate-name folder/item ordering irrelevant.
                var fingerprint = B2Store.Hash(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    manifest.Version, manifest.GridId, manifest.Avatar, manifest.Folders, manifest.Items,
                    entries = manifest.Entries.OrderBy(e => e.Path, StringComparer.Ordinal),
                    manifest.Assets, manifest.Missing, manifest.Unparsed, manifest.UnreachableItems,
                }, Json));
                var latest = await index.LatestAsync(avatar, ct);
                if (latest is { } previous && previous.Fingerprint == fingerprint)
                {
                    // Ensure the published manifest still exists and has the expected hash.
                    // This verifies the small compressed manifest, never previously stored asset content.
                    if (await b2.HasManifestAsync(previous.Key, ct))
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new
                        {
                            state = "unchanged", manifest = previous.Key, items = manifest.Items.Length,
                            assets = manifest.Assets.Count, cached = walk.Cached, downloaded = walk.Downloaded,
                            uploaded = walk.Uploaded, uploadedOriginalBytes = walk.UploadedOriginalBytes,
                            uploadedStoredBytes = walk.UploadedStoredBytes, missing = manifest.Missing.Length,
                            unparsed = manifest.Unparsed.Count, unreachable = manifest.UnreachableItems,
                        }, Json));
                        return;
                    }
                }

                // Publish last, only after every indexed payload and dependency lookup succeeded.
                // Explicit source 404s are captured as missing; any other error aborts publication.
                using var compressed = new MemoryStream();
                await using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
                    await JsonSerializer.SerializeAsync(gzip, manifest, Json, ct);
                if (compressed.Length > 256L * 1024 * 1024)
                    throw new InvalidDataException("Snapshot manifest exceeds the compressed size limit.");
                var data = compressed.ToArray();
                string key = $"kittycat/v2/snapshots/{grid:D}/avatars/{avatar:D}/{timestamp:yyyyMMddTHHmmssZ}-{manifest.SnapshotId:N}/{B2Store.Hash(data)}.json.gz";
                await b2.PutAsync(key, data, "application/gzip", ct);
                await index.AddSnapshotAsync(manifest, key, fingerprint, ct);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    state = "done", manifest = key, items = manifest.Items.Length, assets = manifest.Assets.Count,
                    cached = walk.Cached, downloaded = walk.Downloaded, uploaded = walk.Uploaded, uploadedOriginalBytes = walk.UploadedOriginalBytes,
                    uploadedStoredBytes = walk.UploadedStoredBytes,
                    missing = manifest.Missing.Length, unparsed = manifest.Unparsed.Count,
                    unreachable = manifest.UnreachableItems, manifestBytes = data.Length,
                }, Json));
            }
            finally { await index.ReleaseAsync(writerLock); }
        });
    }

    public static async Task<int> RestoreAsync(IarServOptions options, string[] args)
    {
        if (args.Length != 3 || !(args[1].StartsWith("kittycat/v1/snapshots/", StringComparison.Ordinal) ||
            args[1].StartsWith("kittycat/v2/snapshots/", StringComparison.Ordinal)) ||
            !args[1].EndsWith(".json.gz", StringComparison.Ordinal))
        {
            Console.Error.WriteLine("Usage: restore-snapshot MANIFEST_OBJECT_KEY OUTPUT.iar");
            return 2;
        }
        return await WithCancellationAsync(async ct =>
        {
            using var b2 = new B2Store(options.Snapshots);
            var data = await b2.ReadManifestAsync(args[1], ct);
            using var input = new MemoryStream(data);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            var manifest = await JsonSerializer.DeserializeAsync<SnapshotManifest>(gzip, Json, ct)
                ?? throw new InvalidDataException("Empty manifest.");
            if (manifest.Version is not (1 or 2) || manifest.Avatar == Guid.Empty || manifest.GridId == Guid.Empty ||
                manifest.Entries.Count == 0 || manifest.Entries[0].Path != "archive.xml")
                throw new InvalidDataException("Invalid snapshot version or contents.");
            foreach (var asset in manifest.Assets)
            {
                if (manifest.Version == 1 && asset.Codec != AssetCodec.Raw)
                    throw new InvalidDataException("Unexpected compression in a v1 manifest.");
                if (manifest.Version == 2 && asset.StoredLength is null)
                    throw new InvalidDataException("Missing stored length in a v2 manifest.");
                _ = AssetCodec.Validate(asset.Codec, asset.StoredLength, asset.Length);
                _ = B2Store.AssetKey(asset.Sha256);
            }
            if (manifest.Assets.Select(a => a.Id).Distinct().Count() != manifest.Assets.Count)
                throw new InvalidDataException("Duplicate asset IDs in manifest.");

            string final = Path.GetFullPath(args[2]);
            if (File.Exists(final)) throw new IOException("Output already exists: " + final);
            string part = final + ".part-" + Guid.NewGuid().ToString("N");
            try
            {
                await using (var fs = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await using (var gz = new GZipStream(fs, CompressionLevel.SmallestSize))
                {
                    var tar = new TarArchiveWriter(gz);
                    foreach (var entry in manifest.Entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (entry.Path != "archive.xml" && !entry.Path.StartsWith("inventory/", StringComparison.Ordinal))
                            throw new InvalidDataException("Invalid inventory entry path.");
                        if (entry.Path.Split('/').Any(p => p is ".." or "."))
                            throw new InvalidDataException("Unsafe inventory entry path.");
                        tar.WriteFile(entry.Path, entry.Data);
                    }
                    int done = 0;
                    foreach (var batch in manifest.Assets.Chunk(Math.Clamp(options.AssetFetchConcurrency, 1, 16)))
                    {
                        var blobs = await Task.WhenAll(batch.Select(a => b2.ReadAssetAsync(a, ct)));
                        for (int i = 0; i < batch.Length; i++)
                        {
                            var asset = batch[i];
                            ArchiveConstants.ASSET_TYPE_TO_EXTENSION.TryGetValue(asset.Type, out var ext);
                            tar.WriteFile("assets/" + asset.Id.ToString("D") + (ext ?? ""), blobs[i]);
                            if (++done % 1000 == 0) Console.WriteLine($"Restored {done}/{manifest.Assets.Count} assets");
                        }
                    }
                    tar.Close();
                }
                ct.ThrowIfCancellationRequested();
                File.Move(part, final);
            }
            catch { if (File.Exists(part)) File.Delete(part); throw; }
            Console.WriteLine($"Restored {final}; source missing={manifest.Missing.Length}, unparsed={manifest.Unparsed.Count}, unreachable={manifest.UnreachableItems}");
        });
    }

    private static async Task<int> WithCancellationAsync(Func<CancellationToken, Task> action)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += handler;
        try { await action(cancellation.Token); return 0; }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { Console.Error.WriteLine("Cancelled."); return 130; }
        catch (Exception e)
        { Console.Error.WriteLine($"Snapshot operation failed: {e.GetType().Name}: {e.Message}"); return 1; }
        finally { Console.CancelKeyPress -= handler; }
    }
}

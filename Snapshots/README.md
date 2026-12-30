# Kittycat incremental IAR snapshots (v1)

Experimental CLI alongside the existing IarServ HTTP API. One stable grid UUID,
one private Backblaze B2 repository, and a local MariaDB index. This first version
assumes asset UUIDs are immutable within a grid. It does NOT require an OAR/IAR
file on disk for backup. Restore generates a conventional IAR from B2 alone.

## Configure

Apply the schema as an administrator. Create a restricted MariaDB user with
SELECT and INSERT on the three tables (no UPDATE or DELETE required).

```sh
sudo mariadb kittycat_queue < Snapshots/schema.sql
```

Add the new IarServ.Snapshots section from appsettings.json.example to your
existing private appsettings.json. Choose a stable random GridId UUID
(`uuidgen` or `cat /proc/sys/kernel/random/uuid`); reuse it for that grid only.
Use the private bucket's S3 endpoint and corresponding region e.g.
`https://s3.us-west-004.backblazeb2.com` and `us-west-004`. Set bucket name.
Use a bucket-scoped B2 application key with list/read/write file capabilities;
no deletion capability. Enable server-side encryption on the bucket if desired.
Do not configure expiration of current assets or manifests. Never expose the
asset store or raw manifests publicly or through an unauthenticated CDN.
Credentials can be provided through configuration environment variables:
IarServ__Snapshots__AccessKey, IarServ__Snapshots__SecretKey, and
IarServ__Snapshots__ConnectionString. No secrets in Git.

## Backup

```sh
dotnet build -c Release
dotnet run --project test/ProviderSmoke/ProviderSmoke.csproj -c Release
dotnet run -c Release -- snapshot AVATAR_UUID
```

Keep AssetFetchConcurrency modest (start at 8). Stop using Ctrl+C, or simply
repeat a failed run: uploaded and indexed assets persist. No completed
manifest is uploaded until traversal finishes. The initial baseline may take
much longer than ordinary IAR generation because of many individual S3 requests.
Subsequent runs walk only cached metadata and download unknown assets or retry
missing UUIDs. Identical inventory, metadata and available dependency closure
return state unchanged and the previous manifest key. Different or newly
found dependencies create a new full manifest. No incremental chain is needed.

The final JSON includes the B2 object key and counts: cached, downloaded,
uploaded, missing, unparsed and unreachable. Missing source assets are warnings,
not fatal; non-404 failures abort publication. IAR unsupported types and parser
warnings are listed as unparsed. Orphaned inventory rows and their assets remain
in the manifest but may not appear in conventional IARs.

## Restore from B2

```sh
dotnet run -c Release -- restore-snapshot 'kittycat/v1/snapshots/.../HASH.json.gz' restored.iar
```

Only the B2 configuration and credentials are necessary for restore. It does
not connect to the original grid or MariaDB. Each asset is validated against
the manifest SHA-256 and length before it is written; the manifest filename
also includes the hash of the compressed bytes. Local output needs enough
space for the complete IAR. A partial output is removed on failure or cancellation.
Existing files are never overwritten.

## Storage format

All keys are relative to the same bucket:
- kittycat/v1/assets/sha256/HH/SHA256 — raw asset payload, not ROBUST XML
- kittycat/v1/snapshots/GRID/avatars/AVATAR/UTC-ID/SHA256.json.gz — full manifest

Manifest JSON is camelCase. The schema includes version, gridId, avatar,
snapshotId, created, folders, items, entries (ordered archive.xml and inventory
entries, base64 bytes), assets (id, type, sha256, length), missing UUIDs,
unparsed UUIDs, and unreachableItems. Asset type is per-reference: identical
binary bytes may be shared across types or grids. The manifest is enough for
reconstructing the IAR even without the index database. Historical manifests
remain pinned to their content hashes. If MariaDB is lost, restore still works,
but future incremental backups must repopulate the index (no index-rebuild
command yet). A cache hit trusts the index; do not delete assets manually.
Full B2 integrity checks happen on restore.

The v1 cache does not refresh asset UUIDs routinely. Changes made directly to
the source DB, replacing assets under the same UUID, require a deliberate
new grid identity or future index-refresh tooling. No negative cache, asset
garbage collection, quota, retention pruning, import of prior IARs, automatic
scheduling, or customer-facing HTTP snapshot API in this version.

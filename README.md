# IarServ

A standalone OpenSimulator Inventory Archiver (IAR) service. It is a port of
`OpenSim.Region.CoreModules.Avatar.Inventory.Archiver.InventoryArchiveWriteRequest`
that runs without a region. It reads inventory straight from the Robust database
and assets from the `assets` table, FSAssets, or a Robust asset server.

The archives it writes have the same layout OpenSim's `save iar` produces, so they
load with `load iar`:

* `archive.xml` comes first and is version 0.3.
* All `inventory/` entries come next, then all `assets/` entries.
* Items are saved as `Name__uuid.xml` and folders as `Name__uuid/`, with `&` and `/` escaped.
* Creators are written as `ospa:n=First Last`.
* Paths longer than 100 bytes get a GNU `@LongLink` header.

## API (port 6020)

| Method | Path | Result |
|---|---|---|
| `POST` | `/{avatar-uuid}` | `202 {"id":"…","state":"running"}` with a `Location: /jobs/{id}` header |
| `GET` | `/jobs/{id}` | `{"state":"running\|done\|failed","objects":N,"assets":N,"missing":[…], …}` |
| `GET` | `/jobs/{id}/file` | Streams the `.iar` (supports HTTP Range). Returns `409` until the job is `done`. |
| `DELETE` | `/jobs/{id}` | Cancels the job and deletes its file |
| `GET` | `/health` | `{"ok":true}` |

The status response fields:

* **`objects`**: inventory items written.
* **`assets`**: assets written.
* **`missing`**: asset UUIDs the archive should have contained but that were not found. These are an item's own asset, wearable textures, prim textures, sculpt or mesh, sounds, particle textures, task-inventory contents, and notecard-embedded items.
* Extra fields: `filtered` (items skipped by the `exclude`, `perm` or `skipbadassets` options), `bytes`, `error`, `created` and `finished`.

UUIDs found only by scanning text (in scripts, gestures, notecard bodies, settings and materials) are kept if they exist. They are not reported as missing if they don't, which matches OpenSim's "possible references" behaviour.

### Options (`save iar` equivalents)

Pass options in the query string or as a JSON body:

```
POST /{uuid}?path=/Clothing/*&perm=CT&excludefolder=Trash&exclude=Old%20Hat
POST /{uuid}   {"path":"/Objects","noassets":false,"exclude":["…"],"excludeFolders":["…"]}
```

| Option | Default | Meaning |
|---|---|---|
| `path` | `/` | Inventory path to save. `/` saves the contents of My Inventory. `/Folder/*` saves the folder's contents only. A path to an item saves just that item. |
| `noassets` | off | Saves inventory only. |
| `skipbadassets` | off | Leaves out items whose own asset is missing or empty. |
| `perm` | (none) | Any of `C`, `T` and `M`. Skips items without those current permissions. |
| `creators` | off | `-c`: keeps the CreatorData of HG items. |
| `exclude` | (none) | `-e`: an item name or UUID. Repeatable. |
| `excludefolder` | (none) | `-f`: a folder name or UUID. Repeatable. |

`--home` is not implemented, because it also requires rewriting creator data inside object assets.

### Inventory providers

The archive writer and job manager depend on `IInventorySource`. The existing
`InventoryStore` implementation is registered by default, so database settings
and archive behavior are unchanged. Alternate providers can implement the same
interface and use `InventoryTree.FromRows` to construct a sorted inventory
from retrieved records. Asset retrieval already uses `IAssetSource`.

The optional Kittycat HTTPS provider is also available. See [Kittycat setup](#kittycat-setup) below.

### Example

```sh
ID=$(curl -s -X POST localhost:6020/$AVATAR | jq -r .id)
curl -s localhost:6020/jobs/$ID
curl -o avatar.iar localhost:6020/jobs/$ID/file
```

## Configuration

Create your private local configuration before running the service:

```sh
umask 077
cp -n appsettings.json.example appsettings.json
```

Edit `appsettings.json` with your own credentials. The example is tracked in
Git; real `appsettings.json` files and environment-specific `appsettings.*.json`
files are ignored. The project can build or publish without local settings;
configuration can also be supplied at runtime via environment variables.
Do not commit or distribute copies of private settings from build outputs.

Settings come from `appsettings.json`, from environment variables such as
`IarServ__Inventory__ConnectionString=…`, or from command-line arguments such as
`--IarServ:Listen=http://0.0.0.0:6020`.

| Key | Default | Notes |
|---|---|---|
| `Listen` | `http://127.0.0.1:6020` | Loopback by default. Inventory exports are sensitive. |
| `ApiKey` | (empty) | When set, every request needs an `X-Api-Key: …` or `Authorization: Bearer …` header. |
| `WorkDir` | `./iar-jobs` | Holds the `.iar` files and job records. Finished jobs survive a restart. |
| `JobRetentionHours` | `24` | Finished jobs and their files are deleted after this. `0` keeps them forever. |
| `MaxConcurrentJobs` | `2` | Jobs over this limit wait, and report `running` while they wait. |
| `AssetFetchConcurrency` | `8` | Parallel asset fetches per job. |
| `Inventory.Provider` | `mysql` | `mysql` or `pgsql`. |
| `Inventory.ConnectionString` | | The Robust database: `inventoryfolders`, `inventoryitems` and `UserAccounts`. |
| `Assets.Source` | `db` | `db` (the `assets` table), `fsassets`, or `http` (Robust). |
| `Assets.Provider` / `Assets.ConnectionString` | (empty) | Leave empty to use the inventory database. |
| `Assets.FsBaseDir` / `Assets.FsSpoolDir` | | FSAssets `BaseDirectory` and `SpoolDirectory`. Both the `abc/def/HASH.gz` and `ab/cd/ef/ghij/HASH.gz` layouts are tried. |
| `Assets.Url` | | The Robust asset server, for example `http://robust:8003`. Assets are read from `GET /assets/{id}` and the base64 `<Data>` is decoded. |

## Kittycat setup

One PHP file on the participating grid is sufficient. It requires a 64-bit
PHP 8.4 installation with PDO MySQL and cURL. The grid's inventory database
must be MySQL/MariaDB. The configured private ROBUST asset service must provide
the normal AssetBase XML endpoint. No OpenSim module or Composer is needed.

**1. Grid operator:** Generate a unique secret:

```sh
php -r 'echo bin2hex(random_bytes(32)), PHP_EOL;'
```

Create a read-only local database user (replace the database and password):

```sql
CREATE USER 'kittycat'@'127.0.0.1' IDENTIFIED BY 'REPLACE_WITH_RANDOM_PASSWORD';
GRANT SELECT ON robust.inventoryfolders TO 'kittycat'@'127.0.0.1';
GRANT SELECT ON robust.inventoryitems TO 'kittycat'@'127.0.0.1';
GRANT SELECT (PrincipalID, FirstName, LastName) ON robust.UserAccounts TO 'kittycat'@'127.0.0.1';
```

**2. Grid operator:** Copy `kittycat.php` to an HTTPS-enabled PHP site and
edit its configuration block. Configure the local database, API key, and
`allowed_avatars` (UUID list; explicitly use `'*'` only to enroll all avatars).
Make sure the web server executes the file rather than serving PHP source.
If desired, supply the API key and database password through the existing
PHP-FPM configuration as `KITTYCAT_API_KEY` and `KITTYCAT_DB_PASSWORD`.
The file must not be published with real credentials in Git.
The optional peer IP allowlist uses the actual server-provided REMOTE_ADDR.
Do not make the database or private ROBUST port accessible externally.
If TLS terminates before PHP, set the trusted FastCGI HTTPS parameter.

Complete IARs need nested assets. Set `allow_grid_asset_reads` to true and
configure `asset_url` to the grid's local/private ROBUST URL. **This explicitly
grants the authenticated Kittycat grid credential read access to the entire
asset namespace by UUID**, even when the avatar allowlist is restricted. It is
not per-asset authorization; only enroll a trusted backup operator.
Leave false for inventory-only backups. Limit ingress and request rates
at the HTTPS server where possible. The shim does not accept arbitrary SQL,
writes, avatar passwords, or arbitrary upstream URLs.

**3. Grid operator:** Test authenticated connectivity and schema compatibility
using the API key in an environment variable, without placing it in a URL:

```sh
read -rs KITTYCAT_KEY; echo
curl --fail -sS -H "X-Kittycat-Key: $KITTYCAT_KEY" \
  'https://grid.example/kittycat.php?op=capabilities'
unset KITTYCAT_KEY
```

The result reports version 1, inventory schema accessibility, and whether
grid-wide asset reads are enabled. The capability request does not verify the
asset service; the first real backup must be verified.

**4. Kittycat worker operator:** Configure a separate IarServ instance for
each enrolled grid, with a distinct loopback port, API key and WorkDir.
For remote mode configure both sources; they must not be mixed:

```json
{
  "IarServ": {
    "Listen": "http://127.0.0.1:6021",
    "ApiKey": "REPLACE_WITH_SEPARATE_WORKER_SECRET",
    "WorkDir": "/var/lib/kittycat/grid-1/iar-jobs",
    "Inventory": { "Provider": "kittycat" },
    "Assets": { "Source": "kittycat" },
    "Kittycat": {
      "Url": "https://grid.example/kittycat.php",
      "ApiKey": "REPLACE_WITH_GRID_SECRET",
      "TimeoutSeconds": 180
    }
  }
}
```

The worker API key is mandatory in remote mode and must be different from the grid key.
Supply the worker configuration privately, or use environment variables such
as `IarServ__Kittycat__ApiKey`, and manage access to job files. HTTPS certificates
are validated normally; redirects are disabled. Remote inventory retrieval uses
one bulk snapshot for an enrolled avatar; creator names and assets are resolved
on demand. Responses are bounded (128 MiB on the worker, 64 MiB ROBUST XML
by default on the shim). Larger installations may need tuned PHP memory/timeout
limits and a future paginated protocol. The database snapshot covers inventory
folders and items, but not concurrent changes to the independent asset service.

This first version supports IARs only, and does not yet include the customer
portal, per-job asset authorization, fingerprints, or incremental snapshots.
Treat it as a pilot for a trusted grid and verify restored archives before
relying on it for disaster recovery.

## Build and run

Requires a .NET 10 SDK (for example, SDK 10.0.405, which includes the
.NET 10.0.16 servicing release). The service targets `net10.0` and uses the
installed compatible ASP.NET Core and .NET 10 runtimes.


A database-free test exercises the inventory source abstraction and verifies a
generated archive's entry order, creator, item and asset contents:

```sh
dotnet run --project test/ProviderSmoke/ProviderSmoke.csproj -c Release
```

```sh
dotnet publish -c Release -o /opt/iarserv
cd /opt/iarserv && dotnet IarServ.dll
```

To build without NuGet access (MySQL only), use a locally built `MySqlConnector.dll`
from version 2.6.2 or newer. Do not reuse the vulnerable 2.4.0 DLL:

```sh
dotnet build -c Release -p:MySqlConnectorDll=/path/to/MySqlConnector.dll
```

Example systemd unit:

```ini
[Unit]
Description=IarServ OpenSim inventory archiver
After=network.target mariadb.service

[Service]
WorkingDirectory=/opt/iarserv
ExecStart=/usr/bin/dotnet /opt/iarserv/IarServ.dll
Environment=IarServ__WorkDir=/var/lib/iarserv
Restart=on-failure
User=opensim

[Install]
WantedBy=multi-user.target
```

## Differences from the region module

* **Inventory loading:** the user's whole inventory is loaded in two queries. OpenSim makes one `GetFolderContent` call per folder.
* **Asset fetching:** each asset is fetched once, in parallel batches, and written as it arrives. References are followed breadth-first. OpenSim fetches every asset twice: once to gather references and once to write.
* **Object parsing:** prim references are taken from the object XML: TextureEntry face textures, ExtraParams sculpt/mesh, projector and GLTF render materials, `SoundID`, `CollisionSound`, `ParticleSystem` texture, task inventory, plus `MatOvrd` and `DynAttrs` scanned as possible references. OpenSim instead deserializes a full SceneObjectGroup.
* **Path encoding:** tar paths are written as UTF-8. OpenSim writes ASCII, which turns non-ASCII folder names into `?`.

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

The remote Kittycat transport is not implemented by this refactor.

### Example

```sh
ID=$(curl -s -X POST localhost:6020/$AVATAR | jq -r .id)
curl -s localhost:6020/jobs/$ID
curl -o avatar.iar localhost:6020/jobs/$ID/file
```

## Configuration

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

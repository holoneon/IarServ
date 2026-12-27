"""Generate SQL that creates a Robust-style schema and a test inventory. Writes seed.sql and expected.json."""
import base64, json, struct, uuid, os, gzip, hashlib, sys

OUT = os.path.dirname(os.path.abspath(__file__))
U = lambda: str(uuid.uuid4())
Z = "00000000-0000-0000-0000-000000000000"

AVATAR, CREATOR = U(), U()
sql = []
assets = {}   # id -> (type, bytes)

def q(s): return "'" + s.replace("\\", "\\\\").replace("'", "''") + "'"
def asset(t, data, aid=None):
    aid = aid or U(); assets[aid] = (t, data); return aid

sql.append("""
DROP DATABASE IF EXISTS iartest; CREATE DATABASE iartest CHARACTER SET utf8mb4; USE iartest;
CREATE TABLE inventoryfolders (folderName varchar(64), type smallint NOT NULL DEFAULT 0, version int NOT NULL DEFAULT 0,
  folderID char(36) NOT NULL PRIMARY KEY, agentID char(36), parentFolderID char(36), KEY(agentID), KEY(parentFolderID));
CREATE TABLE inventoryitems (assetID char(36), assetType int, inventoryName varchar(64), inventoryDescription varchar(128),
  inventoryNextPermissions int unsigned, inventoryCurrentPermissions int unsigned, invType int, creatorID varchar(255) NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000',
  inventoryBasePermissions int unsigned NOT NULL DEFAULT 0, inventoryEveryOnePermissions int unsigned NOT NULL DEFAULT 0,
  salePrice int NOT NULL DEFAULT 0, saleType tinyint NOT NULL DEFAULT 0, creationDate int NOT NULL DEFAULT 0,
  groupID char(36) NOT NULL DEFAULT '00000000-0000-0000-0000-000000000000', groupOwned tinyint NOT NULL DEFAULT 0, flags int unsigned NOT NULL DEFAULT 0,
  inventoryID char(36) NOT NULL PRIMARY KEY, avatarID char(36), parentFolderID char(36),
  inventoryGroupPermissions int unsigned NOT NULL DEFAULT 0, KEY(avatarID), KEY(parentFolderID));
CREATE TABLE UserAccounts (PrincipalID char(36) NOT NULL, ScopeID char(36) NOT NULL, FirstName varchar(64), LastName varchar(64),
  Email varchar(64), ServiceURLs text, Created int, UserLevel int NOT NULL DEFAULT 0, UserFlags int NOT NULL DEFAULT 0, UserTitle varchar(64) NOT NULL DEFAULT '');
CREATE TABLE assets (name varchar(64) NOT NULL, description varchar(64) NOT NULL, assetType tinyint NOT NULL, local tinyint NOT NULL,
  temporary tinyint NOT NULL, data longblob NOT NULL, id char(36) NOT NULL PRIMARY KEY, create_time int DEFAULT 0, access_time int DEFAULT 0,
  asset_flags int NOT NULL DEFAULT 0, CreatorID varchar(128) NOT NULL DEFAULT '');
CREATE TABLE fsassets (id char(36) NOT NULL PRIMARY KEY, type int NOT NULL, hash char(80) NOT NULL, create_time int NOT NULL DEFAULT 0,
  access_time int NOT NULL DEFAULT 0, asset_flags int NOT NULL DEFAULT 0);
""")
sql.append(f"INSERT INTO UserAccounts (PrincipalID,ScopeID,FirstName,LastName) VALUES ({q(AVATAR)},{q(Z)},'Test','User'),({q(CREATOR)},{q(Z)},'Crea','Tor');")

folders = {}
def folder(name, parent, ftype=-1):
    fid = U(); folders[fid] = name
    sql.append(f"INSERT INTO inventoryfolders VALUES ({q(name)},{ftype},1,{q(fid)},{q(AVATAR)},{q(parent)});")
    return fid

items = {}
FULL = 0x7FFFFFFF
def item(name, folder_id, atype, invtype, asset_id, perms=FULL, creator=CREATOR):
    iid = U(); items[iid] = name
    sql.append("INSERT INTO inventoryitems (assetID,assetType,inventoryName,inventoryDescription,inventoryNextPermissions,"
               "inventoryCurrentPermissions,invType,creatorID,inventoryBasePermissions,inventoryEveryOnePermissions,"
               "inventoryID,avatarID,parentFolderID,creationDate) VALUES "
               f"({q(asset_id)},{atype},{q(name)},'desc',{perms},{perms},{invtype},{q(creator)},{perms},0,{q(iid)},{q(AVATAR)},{q(folder_id)},1700000000);")
    return iid

root = folder("My Inventory", Z, 8)
# A stray second top-level folder that must NOT be picked as root.
folder("Not Root", Z, 0)
clothing = folder("Clothing", root, 5)
objects = folder("Objects", root, 6)
notes = folder("Notecards", root, 7)
weird = folder("A/B & C ✨ ünïcödé", objects)
deep = folder("x" * 60, weird)
deeper = folder("y" * 60, deep)
excluded = folder("Trash-ish", root)

expect_missing = set()

# --- textures
tex1 = asset(0, b"\xff\x4f\xff\x51" + os.urandom(64))
tex2 = asset(0, b"\xff\x4f\xff\x51" + os.urandom(64))
item("A texture", root, 0, 0, tex1)

# --- wearable: 2 textures, one missing
missing_wear_tex = U(); expect_missing.add(missing_wear_tex)
wearable = f"""LLWearable version 22
Shirt
\tpermissions 0
\t{{
\t\tcreator_id\t{CREATOR}
\t\towner_id\t{AVATAR}
\t}}
type 4
parameters 1
781 0
textures 2
1 {tex2}
2 {missing_wear_tex}
""".encode()
shirt = asset(5, wearable)
item("Shirt", clothing, 5, 18, shirt)

# --- script with a texture uuid in text (possible, exists) and a random non-asset uuid (possible, absent -> not missing)
script_tex = asset(0, b"\xff\x4f\xff\x51script-tex")
non_asset = U()
script = asset(10, f'default {{ state_entry() {{ llSetTexture("{script_tex}", ALL_SIDES); llSay(0, "{non_asset}"); }} }}'.encode())

# --- notecard with embedded landmark (definite) + body texture mention (possible)
lm = asset(3, b"Landmark version 2\nregion_id 00000000-0000-0000-0000-000000000000\nlocal_pos 1 2 3\n")
body_tex = asset(0, b"\xff\x4f\xff\x51body")
notecard = f"""Linden text version 2
{{
LLEmbeddedItems version 1
{{
count 1
{{
ext char index 0
\tinv_item\t0
\t{{
\t\titem_id\t{U()}
\t\tparent_id\t{Z}
\tpermissions 0
\t{{
\t\tcreator_id\t{CREATOR}
\t}}
\t\tasset_id\t{lm}
\t\ttype\tlandmark
\t}}
}}
}}
Text length 60
see texture {body_tex} for details {U()}
}}
""".encode()
nc = asset(7, notecard)
item("Readme", notes, 7, 7, nc)

# --- object: texture entry, mesh via ExtraParams+SculptTexture, sound, particles, task inventory (script + nested object)
te_default = asset(0, b"\xff\x4f\xff\x51ted")
te_face = asset(0, b"\xff\x4f\xff\x51tef")
mesh = asset(49, b"meshdata")
sound = asset(1, b"OggS....")
particle_tex = asset(0, b"\xff\x4f\xff\x51ptex")
missing_task_asset = U(); expect_missing.add(missing_task_asset)

te = uuid.UUID(te_default).bytes + bytes([0x02]) + uuid.UUID(te_face).bytes + b"\x00" + b"\xff\xff\xff\x00" * 2 + b"\x00"
ep = bytes([1]) + struct.pack("<HI", 0x30, 17) + uuid.UUID(mesh).bytes + bytes([5])
ps = bytearray(86); ps[36:52] = uuid.UUID(particle_tex).bytes

inner_obj_tex = asset(0, b"\xff\x4f\xff\x51inner")
def sog(tex_entry, extra, sound_id, particles, task_items):
    tis = "".join(f"<TaskInventoryItem><AssetID><UUID>{a}</UUID></AssetID><ItemID><UUID>{U()}</UUID></ItemID>"
                  f"<OwnerID><UUID>{AVATAR}</UUID></OwnerID><InvType>{t}</InvType><Type>{t}</Type></TaskInventoryItem>" for a, t in task_items)
    return (f'<?xml version="1.0" encoding="utf-16"?><SceneObjectGroup><RootPart><SceneObjectPart xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">'
            f"<CreatorID><UUID>{CREATOR}</UUID></CreatorID><UUID><UUID>{U()}</UUID></UUID>"
            f"<Shape><TextureEntry>{base64.b64encode(tex_entry).decode()}</TextureEntry>"
            f"<ExtraParams>{base64.b64encode(extra).decode()}</ExtraParams>"
            f"<SculptTexture><UUID>{mesh if extra else Z}</UUID></SculptTexture></Shape>"
            f"<SoundID><UUID>{sound_id}</UUID></SoundID><ParticleSystem>{base64.b64encode(particles).decode()}</ParticleSystem>"
            f"<TaskInventory>{tis}</TaskInventory></SceneObjectPart></RootPart><OtherParts /></SceneObjectGroup>").encode()

inner = asset(6, sog(uuid.UUID(inner_obj_tex).bytes + b"\x00", b"", Z, b"", []))
obj = asset(6, sog(te, ep, sound, bytes(ps), [(script, 10), (inner, 6), (missing_task_asset, 7), (U(), 24)]))
item("Fancy Object", objects, 6, 6, obj)
item("Deep thing", deeper, 0, 0, tex1)
item("Weird & name/with slash", weird, 0, 0, tex2)

# --- link item (asset id is an item id, never fetched)
item("Link to texture", root, 24, 0, list(items)[0])

# --- no-copy item (for perm=C)
nocopy_tex = asset(0, b"\xff\x4f\xff\x51nocopy")
NOCOPY = FULL & ~(1 << 15)
item("No copy", root, 0, 0, nocopy_tex, perms=NOCOPY)

# --- item whose own asset is missing
missing_item_asset = U(); expect_missing.add(missing_item_asset)
item("Broken", root, 0, 0, missing_item_asset)

# --- excluded folder content
excl_tex = asset(0, b"\xff\x4f\xff\x51excluded")
item("Should be excluded", excluded, 0, 0, excl_tex)

# --- HG creator item (CreatorData)
item("HG thing", root, 0, 0, tex1, creator=f"{U()};http://other.grid:8002/;Foreign Person")

for aid, (t, data) in assets.items():
    sql.append(f"INSERT INTO assets (name,description,assetType,local,temporary,data,id) VALUES ('n','d',{t},0,0,0x{data.hex()},{q(aid)});")

# FSAssets copy (current-core abc/def/HASH.gz layout)
fsbase = os.path.join(OUT, "fsbase")
for aid, (t, data) in assets.items():
    h = hashlib.sha256(data).hexdigest()
    d = os.path.join(fsbase, h[:3], h[3:6]); os.makedirs(d, exist_ok=True)
    with gzip.open(os.path.join(d, h + ".gz"), "wb") as f: f.write(data)
    sql.append(f"INSERT IGNORE INTO fsassets (id,type,hash) VALUES ({q(aid)},{t},{q(h)});")

open(os.path.join(OUT, "seed.sql"), "w").write("\n".join(sql))
json.dump({
    "avatar": AVATAR, "missing": sorted(expect_missing), "non_asset": non_asset,
    "excluded_asset": excl_tex, "nocopy_asset": nocopy_tex,
    "asset_count_all": len(assets), "folders": folders, "items": items,
}, open(os.path.join(OUT, "expected.json"), "w"), indent=1)
print(AVATAR)

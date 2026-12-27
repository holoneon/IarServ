"""Check an .iar against the rules OpenSim's InventoryArchiveReadRequest enforces, and print a summary."""
import sys, tarfile, re, xml.etree.ElementTree as ET

path = sys.argv[1]
EXT = {"_animation.bvh":20,"_bodypart.txt":13,"_callingcard.txt":2,"_clothing.txt":5,"_folder.txt":8,"_gesture.txt":21,
       "_image.jpg":19,"_image.tga":18,"_landmark.txt":3,"_bytecode.lso":11,"_script.lsl":10,"_mesh.llmesh":49,
       "_notecard.txt":7,"_object.xml":6,"_simstate.bin":22,"_sound.ogg":1,"_sound.wav":17,"_texture.jp2":0,
       "_texture.tga":12,"_material.xml":-2,"_settings.bin":56,"_material.bin":57}

tf = tarfile.open(path, "r:gz")
members = tf.getmembers()
assert members[0].name == "archive.xml", "control file must be first"
ctl = ET.fromstring(tf.extractfile(members[0]).read().decode("utf-8").split("?>", 1)[1])
print("control:", ctl.attrib, ctl.find("assets_included").text)

phase, items, dirs, assets = "inv", [], [], {}
for m in members[1:]:
    if m.name.startswith("inventory/"):
        assert phase == "inv", f"inventory entry after assets: {m.name}"
        if m.isdir(): dirs.append(m.name)
        else:
            x = ET.fromstring(tf.extractfile(m).read())
            items.append((m.name, {c.tag: (c.text or "") for c in x}))
    elif m.name.startswith("assets/"):
        phase = "assets"
        fn = m.name[len("assets/"):]
        i = fn.rfind("_")
        assert i >= 32 and fn[i:] in EXT, f"bad asset name {fn}"
        assets[fn[:i]] = EXT[fn[i:]]
    else:
        raise SystemExit(f"unexpected entry {m.name}")

print(f"dirs={len(dirs)} items={len(items)} assets={len(assets)}")
for d in dirs: print("  D", d)
for n, it in items:
    print("  I", n, "| creator:", it["CreatorUUID"], "| type", it["AssetType"], "| CreatorData" if "CreatorData" in it else "")
    # every non-link item's asset should be present unless reported missing
long_names = [m.name for m in members if len(m.name.encode()) > 100]
print("long paths (needed LongLink):", len(long_names))
print("asset ids:", " ".join(sorted(assets)))

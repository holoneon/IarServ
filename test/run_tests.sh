#!/bin/bash
# End-to-end: one service instance per asset source, several option combinations each.
set -u
S=/tmp/claude-0/-home-claude/02080a79-f56b-532f-ba71-afde5039d5c3/scratchpad
T=$S/test
cd $S
AV=$(python3 -c "import json;print(json.load(open('$T/expected.json'))['avatar'])")
CS="Server=localhost;Database=iartest;User ID=opensim;Password=pw"
pkill -x dotnet; sleep 0.5
python3 -I $T/fake_robust.py 8003 & FAKE=$!; sleep 0.5

run_job() { # $1 = query string, $2 = out file
  local id; id=$(curl -s -X POST "localhost:6020/$AV$1" | python3 -c "import sys,json;print(json.load(sys.stdin)['id'])")
  for i in $(seq 1 60); do
    st=$(curl -s localhost:6020/jobs/$id); echo "$st" | grep -q '"state":"running"' || break; sleep 0.3
  done
  echo "$st" | python3 -c "import sys,json;d=json.load(sys.stdin);print(f\"   state={d['state']} objects={d['objects']} assets={d['assets']} filtered={d['filtered']} missing={sorted(d['missing'])} error={d['error']}\")"
  curl -s -o "$2" localhost:6020/jobs/$id/file
}

for SRC in db fsassets http; do
  echo "=== asset source: $SRC"
  rm -rf $S/jobs-$SRC
  IarServ__WorkDir=$S/jobs-$SRC IarServ__Inventory__ConnectionString="$CS" IarServ__Assets__Source=$SRC \
  IarServ__Assets__FsBaseDir=$T/fsbase IarServ__Assets__Url=http://127.0.0.1:8003 \
    dotnet $S/iarserv-out/IarServ.dll > $S/svc-$SRC.log 2>&1 &
  for i in $(seq 1 40); do curl -s localhost:6020/health >/dev/null && break; sleep 0.25; done
  echo " full, excludefolder=Trash-ish";  run_job "?excludefolder=Trash-ish" $S/$SRC-full.iar
  [ $SRC = db ] || { pkill -x dotnet; sleep 0.5; continue; }
  echo " perm=C (No copy skipped)";       run_job "?perm=C&excludefolder=Trash-ish" $S/perm.iar
  echo " path=/Objects/*";                run_job "?path=/Objects/*" $S/objects.iar
  echo " path=/Notecards/Readme (item)";  run_job "?path=/Notecards/Readme" $S/item.iar
  echo " noassets";                       run_job "?noassets" $S/noassets.iar
  echo " skipbadassets";                  run_job "?skipbadassets&excludefolder=Trash-ish" $S/skipbad.iar
  echo " creators=true";                  run_job "?creators=true&noassets" $S/creators.iar
  echo " bad path";                       run_job "?path=/Nope" $S/nope.iar
  pkill -x dotnet; sleep 0.5
done
kill $FAKE

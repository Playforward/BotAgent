#!/usr/bin/env bash
# Runs the seat_tick of a built patch (its own PowerPC code, interpreted) against a made-up host: tools/ppcseat.c.
#   tools/seattest.sh <patch.yml> [games/<game>]      run it before every install, with PPC=<patch.yml> tools/movertest.sh
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
PATCH="$1"; GAME="${2:-$ROOT/games/gci}"
OUT="$(mktemp -d)"
trap 'rm -rf "$OUT"' EXIT
python3 "$ROOT/tools/ppcimage.py" "$PATCH" > "$OUT/ppc_image.h"
mapfile -t DEFS < <(python3 -I "$ROOT/tools/moverdefs.py" "$GAME/game.json"; python3 -I - "$GAME/game.json" <<'P'
import json, sys
g = json.load(open(sys.argv[1]))
for group, prefix in (('seats', 'SEAT'), ('anims', 'ANIM')):
    for k, v in g[group]['values'].items():
        print(f"-D{prefix}_{k}={v['value']}" + ('u' if v['value'].startswith('0x') else ''))
P
)
clang -O1 -Wall -Wno-unused-function -Wno-int-to-pointer-cast -Wno-pointer-to-int-cast -I"$ROOT/runtime" -I"$OUT" -DBRIDGE_IP=1u -DBRIDGE_PORT=1 \
  -DIMPORT_socket=1u -DIMPORT_sendto=1u -DIMPORT_recvfrom=1u -DIMPORT_setsockopt=1u -DMOVER=1 -DSEATS=1 "${DEFS[@]}" \
  "$ROOT/tools/ppcseat.c" -o "$OUT/seattest" -lm
"$OUT/seattest"

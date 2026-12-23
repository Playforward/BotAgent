#!/usr/bin/env bash
# Builds runtime/mover.c natively with a game's manifest "mover" values and runs tools/movertest.c against a made-up
# world (no game, no emulator).   tools/movertest.sh [games/<game>]   (default games/gci)
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
GAME="${1:-$ROOT/games/gci}"
OUT="$(mktemp -d)"
trap 'rm -rf "$OUT"' EXIT
# PPC=<patch.yml>: the mover's own PowerPC code out of that patch, interpreted (tools/ppcmover.c), not a native build.
PPC_DIR="$OUT"
MOVER_ARGS=("$ROOT/runtime/mover.c")
if [ -n "${PPC:-}" ]; then
  python3 "$ROOT/tools/ppcimage.py" "$PPC" > "$PPC_DIR/ppc_image.h"
  MOVER_ARGS=("$ROOT/tools/ppcmover.c" "-I$PPC_DIR")
fi
mapfile -t DEFS < <(python3 -I "$ROOT/tools/moverdefs.py" "$GAME/game.json")
# The agent's u32 addressing: fine here because movertest maps everything it touches below 4 GB.
clang -O2 -Wall -Werror -Wno-int-to-pointer-cast -Wno-pointer-to-int-cast -I"$ROOT/runtime" -DBRIDGE_IP=1u -DBRIDGE_PORT=1 -DIMPORT_socket=1u -DIMPORT_sendto=1u \
  -DIMPORT_recvfrom=1u -DIMPORT_setsockopt=1u -DMOVER=1 -DSEATS=1 "${DEFS[@]}" \
  "${MOVER_ARGS[@]}" "$ROOT/tools/movertest.c" -o "$OUT/movertest" -lm
"$OUT/movertest"

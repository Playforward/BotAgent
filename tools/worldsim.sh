#!/usr/bin/env bash
# Builds tools/worldsim.c and runtime/mover.c natively as a shared library for fakeagent.py --level.
#     tools/worldsim.sh <out.so> [mover.c] [game.json]      (another mover.c compares an older one)
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
SO="$1"; MOVER="${2:-$ROOT/runtime/mover.c}"; GAME="${3:-$ROOT/games/gci/game.json}"
PPC_DIR="$(mktemp -d)"
trap 'rm -rf "$PPC_DIR"' EXIT
# PPC=<patch.yml>: the mover's own PowerPC code out of that patch, interpreted (tools/ppcmover.c), not a native build.
MOVER_ARGS=("$MOVER")
if [ -n "${PPC:-}" ]; then
  python3 "$ROOT/tools/ppcimage.py" "$PPC" > "$PPC_DIR/ppc_image.h"
  MOVER_ARGS=("$ROOT/tools/ppcmover.c" "-I$PPC_DIR")
fi
mapfile -t DEFS < <(python3 -I "$ROOT/tools/moverdefs.py" "$GAME")
clang -O2 -shared -fPIC -Wall -Wno-int-to-pointer-cast -Wno-pointer-to-int-cast -I"$ROOT/runtime" -DBRIDGE_IP=1u -DBRIDGE_PORT=1 \
  -DIMPORT_socket=1u -DIMPORT_sendto=1u -DIMPORT_recvfrom=1u -DIMPORT_setsockopt=1u -DMOVER=1 -DSEATS=1 -DMESSAGES=1 "${DEFS[@]}" \
  "${MOVER_ARGS[@]}" "$ROOT/tools/worldsim.c" -o "$SO" -lm

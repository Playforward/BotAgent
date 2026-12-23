#!/usr/bin/env bash
# A match without the game: the bridge and its in-process brain against tools/fakeagent.py --world, which runs the real
# runtime/mover.c on the level's own collision and moves each bot's object after it as the host does. Uses its own ports,
# so a live bridge is left alone.
#     tools/offline-match.sh <level> [seconds] [port] [fakeagent options]     e.g. gothampower 45 31500 --deaths 4 --loss 0.02
# TUNING= (empty) leaves the brain at its own numbers instead of games/gci/brain.json; RECORD=1 keeps its .bbrec in OUT.
# BRIDGE_DLL: the bridge to test (default: bridge/bin/Release/net10.0, the live one's build). Look at "went through a
# surface", "out of the level", "placements refused" (all should be about 0) and the bridge log's "bodies:" lines.
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
SOUPS="${GCI_SOUPS:-$HOME/Nextcloud/Documents/RE-Work/gci/botbrain}"
LEVEL="$1"; SECONDS_="${2:-45}"; PORT="${3:-31500}"; shift $(( $# < 3 ? $# : 3 ))
DLL="${BRIDGE_DLL:-$ROOT/bridge/bin/Release/net10.0/BotAgent.Bridge.dll}"
OUT="${OUT:-$(mktemp -d)}"; mkdir -p "$OUT"
"$ROOT/tools/worldsim.sh" "$OUT/worldsim.so"
timeout $((SECONDS_ + 20)) dotnet "$DLL" --game "$ROOT/games/gci" --maps "$ROOT/../medius-testserver/maps" --bots 11 ${TUNING---tuning "$ROOT/games/gci/brain.json"} ${RECORD:+--record "$OUT"} \
  --port "$PORT" --control $((PORT + 1)) --out "$OUT" > "$OUT/bridge.log" 2>&1 &
BRIDGE=$!
trap 'kill $BRIDGE 2>/dev/null || true' EXIT
sleep 6
python3 "$ROOT/tools/fakeagent.py" "$SOUPS/$LEVEL.points.json" --bridge "127.0.0.1:$PORT" --seconds "$SECONDS_" \
  --world "$OUT/worldsim.so" --trace "$OUT/trace.csv" "$@" > "$OUT/agent.log" 2>&1
grep BODIES "$OUT/agent.log"; grep -h 'bodies:' "$OUT/bridge.log" || true
echo "logs and trace in $OUT"

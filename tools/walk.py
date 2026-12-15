#!/usr/bin/env python3
"""Walks a bot seat in a circle around where it stands, through a running tools/probe.py (for testing moves).

    walk.py <seat> [--radius 300] [--period 8] [--seconds 30] [--hz 30]

Finds the seat's player in out/world.json (the record whose client field is the seat id), takes its position as the
centre, and sends one move per tick: a point on the circle, facing along the direction of travel (a yaw
quaternion about the game's up axis, y). The agent ignores moves while the bot isn't alive. Positions go through
walls: this is a test of the message path, not navigation.
"""
import argparse
import json
import math
import pathlib
import socket
import sys
import time

ROOT = pathlib.Path(__file__).resolve().parent.parent


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('seat', type=lambda x: int(x, 0))
    ap.add_argument('--radius', type=float, default=300.0, help='game units')
    ap.add_argument('--period', type=float, default=8.0, help='seconds per lap')
    ap.add_argument('--seconds', type=float, default=30.0)
    ap.add_argument('--hz', type=float, default=30.0)
    ap.add_argument('--control', type=int, default=31401)
    a = ap.parse_args()
    world = json.loads((ROOT / 'out' / 'world.json').read_text())
    me = next((p for p in world['players'] if p.get('client') == a.seat), None)
    if not me:
        sys.exit(f'seat {a.seat:#x} not in out/world.json (players: '
                 f'{[hex(p.get("client", 0)) for p in world["players"]]})')
    if me['state'] != 1:
        print(f'warning: the bot is not alive yet (state {me["state"]}); moves are ignored until it spawns')
    cx, cy, cz = me['pos']
    print(f'centre {cx:.0f} {cy:.0f} {cz:.0f}, radius {a.radius:.0f}, {a.period:.1f} s a lap, {a.seconds:.0f} s')
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    t0 = time.monotonic()
    while (t := time.monotonic() - t0) < a.seconds:
        ang = 2 * math.pi * t / a.period
        x, z = cx + a.radius * math.cos(ang), cz + a.radius * math.sin(ang)
        yaw = math.atan2(-math.sin(ang), math.cos(ang))  # facing along the tangent [guess: GCI yaw sign]
        q = (0.0, math.sin(yaw / 2), 0.0, math.cos(yaw / 2))
        s.sendto(f'moves {a.seat:#x} {x:.2f} {cy:.2f} {z:.2f} {q[0]:.4f} {q[1]:.4f} {q[2]:.4f} {q[3]:.4f}'.encode(),
                 ('127.0.0.1', a.control))
        time.sleep(1 / a.hz)


if __name__ == '__main__':
    main()

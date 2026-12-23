#!/usr/bin/env python3
"""Watches the agent's host-physics mover live (runtime/mover.c), through the bridge's control peek.

    moverwatch.py [--game games/gci] [--control 31401] [--every 2]

Reads the mover's counters on the agent's state page (game.json "state_page"; offsets of struct agent_state, the
mover fields kept last: README) and prints, per interval: the physics world pointer, steps moved, fallbacks, rays and
hits (and their rates), and per seat its steps and how many a wall cut short. Checks first that the page holds this
layout (mover_k[1] is 1.0f), so an older agent build is not misread. Only reads the agent's own state page.

What a working mover looks like: world non-zero, moves rising with fallbacks flat, hits a fair share of rays (every
downward ray should hit a floor). Every ray missing means the host's physics world does not hold the level: bots
would fall; switch game.json bridge "mover" off.
"""
import argparse
import json
import socket
import struct
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
# struct agent_state offsets (clang -fdump-record-layouts of runtime/agent.h, 2026-12-17; places added after hits).
MOVER_SEATS, SEAT_SIZE = 24, 36
OFF_SEATS, OFF_K, OFF_COUNTERS = 7984, 8848, 8944  # counters at 8912 in agents built before 2026-12-22 (mover_k had 16 words)
COUNTERS = ['world', 'world_frame', 'frame_rays', 'moves', 'fallbacks', 'rays', 'hits', 'places']


def peek(s, control, addr, n):
    for _ in range(4):
        s.sendto(f'peek {addr:#x} {n}'.encode(), ('127.0.0.1', control))
        try:
            reply, _ = s.recvfrom(65536)
        except TimeoutError:
            continue
        if reply.startswith(b'ERR'):  # e.g. "no agent seen yet": the game is not up; keep waiting
            return None
        a, m, status = struct.unpack_from('>IHH', reply)
        if status:
            raise SystemExit(f'agent refused {a:#x}')
        return reply[8:8 + m]
    return None


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('--game', default=str(ROOT / 'games' / 'gci'))
    ap.add_argument('--control', type=int, default=31401)
    ap.add_argument('--every', type=float, default=2.0)
    a = ap.parse_args()
    base = int(json.load(open(Path(a.game) / 'game.json'))['state_page']['address'], 16)
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.settimeout(1.0)
    last, checked, waiting = None, False, False
    while True:
        k = peek(s, a.control, base + OFF_K, 8)
        if k is None:
            if not waiting:
                print(time.strftime('%H:%M:%S'), 'no reply (no game, or the bridge has no agent yet); waiting', flush=True)
            waiting = True
            time.sleep(a.every)
            continue
        waiting = False
        if struct.unpack('>I', k[4:8])[0] != 0x3f800000:
            if not checked:
                print(time.strftime('%H:%M:%S'), 'the agent on this page has no mover (an older build, or not started)',
                      flush=True)
            time.sleep(a.every)
            continue
        checked = True
        raw = peek(s, a.control, base + OFF_COUNTERS, 32)
        seats = peek(s, a.control, base + OFF_SEATS, MOVER_SEATS * SEAT_SIZE)
        if raw is None or seats is None:
            time.sleep(a.every)
            continue
        c = dict(zip(COUNTERS, struct.unpack('>8I', raw)))
        per = []
        for i in range(MOVER_SEATS):
            seat, frame, steps, blocked, vy, ground = struct.unpack_from('>IIIIfI', seats, i * SEAT_SIZE)
            if seat:
                per.append(f'{seat:#x}: {steps} steps, {blocked} cut short, vy {vy:.0f}, ground {ground}')
        line = f"world {c['world']:#x}  moves {c['moves']}  fallbacks {c['fallbacks']}  rays {c['rays']}  hits {c['hits']}  places {c['places']}"
        if last:
            dt = a.every
            line += (f"  | /s: moves {(c['moves'] - last['moves']) / dt:.0f}, fallbacks {(c['fallbacks'] - last['fallbacks']) / dt:.0f},"
                     f" rays {(c['rays'] - last['rays']) / dt:.0f}, hit share "
                     f"{(c['hits'] - last['hits']) / max(1, c['rays'] - last['rays']):.2f}")
        print(time.strftime('%H:%M:%S'), line, flush=True)
        if per and (not last or c['moves'] != last['moves']):
            print('   ', ' | '.join(per[:12]), flush=True)
        last = c
        time.sleep(a.every)


if __name__ == '__main__':
    sys.exit(main())

#!/usr/bin/env python3
"""Adds or removes a bot seat in the running game, through a running tools/probe.py.

    seat.py open <name> [--team N]     (team 255 = let the game choose, the default)
    seat.py close <seat>               (the seat id an open printed)

Prints the agent's reply: the seat id, a status (0 ok, else the game's step that failed; 0xffff = this game's agent
has no seat support), the game's connection state after the call, and a game-specific detail (GCI: the engine
client id). GCI's status steps are listed in games/gci/seat.c.
"""
import argparse
import socket
import sys


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('op', choices=('open', 'close'))
    ap.add_argument('arg', help='bot name (open) or seat id (close)')
    ap.add_argument('--team', type=int, default=255)
    ap.add_argument('--control', type=int, default=31401)
    ap.add_argument('--timeout', type=float, default=3.0)
    a = ap.parse_args()
    if a.op == 'open' and (not a.arg or ' ' in a.arg):
        sys.exit('name: one word, no spaces')
    cmd = f'seat open {a.arg} {a.team}' if a.op == 'open' else f'seat close {a.arg}'
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.settimeout(a.timeout)
    s.sendto(cmd.encode(), ('127.0.0.1', a.control))
    try:
        reply, _ = s.recvfrom(4096)
    except socket.timeout:
        sys.exit('no reply (is probe.py running, and is the agent in a match?)')
    print(reply.decode())
    if reply.startswith(b'ERR'):
        sys.exit(1)


if __name__ == '__main__':
    main()

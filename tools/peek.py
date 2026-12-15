#!/usr/bin/env python3
"""Reads guest memory from the running game through the agent (via a running tools/probe.py).

    peek.py <addr> <len> [--as hex|u32|f32] [--out file] [--control 31401]

The agent copies at most 1024 bytes from [0x10000, 0x80000000) during its next server frame. An unmapped address
inside that range still crashes the game; this tool only reads the EBOOT's segments and the user heap (0x30000000-0x3fffffff).
"""
import argparse
import socket
import struct
import sys


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('addr', type=lambda x: int(x, 0))
    ap.add_argument('len', type=lambda x: int(x, 0))
    ap.add_argument('--as', dest='fmt', choices=('hex', 'u32', 'f32'), default='hex')
    ap.add_argument('--out', help='also write the bytes to this file')
    ap.add_argument('--control', type=int, default=31401)
    ap.add_argument('--timeout', type=float, default=3.0)
    a = ap.parse_args()
    # The EBOOT's segments, the agent's state page (0x0f000000, game.json state_page) and the user heap. An unmapped address freezes the game (a text word taken for a pointer
    # did, 2026-12-07), so anything else is refused here.
    if not any(lo <= a.addr and a.addr + a.len <= hi for lo, hi in ((0x10000, 0x2000000), (0x0f000000, 0x0f010000),
                                                              (0x30000000, 0x40000000))):
        sys.exit(f'refusing {a.addr:#x}+{a.len:#x}: outside the EBOOT and the user heap')
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.settimeout(a.timeout)
    s.sendto(f'peek {a.addr:#x} {a.len}'.encode(), ('127.0.0.1', a.control))
    try:
        reply, _ = s.recvfrom(65536)
    except socket.timeout:
        sys.exit('no reply (is probe.py running, and is the agent in a match?)')
    if reply.startswith(b'ERR'):
        sys.exit(reply.decode())
    addr, n, status = struct.unpack_from('>IHH', reply)
    body = reply[8:8 + n]
    if status:
        sys.exit(f'agent refused {addr:#x} (status {status})')
    if a.out:
        open(a.out, 'wb').write(body)
    for o in range(0, len(body), 16):
        row = body[o:o + 16]
        if a.fmt == 'hex':
            text = row.hex(' ')
        else:
            k = len(row) // 4
            vals = struct.unpack('>' + ('I' if a.fmt == 'u32' else 'f') * k, row[:k * 4])
            text = ' '.join(f'{v:#010x}' if a.fmt == 'u32' else f'{v:12.4g}' for v in vals)
        print(f'{addr + o:#010x}: {text}')


if __name__ == '__main__':
    main()

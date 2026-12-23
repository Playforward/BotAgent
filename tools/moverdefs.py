#!/usr/bin/env python3
"""Prints a game manifest's "mover" values as compiler defines, for the native builds of runtime/mover.c
(tools/movertest.sh, tools/worldsim.sh).   moverdefs.py <game.json>"""
import json
import struct
import sys

g = json.load(open(sys.argv[1]))
m = g['mover']
print(f"-DAGENT_STATE={g['state_page']['address']}u")
for k, v in m['values'].items():
    print(f"-DMOVER_{k}={v['value']}" + ('u' if v['value'].startswith('0x') else ''))
for k, v in m['floats'].items():
    print(f"-DMOVER_F_{k}={struct.unpack('>I', struct.pack('>f', float(v['value'])))[0]:#010x}u")

#!/usr/bin/env python3
"""The agent's code out of a built patch, as a C header for tools/ppcmover.c.   ppcimage.py <patch.yml> > ppc_image.h"""
import re
import sys

lines = open(sys.argv[1]).read().split('\n')
at = next(i for i, l in enumerate(lines) if re.search(r'# hook_entry$', l))
count = int(re.search(r'calloc, 0x[0-9a-f]+, (\d+)', lines[at - 1]).group(1))
words, syms = [], []
for i, line in enumerate(lines[at:at + count]):
    m = re.match(r'\s*- \[ be32, 0x0, (0x[0-9a-f]{8}) \](?:  # (\S+))?$', line)
    words.append(int(m.group(1), 16))
    if m.group(2):
        syms.append((4 * i, m.group(2)))
print('static const unsigned char ppc_code[] = {' + ','.join(str(b) for w in words for b in w.to_bytes(4, 'big')) + '};')
print('static const struct { unsigned at; const char *name; } ppc_syms[] = {' + ','.join(f'{{{a},"{n}"}}' for a, n in syms) + '};')

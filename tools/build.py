#!/usr/bin/env python3
"""Builds a game's in-game agent and writes it as an RPCS3 patch.

    build.py <game dir> --bridge <ip>:<port> [--eboot <decrypted EBOOT.elf>] [--out <patch.yml>]
    build.py <game dir> --bridge <ip>:<port> --eboot <decrypted EBOOT.elf> --elf-out <patched.elf>

Steps:
1. Compile runtime/*.c and <game dir>/*.c with clang (32-bit PowerPC, big-endian, freestanding). Assemble
   runtime/*.s with llvm-mc (64-bit instructions).
2. Link every .text section into one block, thunks first, so hook_entry is at offset 0. The block has to run at
   whatever address RPCS3's calloc gives it. Relative branches are resolved here. Any data section, or any absolute
   reference to the block itself, is an error (see runtime/agent.h for the rules).
3. Put the hooked instruction from game.json at hook_original. When --eboot is given, check that the game really
   has that instruction at the hook address.
4. Write an RPCS3 patch:
   - alloc the agent's state page;
   - calloc a block of the linked size at the hook;
   - then one be32 line per word, which RPCS3 places into the block in order.
   calloc's own last slot branches back to hook + 4; __blob_end resolves to it.
5. With --elf-out, put that patch into the program itself, for a real PS3 (tools/patch_eboot.py).

If game.json has "seats", its values become SEAT_<name> defines (and SEATS) for the game's own C file, which
provides seat_open/seat_close (bot seats). If it has "anims", its values become ANIM_<name> defines (and ANIMS), and its
layers become anim_layer() (generated: names as immediate words, weights as f32 bits).

If game.json has "world", step 1 first generates world_gen.c from it: a function that reads one player record's
fields (game memory paths and virtual calls) for the runtime's world messages. Its layout is printed and goes in
the patch notes; tools/probe.py decodes records from the same game.json.

Needs clang and llvm-mc (Fedora: clang, llvm).
"""
import argparse
import json
import pathlib
import struct
import subprocess
import sys
import tempfile

import patch_eboot
from upperhalf import dirty_uses

ROOT = pathlib.Path(__file__).resolve().parent.parent
R_PPC_ADDR32, R_PPC_ADDR16_LO, R_PPC_ADDR16_HA, R_PPC_REL24, R_PPC_REL14 = 1, 4, 6, 10, 11


class Obj:
    """The parts of a big-endian ELF32/ELF64 relocatable object that the linker needs."""

    def __init__(self, path):
        self.path = path
        d = self.d = path.read_bytes()
        if d[:4] != b'\x7fELF' or d[5] != 2:
            sys.exit(f'{path}: not a big-endian ELF object')
        self.b64 = d[4] == 2
        if self.b64:
            shoff, = struct.unpack_from('>Q', d, 0x28)
            shentsize, shnum, shstrndx = struct.unpack_from('>HHH', d, 0x3a)
        else:
            shoff, = struct.unpack_from('>I', d, 0x20)
            shentsize, shnum, shstrndx = struct.unpack_from('>HHH', d, 0x2e)
        self.sh = []
        for i in range(shnum):
            o = shoff + i * shentsize
            if self.b64:
                name, typ, flags, addr, off, size, link, info, align, entsize = struct.unpack_from('>IIQQQQIIQQ', d, o)
            else:
                name, typ, flags, addr, off, size, link, info, align, entsize = struct.unpack_from('>IIIIIIIIII', d, o)
            self.sh.append(dict(name=name, type=typ, flags=flags, off=off, size=size, link=link, info=info,
                                entsize=entsize))
        strtab = self.sh[shstrndx]
        for s in self.sh:
            s['name'] = self.cstr(strtab['off'] + s['name'])
        self.syms = self.read_syms()

    def cstr(self, o):
        return self.d[o:self.d.index(b'\0', o)].decode()

    def read_syms(self):
        out = []
        for s in self.sh:
            if s['type'] != 2:  # SHT_SYMTAB
                continue
            strs = self.sh[s['link']]
            n = s['size'] // s['entsize']
            for i in range(n):
                o = s['off'] + i * s['entsize']
                if self.b64:
                    name, info, other, shndx, value, size = struct.unpack_from('>IBBHQQ', self.d, o)
                else:
                    name, value, size, info, other, shndx = struct.unpack_from('>IIIBBH', self.d, o)
                out.append(dict(name=self.cstr(strs['off'] + name), value=value, shndx=shndx, bind=info >> 4,
                                type=info & 15))
        return out

    def relocs(self, target_index):
        for s in self.sh:
            if s['type'] == 4 and s['info'] == target_index:  # SHT_RELA
                n = s['size'] // s['entsize']
                for i in range(n):
                    o = s['off'] + i * s['entsize']
                    if self.b64:
                        off, info, addend = struct.unpack_from('>QQq', self.d, o)
                        sym, typ = info >> 32, info & 0xffffffff
                    else:
                        off, info, addend = struct.unpack_from('>IIi', self.d, o)
                        sym, typ = info >> 8, info & 0xff
                    yield off, sym, typ, addend
            elif s['type'] == 9 and s['info'] == target_index:  # SHT_REL
                sys.exit(f'{self.path}: REL relocations are not supported')


TYPE_SIZE = {'u8': 1, 'u16': 2, 'u32': 4, 'f32': 4, 's8': 1, 's16': 2, 's32': 4, 'f64': 8}  # f64: read by path only
CTYPE = {1: 'u8', 2: 'u16', 4: 'u32'}
WORLD_MTU = 2560  # bytes per world message at most (runtime/agent.h WORLD_MESSAGE_MAX); IP splits it over two frames


AGENT_LOG_ENTRY_OFFSET = 0x64  # runtime/agent.h: offsetof(struct agent_state, log_entry)


def world_layout(world):
    """[(field, offset in the record, bytes)]: the record is u32 id, then each field padded to 4 bytes."""
    out, off = [], 4
    for f in world['fields']:
        n = TYPE_SIZE[f['type']] * f.get('count', 1)
        out.append((f, off, n))
        off += (n + 3) & ~3
    return out, off


def world_source(world):
    """C source for world_read_fields(obj, out); out points just past the record's id."""
    layout, size = world_layout(world)
    body = []
    for f, off, n in layout:
        o = off - 4
        es = TYPE_SIZE[f['type']]
        body.append(f"    /* {f['name']}: {f['type']}" + (f"[{f['count']}]" if f.get('count', 1) > 1 else '') + ' */')
        if 'vcall' in f:
            if f.get('count', 1) != 1:
                sys.exit(f"world field {f['name']}: a vcall returns one value")
            if es not in CTYPE:
                sys.exit(f"world field {f['name']}: a vcall returns a 32-bit value, not {f['type']}")
            slot = int(f['vcall'])
            body.append(f'    {{ u32 vt = rd32(obj); u32 opd = vt ? rd32(vt + {slot * 4:#x}u) : 0;')
            body.append(f'      u32 v = opd ? (u32)bb_call_opd(opd, obj, 0, 0, 0, 0, 0) : 0xffffffffu;')
            body.append(f'      *({CTYPE[es]} *)(out + {o}) = ({CTYPE[es]})v; }}')
            continue
        path = [int(x, 16) for x in f['path']]
        body.append('    { u32 p = obj;')
        for step in path[:-1]:
            body.append(f'      p = p ? rd32(p + {step:#x}u) : 0;')
        body.append(f'      if (p && !(p & 3)) memcpy(out + {o}, (const void *)(p + {path[-1]:#x}u), {n});')
        body.append(f'      else memset(out + {o}, 0, {n}); }}')
    src = ['/* Generated by tools/build.py from game.json "world". */', '#include "agent.h"', '',
           'static inline u32 rd32(u32 a) { return *(volatile u32 *)a; }', '',
           'void world_read_fields(u32 obj, u8 *out)', '{', *body, '}', '']
    return '\n'.join(src), size


def anims_source(anims):
    """C source for anim_layer(i, moving, &tracker, name, &weight) from game.json "anims" layers: layer i's tracker,
    and its animation name and weight (f32 bits) when standing still or moving. The agent has no data sections, so
    each name is stored into the caller's buffer as immediate words."""
    limit = int(anims['values']['NAME_MAX']['value'], 0)
    body = ['#include "agent.h"', '',
            'u32 anim_layer(u32 i, u32 moving, u32 *tracker, u32 *name, u32 *weight)', '{', '    switch (i) {']

    def emit(anim, weight):
        raw = anim.encode('ascii') + b'\0'
        if len(raw) > limit:
            sys.exit(f'anims: name {anim} is longer than NAME_MAX {limit}')
        raw = raw.ljust((len(raw) + 3) & ~3, b'\0')
        out = [f'name[{k // 4}] = {struct.unpack(">I", raw[k:k + 4])[0]:#010x}u;' for k in range(0, len(raw), 4)]
        out.append(f'*weight = {struct.unpack(">I", struct.pack(">f", weight))[0]:#010x}u;')
        return out
    for i, layer in enumerate(anims['layers']):
        body.append(f'    case {i}: /* {layer["still"][0]} / {layer["moving"][0]} */')
        body.append(f'        *tracker = {int(layer["tracker"], 0):#x}u;')
        body.append('        if (moving) {')
        body += ['            ' + s for s in emit(*layer['moving'][:2])]
        body.append('        } else {')
        body += ['            ' + s for s in emit(*layer['still'][:2])]
        body.append('        }')
        body.append('        return 1;')
    body += ['    default:', '        return 0;', '    }', '}', '']
    return '\n'.join(body)

def tables_source(messages, log):
    """C source for the generated lookups: msg_writer_method(i) (game.json "messages" writer_methods) and
    log_format_reg(source) (game.json "log" hooks)."""
    body = ['#include "agent.h"', '']
    if messages:
        body += ['u32 msg_writer_method(u32 i)', '{', '    switch (i) {']
        for i, m in enumerate(messages.get('writer_methods', [])):
            body.append(f'    case {i}: return {int(m["offset"], 0):#x}u; /* {m["name"]} */')
        body += ['    default: return 0;', '    }', '}', '']
        body += ['u32 msg_serializer(u32 i, u32 *method, u32 *size)', '{', '    switch (i) {']
        for i, m in enumerate(messages.get('serializers', [])):
            if ('function' in m) == ('writer_method' in m):
                raise SystemExit(f'messages serializer {m["name"]}: give exactly one of function / writer_method')
            if 'function' in m:
                code, kind = int(m['function'], 0), 0
            else:
                names = [w['name'] for w in messages.get('writer_methods', [])]
                if m['writer_method'] not in names:
                    raise SystemExit(f'messages serializer {m["name"]}: no writer method {m["writer_method"]}')
                code, kind = int(messages['writer_methods'][names.index(m['writer_method'])]['offset'], 0), 1
            body.append(f'    case {i}: *method = {kind}; *size = {int(m["size"], 0):#x}u; return {code:#x}u; /* {m["name"]} */')
        body += ['    default: return 0;', '    }', '}', '']
    if log:
        body += ['u32 log_format_reg(u32 source)', '{', '    switch (source) {']
        for i, h in enumerate(log['hooks']):
            body.append(f'    case {i}: return {int(h.get("format_reg", 8))}u; /* {h["name"]} */')
        body += ['    default: return 8;', '    }', '}', '']
    return '\n'.join(body)


def log_hook_block(index, original, state_page):
    """Words of one log hook's calloc block: call log_stub_entry (via STATE->log_entry, once the agent has set it)
    with r11 = index and r0 = the return address, then run the hooked function's first instruction. RPCS3 adds the
    branch back to the hooked address + 4."""
    state = int(state_page, 0)
    src = f"""
    stdu  1, -0x70(1)
    mflr  0
    std   0, 0x60(1)
    std   2, 0x28(1)
    lis   12, {state >> 16:#x}
    ori   12, 12, {state & 0xffff:#x}
    lwz   12, {AGENT_LOG_ENTRY_OFFSET:#x}(12)
    cmpwi 12, 0
    beq   1f
    li    11, {index}
    ld    0, 0x60(1)
    mtctr 12
    bctrl
1:  ld    0, 0x60(1)
    mtlr  0
    ld    2, 0x28(1)
    addi  1, 1, 0x70
    .long {original:#x}
"""
    with tempfile.TemporaryDirectory() as t:
        t = pathlib.Path(t)
        (t / 'hook.s').write_text(src)
        subprocess.run(['llvm-mc', '-triple=powerpc64-unknown-linux-gnu', '-filetype=obj', str(t / 'hook.s'), '-o',
                        str(t / 'hook.o')], check=True)
        subprocess.run(['llvm-objcopy', '-O', 'binary', '--only-section=.text', str(t / 'hook.o'), str(t / 'hook.bin')],
                       check=True)
        raw = (t / 'hook.bin').read_bytes()
    return [struct.unpack_from('>I', raw, i)[0] for i in range(0, len(raw), 4)]


def compile_all(game_dir, defines, work, extra_c=()):
    objs = []
    flags = [f'-D{k}={v}' for k, v in defines.items()]
    for s in sorted((ROOT / 'runtime').glob('*.s')):
        o = work / (s.stem + '.s.o')
        subprocess.run(['llvm-mc', '-triple=powerpc64-unknown-linux-gnu', '-filetype=obj', str(s), '-o', str(o)],
                       check=True)
        objs.append(o)
    for c in sorted((ROOT / 'runtime').glob('*.c')) + sorted(game_dir.glob('*.c')) + list(extra_c):
        o = work / (c.parent.name + '-' + c.stem + '.o')
        # Only the mover does float arithmetic, with the PPU's FPU (hook_entry saves f0-f13 and the FPSCR); every
        # other file stays soft-float, so floats never pass between them except as raw bits.
        fpu = ['-mhard-float', '-fno-math-errno'] if c.parent.name == 'runtime' and c.stem == 'mover' else ['-msoft-float']
        subprocess.run(['clang', '--target=powerpc-unknown-linux-gnu', '-mcpu=ppc64', '-O2', '-ffreestanding',
                        '-fno-pic', '-fno-jump-tables', '-fno-asynchronous-unwind-tables', '-fno-unwind-tables',
                        *fpu, '-mno-altivec', '-Wall', '-Werror', f'-I{ROOT / "runtime"}', *flags,
                        '-c', str(c), '-o', str(o)], check=True)
        objs.append(o)
    return objs


def link(paths):
    objs = [Obj(p) for p in paths]
    blob = bytearray()
    placed = []  # (obj, section index, base offset)
    for ob in objs:
        for i, s in enumerate(ob.sh):
            alloc = s['flags'] & 2
            if not alloc or s['size'] == 0:
                continue
            if s['name'] == '.text' or s['name'].startswith('.text.'):
                while len(blob) % 4:
                    blob.append(0)
                placed.append((ob, i, len(blob)))
                blob += ob.d[s['off']:s['off'] + s['size']]
            else:
                sys.exit(f"{ob.path.name}: section {s['name']} ({s['size']} bytes) is not allowed; the agent block "
                         f"can't hold data (see runtime/agent.h)")
    base_of = {(id(ob), i): base for ob, i, base in placed}
    globals_ = {}
    for ob, i, base in placed:
        for sym in ob.syms:
            if sym['shndx'] == i and sym['name'] and sym['bind'] in (1, 2):
                if sym['name'] in globals_:
                    sys.exit(f"symbol {sym['name']} defined twice")
                globals_[sym['name']] = base + sym['value']
    globals_['__blob_end'] = len(blob)

    def value_of(ob, symidx):
        sym = ob.syms[symidx]
        if sym['type'] == 3:  # STT_SECTION
            return base_of[(id(ob), sym['shndx'])]
        if sym['shndx'] not in (0,) and (id(ob), sym['shndx']) in base_of:
            return base_of[(id(ob), sym['shndx'])] + sym['value']
        if sym['name'] in globals_:
            return globals_[sym['name']]
        sys.exit(f"{ob.path.name}: undefined symbol {sym['name']!r}")

    for ob, i, base in placed:
        for off, symidx, typ, addend in ob.relocs(i):
            where = base + off
            target = value_of(ob, symidx) + addend
            word, = struct.unpack_from('>I', blob, where)
            if typ == R_PPC_REL24:
                disp = target - where
                if disp & 3 or not -(1 << 25) <= disp < (1 << 25):
                    sys.exit(f'branch out of range at {where:#x}')
                word = (word & ~0x03fffffc) | (disp & 0x03fffffc)
            elif typ == R_PPC_REL14:
                disp = target - where
                if disp & 3 or not -(1 << 15) <= disp < (1 << 15):
                    sys.exit(f'branch out of range at {where:#x}')
                word = (word & ~0xfffc) | (disp & 0xfffc)
            else:
                sys.exit(f'{ob.path.name}: relocation type {typ} at {where:#x} needs an absolute address inside the '
                         f'block, which is not position-independent')
            struct.pack_into('>I', blob, where, word)
    return blob, globals_


def word_at(eboot, va):
    d = eboot.read_bytes()
    phoff, = struct.unpack_from('>Q', d, 0x20)
    phentsize, phnum = struct.unpack_from('>HH', d, 0x36)
    for i in range(phnum):
        typ, flags, off, vaddr, paddr, filesz, memsz, align = struct.unpack_from('>IIQQQQQQ', d, phoff + i * phentsize)
        if typ == 1 and vaddr <= va < vaddr + filesz:
            return struct.unpack_from('>I', d, off + va - vaddr)[0]
    return None


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('game_dir', type=pathlib.Path)
    ap.add_argument('--bridge', required=True, help='bridge address the agent sends to, ip:port')
    ap.add_argument('--eboot', type=pathlib.Path, help='decrypted EBOOT, to check the hooked instruction')
    ap.add_argument('--out', type=pathlib.Path, help='write the RPCS3 patch here (default: print it)')
    ap.add_argument('--elf-out', type=pathlib.Path, help='write the patched program here, to sign for a real PS3 (needs --eboot)')
    a = ap.parse_args()
    if a.elf_out and not a.eboot:
        ap.error('--elf-out needs --eboot, the program to patch')

    game = json.loads((a.game_dir / 'game.json').read_text())
    hook = int(game['hook']['address'], 16)
    original = int(game['hook']['original'], 16)
    if a.eboot:
        actual = word_at(a.eboot, hook)
        if actual != original:
            sys.exit(f'{a.eboot}: word at {hook:#x} is {actual!r:} not {original:#x}; wrong game version?')
    ip, port = a.bridge.rsplit(':', 1)
    ip_word = struct.unpack('>I', bytes(int(x) for x in ip.split('.')))[0]
    defines = {'AGENT_STATE': game['state_page']['address'] + 'u', 'BRIDGE_IP': f'{ip_word:#x}u',
               'BRIDGE_PORT': str(int(port))}
    defines.update({f'IMPORT_{k}': v + 'u' for k, v in game['imports'].items()})
    seats = game.get('seats')
    if seats:
        defines['SEATS'] = '1'
        defines.update({f'SEAT_{k}': v['value'] + ('u' if v['value'].startswith('0x') else '')
                        for k, v in seats['values'].items()})
    anims = game.get('anims')
    if anims:
        defines['ANIMS'] = '1'
        defines.update({f'ANIM_{k}': v['value'] + ('u' if v['value'].startswith('0x') else '')
                        for k, v in anims['values'].items()})
    messages = game.get('messages')
    if messages:
        defines['MESSAGES'] = '1'
        defines.update({f'MSG_{k}': v['value'] + ('u' if v['value'].startswith('0x') else '')
                        for k, v in messages['values'].items()})
    mover = game.get('mover')
    if mover and mover.get('enabled', True):
        if not messages:
            sys.exit('"mover" needs "messages" (it runs as a seat message operation)')
        defines['MOVER'] = '1'
        defines.update({f'MOVER_{k}': v['value'] + ('u' if v['value'].startswith('0x') else '')
                        for k, v in mover['values'].items()})
        # Floats as raw IEEE bits: the agent has no data section to hold float constants (runtime/mover.c).
        defines.update({f'MOVER_F_{k}': f"{struct.unpack('>I', struct.pack('>f', float(v['value'])))[0]:#010x}u"
                        for k, v in mover['floats'].items()})
    log = game.get('log')
    if log:
        defines['LOG_HOOKS'] = '1'
        defines['LOG_LEVEL_PTR'] = log['level_ptr'] + 'u'
        defines['LOG_LEVEL'] = log['level'] + 'u'
        for h in log['hooks']:
            if a.eboot:
                actual = word_at(a.eboot, int(h['address'], 16))
                if actual != int(h['original'], 16):
                    sys.exit(f"log hook {h['name']}: word at {h['address']} is {actual!r} not {h['original']}")
    patches = game.get('patches', [])
    if a.eboot:
        for p in patches:
            if 'original' in p:
                actual = word_at(a.eboot, int(p['address'], 16))
                if actual != int(p['original'], 16):
                    sys.exit(f"patch {p['name']}: word at {p['address']} is {actual!r} not {p['original']}")
    world = game.get('world')
    world_desc = ''

    with tempfile.TemporaryDirectory() as t:
        t = pathlib.Path(t)
        extra = []
        gen = t / 'gen'
        gen.mkdir()
        if anims:
            (gen / 'anim_gen.c').write_text(anims_source(anims))
            extra.append(gen / 'anim_gen.c')
        if messages or log:
            (gen / 'tables_gen.c').write_text(tables_source(messages, log))
            extra.append(gen / 'tables_gen.c')
        if world:
            src, size = world_source(world)
            (gen / 'world_gen.c').write_text(src)
            extra.append(gen / 'world_gen.c')
            max_records = (WORLD_MTU - 20) // size
            defines.update({'WORLD_BEGIN': world['list']['begin'] + 'u', 'WORLD_END': world['list']['end'] + 'u',
                            'WORLD_FIELDS_SIZE': str(size - 4), 'WORLD_MAX': str(max_records),
                            'WORLD_EVERY': str(int(world.get('every', 1)))})
            layout, _ = world_layout(world)
            state_at = next(off for f, off, _ in layout if f['name'] == 'state')
            defines.update({'WORLD_STATE_AT': str(state_at), 'WORLD_ALIVE': str(int(str(game['seats']['values']['PLAYER_ALIVE']['value']), 0))})
            world_desc = (f'world record {size} bytes: id@0 ' +
                          ' '.join(f"{f['name']}@{off}" for f, off, n in layout) +
                          f'; up to {max_records} records every {world.get("every", 1)} frame(s)')
        blob, syms = link(compile_all(a.game_dir, defines, t, extra))
    if syms.get('hook_entry') != 0:
        sys.exit('hook_entry must be at the start of the block')
    struct.pack_into('>I', blob, syms['hook_original'], original)
    words = [struct.unpack_from('>I', blob, i)[0] for i in range(0, len(blob), 4)]
    # The agent is 32-bit code run in 64-bit mode: a 32-bit rotate-and-mask whose mask wraps (mb > me) copies the
    # low word into the upper half of the register, and an address made from it faults (live 2026-12-08: x & ~0x8000).
    for i, w in enumerate(words):
        if w >> 26 in (20, 21, 23) and (w >> 6) & 31 > (w >> 1) & 31:
            fn = max(((v, k) for k, v in syms.items() if v <= 4 * i and k != '__blob_end'), default=(0, '?'))
            raise SystemExit(f'word {i} (offset {4 * i:#x}, {fn[1]}+{4 * i - fn[0]:#x}): {w:#010x} is a 32-bit rotate with a wrapping mask; '
                             'write the mask without a hole (e.g. x & 0x7fff, not x & ~0x8000)')
    bad = dirty_uses(words, syms)
    if bad:
        raise SystemExit('\n'.join(f'{fn}+{off - syms[fn]:#x} (offset {off:#x}, {w:#010x}): the address may have its upper half set '
                                   '(an overflow or a negative number); index with a plain counter, not a pointer difference '
                                   '(tools/upperhalf.py)' for off, fn, w in bad))

    name = f"BotAgent: in-game agent (bridge {a.bridge})"
    lines = [
        f"{game['ppu_hash']}:",
        f'  "{name}":',
        '    Games:',
        f"      \"{game['game']}\":",
        f"        {game['title_ids'][0]}: [ {game['app_version']} ]",
        '    Author: "BotAgent"',
        f'    Notes: "Built by BotAgent/tools/build.py. Hooks {hook:#x}; agent state page {game["state_page"]["address"]}; '
        f'{len(words)} instructions. Sends relay-protocol messages to {a.bridge}' +
        (f'; {world_desc}' if world_desc else '') + '."',
        '    Patch Version: 1.0',
        '    Patch:',
        *[f"      - [ be32, {int(p['address'], 16):#010x}, {int(p['value'], 16):#010x} ]  # {p['name']}" for p in patches],
        f"      - [ alloc, {game['state_page']['address']}, {game['state_page']['size']} ]",
        f'      - [ calloc, {hook:#010x}, {len(words)} ]',
    ]
    for i, w in enumerate(words):
        sym = next((k for k, v in syms.items() if v == i * 4 and k != '__blob_end'), '')
        lines.append(f'      - [ be32, 0x0, {w:#010x} ]' + (f'  # {sym}' if sym else ''))
    for i, h in enumerate(log['hooks'] if log else []):
        hw = log_hook_block(i, int(h['original'], 16), game['state_page']['address'])
        lines.append(f"      - [ calloc, {int(h['address'], 16):#010x}, {len(hw)} ]  # log hook {i}: {h['name']}")
        lines += [f'      - [ be32, 0x0, {w:#010x} ]' for w in hw]
    text = '\n'.join(lines) + '\n'
    if a.out:
        a.out.write_text(text)
        if world_desc:
            print(world_desc)
        print(f'{a.out}: {len(words)} words, hook {hook:#x}, symbols ' +
              ', '.join(f'{k}@{v:#x}' for k, v in sorted(syms.items(), key=lambda kv: kv[1])))
    elif not a.elf_out:
        print(text, end='')
    if a.elf_out:
        try:
            if a.elf_out.exists() and a.elf_out.samefile(a.eboot):
                raise patch_eboot.PatchError('--elf-out is the input itself; keep your original')
            patch = patch_eboot.pick_patch(patch_eboot.read_patches(text))
            result, manifest = patch_eboot.apply(a.eboot.read_bytes(), patch, patch_eboot.expected_words(game), say=print)
        except patch_eboot.PatchError as e:
            sys.exit(f'{a.eboot}: {e}')
        beside = patch_eboot.write_patched(a.elf_out, result, manifest)
        print(f'{a.elf_out}: patched for a real PS3, SHA-256 {manifest["after"]["sha256"]}; {beside.name} undoes it')


if __name__ == '__main__':
    main()

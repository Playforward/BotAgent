#!/usr/bin/env python3
"""Puts an RPCS3 patch into a decrypted PS3 program (EBOOT.elf), for a real PS3.

    patch_eboot.py <EBOOT.elf> --patch <patch.yml> [--game games/<game>] --out <patched.elf>
    patch_eboot.py <EBOOT.elf> --patch <patch.yml> [--game games/<game>] --verify
    patch_eboot.py <patched.elf> --diff <patched.elf.json>
    patch_eboot.py <patched.elf> --revert <patched.elf.json> --out <EBOOT.elf>

tools/build.py --elf-out does the same in one go. Decrypting your own EBOOT.BIN and signing the result again are done
with other tools (docs/P2P-BOT-PLAYBOOK.md); this one has no keys and wants none.

What RPCS3 makes at run time has to be in the file here:
- a write (be32, utf8, ...) goes to where the program's segments have that address;
- "alloc" (the agent's state page) becomes a writable segment at that very address, empty in the file;
- "calloc" (code) goes into the unused end of the program's own code when it fits there, else into a new executable
  segment behind the program. The hooked instruction becomes a branch to it, and it ends with a branch back.
New segments take the empty program headers that Sony's linker leaves in every program. Nothing that was there moves.

It refuses a program that is not the one the patch was made for: by the hash the patch is filed under, and with --game
also by the instruction at every hook. --force goes on without either. Beside the output it writes <out>.json: every
changed byte, for --diff and --revert.
"""
import argparse
import hashlib
import json
import pathlib
import re
import struct
import sys

PT_LOAD, PF_X, PF_W, PF_R = 1, 1, 2, 4
EM_PPC64 = 21
NOP = 0x60000000
BRANCH_REACH = 1 << 25
USER_END = 0x10000000  # a program's own segments lie below this
WRITES = {'byte': '>B', 'be8': '>B', 'be16': '>H', 'be32': '>I', 'be64': '>Q', 'le16': '<H', 'le32': '<I', 'le64': '<Q',
          'bef32': '>f', 'bef64': '>d', 'lef32': '<f', 'lef64': '<d'}


class PatchError(Exception):
    pass


# ---------- the patch ----------

class Patch:
    """One patch of a file: what it is filed under, its name, and its lines as (type, address, value, comment)."""

    def __init__(self, key, name):
        self.key, self.name, self.lines = key, name, []


LINE = re.compile(r'''^\s*-\s*\[\s*(\w+)\s*,\s*([^,\s]+)\s*,\s*("(?:[^"\\]|\\.)*"|'(?:[^']|'')*'|[^\]]*?)\s*\]\s*(?:\#\s*(.*))?$''')


def read_patches(text):
    """The patches in an RPCS3 patch file. Only what such a file needs is read, not all of YAML."""
    out, key, patch, inside = [], None, None, False
    for number, line in enumerate(text.splitlines(), 1):
        if not line.strip() or line.lstrip().startswith('#'):
            continue
        indent = len(line) - len(line.lstrip())
        if indent == 0:
            key, patch, inside = line.split(':')[0].strip().strip('"\''), None, False
        elif indent == 2 and line.rstrip().endswith(':') and not line.lstrip().startswith('-'):
            patch, inside = Patch(key, line.strip()[:-1].strip('"\'')), False
            out.append(patch)
        elif patch and re.match(r'^\s*Patch:\s*$', line):
            inside = True
        elif inside:
            m = LINE.match(line)
            if not m:
                raise PatchError(f'line {number} is not understood: {line.strip()}')
            kind, where, value, comment = m.groups()
            try:
                address = int(where, 0)
            except ValueError:
                raise PatchError(f'line {number}: {where} is not an address') from None
            patch.lines.append((kind, address, value, (comment or '').strip()))
    return [p for p in out if p.lines]


def pick_patch(patches, name=None):
    found = [p for p in patches if name is None or p.name == name]
    if len(found) == 1:
        return found[0]
    names = ', '.join(f'"{p.name}"' for p in patches) or 'none'
    raise PatchError(f'the file has {"no patch" if not patches else "no such patch" if not found else "more than one patch: say which with --name"} (it has {names})')


def unquote(text):
    if text[:1] == '"':
        return json.loads(text)
    return text[1:-1].replace("''", "'") if text[:1] == "'" else text


def value_bytes(kind, value):
    if kind in ('utf8', 'c_utf8'):
        return unquote(value).encode() + (b'\0' if kind == 'c_utf8' else b'')
    if kind == 'bytes':
        try:
            return bytes.fromhex(re.sub(r'0x|[\s,_]', '', unquote(value)))
        except ValueError:
            raise PatchError(f'bytes, {value}: not hex') from None
    if kind not in WRITES:
        raise PatchError(f'"{kind}" lines are not supported')
    try:
        if kind.lstrip('bl')[:2] == 'ef':
            return struct.pack(WRITES[kind], float(unquote(value)))
        size = struct.calcsize(WRITES[kind])
        number = int(unquote(value), 0)
        if not -(1 << (8 * size - 1)) <= number < 1 << (8 * size):
            raise ValueError
        return struct.pack(WRITES[kind], number & ((1 << (8 * size)) - 1))
    except (ValueError, OverflowError):
        raise PatchError(f'{kind}, {value}: not such a value') from None


def plan(patch):
    """The lines as (writes, pages, blocks): writes (address, bytes, comment), pages (address, size), and blocks
    (hooked address, words, comment). Like RPCS3, the lines after a calloc fill its block until it is full."""
    writes, pages, blocks = [], [], []
    left = 0
    for kind, address, value, comment in patch.lines:
        if kind == 'alloc':
            pages.append((address, int(value, 0)))
        elif kind == 'calloc':
            left = int(value, 0)
            blocks.append((address, [], comment or f'hook at {address:#x}'))
        elif left:
            raw = value_bytes(kind, value)
            if len(raw) != 4:
                raise PatchError(f'{kind} inside a calloc block: only whole instructions go there')
            blocks[-1][1].append(struct.unpack('>I', raw)[0])
            left -= 1
        else:
            writes.append((address, value_bytes(kind, value), comment))
    if left:
        blocks[-1][1].extend([NOP] * left)
    return writes, pages, blocks


# ---------- the program ----------

class Segment:
    SIZE = 56

    def __init__(self, index, raw):
        self.index = index
        self.type, self.flags, self.offset, self.vaddr, self.paddr, self.filesz, self.memsz, self.align = struct.unpack('>IIQQQQQQ', raw)

    def pack(self):
        return struct.pack('>IIQQQQQQ', self.type, self.flags, self.offset, self.vaddr, self.paddr, self.filesz, self.memsz, self.align)

    @property
    def spare(self):
        return self.type == PT_LOAD and not self.memsz and not self.filesz

    def holds(self, address, size=1):
        return self.type == PT_LOAD and self.vaddr <= address and address + size <= self.vaddr + self.memsz

    def __str__(self):
        rights = ''.join(c if self.flags & bit else '-' for c, bit in (('r', PF_R), ('w', PF_W), ('x', PF_X)))
        return f'segment {self.index} {rights} {self.vaddr:#010x}-{self.vaddr + self.memsz:#010x}, file {self.offset:#x}-{self.offset + self.filesz:#x}'


class Program:
    """A big-endian ELF64 for the PS3's PPU, changed in memory."""

    def __init__(self, data):
        if data[:4] == b'SCE\0':
            raise PatchError('this is a signed EBOOT.BIN, not an ELF. Decrypt your own copy first (RPCS3: Utilities > Decrypt PS3 Binaries)')
        if len(data) < 64 or data[:4] != b'\x7fELF':
            raise PatchError('not an ELF file')
        if data[4] != 2 or data[5] != 2 or struct.unpack_from('>H', data, 0x12)[0] != EM_PPC64:
            raise PatchError('not a program for the PS3 (64-bit big-endian PowerPC)')
        self.data = bytearray(data)
        self.phoff, self.shoff = struct.unpack_from('>QQ', data, 0x20)
        phentsize, phnum, self.shentsize, self.shnum = struct.unpack_from('>HHHH', data, 0x36)
        if phentsize != Segment.SIZE or not phnum or self.phoff + phnum * phentsize > len(data):
            raise PatchError('its program headers are damaged')
        self.segments = [Segment(i, data[self.phoff + i * phentsize:][:phentsize]) for i in range(phnum)]
        for s in self.loads():
            if s.offset + s.filesz > len(data) or s.filesz > s.memsz:
                raise PatchError(f'{s} is not in the file: cut short?')

    def loads(self):
        return [s for s in self.segments if s.type == PT_LOAD and s.memsz]

    def rpcs3_hash(self):
        """What RPCS3 files a program's patches under: over its headers and everything it loads."""
        sha = hashlib.sha1()
        for s in self.segments:
            sha.update(struct.pack('>II', s.type, s.flags))
            if s.type == PT_LOAD and s.memsz:
                sha.update(struct.pack('>QQ', s.vaddr, s.memsz))
                sha.update(self.data[s.offset:s.offset + s.filesz])
        return 'PPU-' + sha.hexdigest()

    def offset_of(self, address, size=1):
        """Where an address is in the file, or None."""
        for s in self.loads():
            if s.vaddr <= address and address + size <= s.vaddr + s.filesz:
                return s.offset + address - s.vaddr
        return None

    def read(self, address, size):
        at = self.offset_of(address, size)
        return None if at is None else bytes(self.data[at:at + size])

    def used(self):
        """(start, end, what) of everything in the file."""
        out = [(0, 64, 'the ELF header'), (self.phoff, self.phoff + len(self.segments) * Segment.SIZE, 'the program headers')]
        out += [(s.offset, s.offset + s.filesz, f'segment {s.index}') for s in self.segments if s.filesz]
        if self.shoff and self.shnum:
            out.append((self.shoff, self.shoff + self.shnum * self.shentsize, 'the section headers'))
            for i in range(self.shnum):
                kind, = struct.unpack_from('>I', self.data, self.shoff + i * self.shentsize + 4)
                offset, size = struct.unpack_from('>QQ', self.data, self.shoff + i * self.shentsize + 0x18)
                if kind not in (0, 8) and size:     # neither empty nor .bss
                    out.append((offset, offset + size, f'section {i}'))
        return out

    def why_not_grow(self, segment, filesz):
        """Why a segment's part of the file cannot become this long where it is, or None."""
        start, end = segment.offset + segment.filesz, segment.offset + filesz
        for a, b, what in self.used():
            if a < end and start < b:
                return f'{what} is in the way in the file'
        for s in self.loads():
            if s is not segment and s.vaddr < segment.vaddr + filesz and segment.vaddr + segment.memsz <= s.vaddr:
                return f'{s} is in the way'
        if any(self.data[start:end]):
            return 'there is something behind it in the file'
        return None

    def grow(self, segment, filesz):
        end = segment.offset + filesz
        if end > len(self.data):
            self.data += bytes(end - len(self.data))
        segment.filesz = filesz
        segment.memsz = max(segment.memsz, filesz)
        self.put_header(segment)

    def put_header(self, segment):
        at = self.phoff + segment.index * Segment.SIZE
        self.data[at:at + Segment.SIZE] = segment.pack()

    def add(self, like, vaddr, content, memsz):
        """A new segment with the rights of `like`, at the end of the file."""
        for s in self.loads():
            if s.vaddr < vaddr + memsz and vaddr < s.vaddr + s.memsz:
                raise PatchError(f'{vaddr:#x}-{vaddr + memsz:#x} is taken by {s}')
        if vaddr + memsz > USER_END:
            raise PatchError(f'{vaddr:#x}-{vaddr + memsz:#x} is not in the part of memory a program is loaded to')
        # In the order of their addresses, as the format wants it.
        before = max((s.index for s in self.loads() if s.vaddr < vaddr), default=-1)
        after = min((s.index for s in self.loads() if s.vaddr > vaddr), default=len(self.segments))
        slot = next((s for s in self.segments if s.spare and before < s.index < after), None) or self.new_header()
        if vaddr % like.align:
            raise PatchError(f'a segment cannot start at {vaddr:#x}: it has to be a multiple of {like.align:#x}')
        slot.flags, slot.align = like.flags, like.align
        if content:
            self.data += bytes(-len(self.data) % like.align)
        slot.offset = len(self.data) if content else len(self.data) // like.align * like.align
        slot.vaddr = slot.paddr = vaddr
        slot.filesz, slot.memsz = len(content), memsz
        self.data += content
        self.put_header(slot)
        return slot

    def new_header(self):
        end = self.phoff + len(self.segments) * Segment.SIZE
        taken = [what for a, b, what in self.used() if what != 'the program headers' and not (what == 'segment 0' and a == 0) and a < end + Segment.SIZE and end < b]
        if taken or not self.shnum or any(self.data[end:end + Segment.SIZE]):
            raise PatchError(f'there is no empty program header for a new segment, and no room for one more ({taken[0] if taken else "what follows them is not known"})')
        slot = Segment(len(self.segments), struct.pack('>IIQQQQQQ', PT_LOAD, 0, 0, 0, 0, 0, 0, 0))
        self.segments.append(slot)
        struct.pack_into('>H', self.data, 0x38, len(self.segments))
        return slot

    def check(self):
        """Reads the result again from its bytes and looks for what a loader would trip over."""
        again = Program(bytes(self.data))
        loads = sorted(again.loads(), key=lambda s: s.vaddr)
        for a, b in zip(loads, loads[1:]):
            if a.vaddr + a.memsz > b.vaddr:
                raise PatchError(f'{a} and {b} overlap')
            if a.index > b.index:
                raise PatchError(f'{b} comes before {a}, whose address is lower')
        for s in loads:
            if s.align > 1 and (s.vaddr - s.offset) % s.align:
                raise PatchError(f'{s} is not aligned')
        spans = sorted((s.offset, s.offset + s.filesz, s) for s in loads if s.filesz)
        for (_, end, a), (start, _, b) in zip(spans, spans[1:]):
            if end > start:
                raise PatchError(f'{a} and {b} overlap in the file')
        return again


# ---------- both together ----------

def branch(frm, to):
    if not -BRANCH_REACH <= to - frm < BRANCH_REACH:
        raise PatchError(f'the code at {to:#x} is too far from {frm:#x} for a branch (32 MB)')
    return 0x48000000 | ((to - frm) & 0x03fffffc)


def expected_words(game):
    """{address: (word, what)}: the instructions game.json says are at the places it changes."""
    out = {int(game['hook']['address'], 16): (int(game['hook']['original'], 16), 'the hook')}
    for h in (game.get('log') or {}).get('hooks', []):
        out[int(h['address'], 16)] = (int(h['original'], 16), f'log hook {h["name"]}')
    for p in game.get('patches', []):
        if 'original' in p:
            out[int(p['address'], 16)] = (int(p['original'], 16), p['name'])
    return out


def apply(data, patch, expected=None, force=False, say=lambda line: None):
    """The patched program, and its manifest. PatchError when it cannot or should not be done."""
    original = bytes(data)
    program = Program(original)
    writes, pages, blocks = plan(patch)
    problems = []
    for address, (word, what) in (expected or {}).items():
        found = program.read(address, 4)
        if found is None or struct.unpack('>I', found)[0] != word:
            has = 'nothing' if found is None else f'0x{found.hex()}'
            problems.append(f'{what}: {address:#x} has {has}, not {word:#010x}')
    if patch.key.startswith('PPU-') and program.rpcs3_hash() != patch.key:
        problems.append(f'the program is {program.rpcs3_hash()}, and the patch is for {patch.key}')
    if problems:
        text = 'this is not the program the patch was made for (another version, or patched already):\n  ' + '\n  '.join(problems)
        if not force:
            raise PatchError(text + '\nA patch in the wrong program crashes the game. --force does it all the same.')
        say('warning: ' + text)
    if not writes and not blocks:
        raise PatchError('the patch changes nothing')

    code = next((s for s in program.loads() if s.flags & PF_X), None)
    room = next((s for s in program.loads() if s.flags & PF_W), None)
    if code is None or (pages and room is None):
        raise PatchError('the program has no code segment, or none that can be written')
    where = []

    if blocks:
        size = sum(4 * (len(words) + 1) for _, words, _ in blocks)
        start = (code.vaddr + code.filesz + 15) & ~15
        tail = start + size - code.vaddr
        if code.filesz == code.memsz and program.why_not_grow(code, tail) is None:
            program.grow(code, tail)
            say(f'code: {size} bytes into the unused end of segment {code.index}')
        else:
            start = max(s.vaddr + s.memsz for s in program.loads() if s.vaddr < code.vaddr + BRANCH_REACH)
            start = (start + code.align - 1) // code.align * code.align
            added = program.add(code, start, bytes(size), size)
            say(f'code: {size} bytes, new {added}')
        at = start
        for hook, words, comment in blocks:
            back = at + 4 * len(words)
            body = struct.pack(f'>{len(words) + 1}I', *words, branch(back, hook + 4))
            writes = [*writes, (at, body, f'code for {comment}'), (hook, struct.pack('>I', branch(hook, at)), f'branch to it: {comment}')]
            at = back + 4
    for address, size in pages:
        # Whole pages: a segment is mapped by them.
        say(f'memory: new {program.add(room, address, b"", (size + room.align - 1) // room.align * room.align)}')

    seen = {}
    for address, raw, comment in writes:
        offset = program.offset_of(address, len(raw))
        if offset is None:
            segment = next((s for s in program.loads() if s.holds(address, len(raw))), None)
            if segment is None:
                raise PatchError(f'{address:#x} ({comment or "a write"}) is not in the program')
            # Zero when the game starts, and not in the file: it can only be there if the file has room for it.
            filesz = address + len(raw) - segment.vaddr
            if why := program.why_not_grow(segment, filesz):
                raise PatchError(f'{address:#x} ({comment or "a write"}) is in memory the file has nothing for (.bss), and it cannot be added: {why}')
            program.grow(segment, filesz)
            offset = program.offset_of(address, len(raw))
        for i in range(address, address + len(raw)):
            if i in seen and seen[i] != raw[i - address]:
                raise PatchError(f'the patch writes {i:#x} twice, and differently')
            seen[i] = raw[i - address]
        program.data[offset:offset + len(raw)] = raw
        where.append((address, offset, len(raw), comment))

    again = program.check()
    for address, raw, _ in writes:
        if again.read(address, len(raw)) != raw:
            raise PatchError(f'{address:#x} does not have what was written there')
    result = bytes(program.data)
    for address, offset, size, comment in where:
        s = next(s for s in program.loads() if s.holds(address))
        say(f'  {address:#010x} -> file {offset:#x}, {size} bytes, segment {s.index}' + (f'  ({comment})' if comment else ''))
    manifest = {
        'patch': patch.name, 'made_for': patch.key, 'forced': bool(problems),
        'before': {'sha256': hashlib.sha256(original).hexdigest(), 'size': len(original)},
        'after': {'sha256': hashlib.sha256(result).hexdigest(), 'size': len(result)},
        'changes': [{'offset': f'{a:#x}', 'before': original[a:b].hex(), 'after': result[a:b].hex()} for a, b in differences(original, result)],
        'added': {'offset': f'{len(original):#x}', 'sha256': hashlib.sha256(result[len(original):]).hexdigest()},
    }
    return result, manifest


def differences(old, new, block=4096):
    """(start, end) of what differs in the length both have; bytes less than 8 apart go together."""
    out = []
    for at in range(0, min(len(old), len(new)), block):
        a, b = old[at:at + block], new[at:at + block]
        if a == b:
            continue
        for i in range(min(len(a), len(b))):
            if a[i] != b[i]:
                if out and at + i - out[-1][1] < 8:
                    out[-1][1] = at + i + 1
                else:
                    out.append([at + i, at + i + 1])
    return [tuple(x) for x in out]


def compare(data, manifest):
    """What a manifest says about a file, as lines; and whether it is exactly the patched one."""
    lines = []
    for c in manifest['changes']:
        at, size = int(c['offset'], 16), len(c['after']) // 2
        has = data[at:at + size].hex()
        state = 'patched' if has == c['after'] else 'original' if has == c['before'] else 'something else'
        cut = lambda text: text if len(text) <= 48 else f'{text[:48]}... ({len(text) // 2} bytes)'
        lines.append(f'{at:#x}: {cut(c["before"])} -> {cut(c["after"])}  [{state}]')
    extra = manifest['after']['size'] - manifest['before']['size']
    if extra:
        whole = hashlib.sha256(data[manifest['before']['size']:]).hexdigest() == manifest['added']['sha256']
        lines.append(f'{manifest["added"]["offset"]}: {extra} bytes added  [{"patched" if whole else "not there" if len(data) <= manifest["before"]["size"] else "something else"}]')
    return lines, hashlib.sha256(data).hexdigest() == manifest['after']['sha256']


def revert(data, manifest):
    if hashlib.sha256(data).hexdigest() != manifest['after']['sha256']:
        raise PatchError('this file is not the one the manifest was written for')
    out = bytearray(data[:manifest['before']['size']])
    for c in manifest['changes']:
        raw = bytes.fromhex(c['before'])
        out[int(c['offset'], 16):int(c['offset'], 16) + len(raw)] = raw
    if hashlib.sha256(out).hexdigest() != manifest['before']['sha256']:
        raise PatchError('the result is not the original: the manifest is damaged')
    return bytes(out)


def write_patched(out, result, manifest):
    """The program and, beside it, its manifest."""
    out = pathlib.Path(out)
    out.write_bytes(result)
    beside = out.with_name(out.name + '.json')
    beside.write_text(json.dumps(manifest, indent=1) + '\n')
    return beside


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('elf', type=pathlib.Path, help='your decrypted EBOOT.elf')
    ap.add_argument('--patch', type=pathlib.Path, help='RPCS3 patch file, as tools/build.py writes it')
    ap.add_argument('--name', help='which patch, when the file has more than one')
    ap.add_argument('--game', type=pathlib.Path, help="the game's folder (games/<game>): checks the instruction at every hook")
    ap.add_argument('--out', type=pathlib.Path, help='write the result here; never over the input')
    ap.add_argument('--verify', action='store_true', help='do everything but write: shows where each part goes')
    ap.add_argument('--force', action='store_true', help='go on although this is not the program the patch is for')
    ap.add_argument('--diff', type=pathlib.Path, metavar='MANIFEST', help='show every changed byte and what this file has there')
    ap.add_argument('--revert', type=pathlib.Path, metavar='MANIFEST', help='make the original again')
    a = ap.parse_args(argv)
    if sum(map(bool, (a.patch, a.diff, a.revert))) != 1:
        ap.error('give one of --patch, --diff and --revert')
    try:
        data = a.elf.read_bytes()
        if a.out and a.out.exists() and a.out.samefile(a.elf):
            raise PatchError('--out is the input itself; keep your original')
        if a.diff:
            lines, same = compare(data, json.loads(a.diff.read_text()))
            print('\n'.join(lines))
            print('This is exactly the patched file.' if same else 'This is not the patched file.')
            return 0 if same else 1
        if not a.out and not a.verify:
            ap.error('give --out, or --verify to only look')
        if a.revert:
            result = revert(data, json.loads(a.revert.read_text()))
            if not a.verify:
                a.out.write_bytes(result)
            print(f'SHA-256 {hashlib.sha256(result).hexdigest()}, as it was')
            return 0
        patch = pick_patch(read_patches(a.patch.read_text()), a.name)
        expected = expected_words(json.loads((a.game / 'game.json').read_text())) if a.game else None
        result, manifest = apply(data, patch, expected, a.force, print)
        print(f'before: {manifest["before"]["size"]} bytes, SHA-256 {manifest["before"]["sha256"]}')
        print(f'after:  {manifest["after"]["size"]} bytes, SHA-256 {manifest["after"]["sha256"]}')
        if a.verify:
            print('Everything fits. Nothing was written.')
        else:
            print(f'{a.out} and {write_patched(a.out, result, manifest).name} written. Sign the first for your console; keep the second to undo it.')
        return 0
    except (PatchError, OSError, KeyError, json.JSONDecodeError) as e:
        print(f'patch_eboot: {e}', file=sys.stderr)
        return 1


if __name__ == '__main__':
    sys.exit(main())

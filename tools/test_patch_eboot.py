#!/usr/bin/env python3
"""Tests of patch_eboot.py, on made-up programs.   python3 -m unittest discover -s tools -p "test_*.py" """
import contextlib
import hashlib
import io
import json
import pathlib
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest

HERE = pathlib.Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import patch_eboot as pe  # noqa: E402

GCI = HERE.parent / 'games' / 'gci'
TEXT, DATA = 0x400005, 0x600006     # the rights the PS3's linker gives code and data


def program(text_size=0x4000, text_memory=None, data_at=0x20000, data_size=0x100, data_memory=0x900, spares=3, words=None, sections=True, after=b'debug notes'):
    """A program as the PS3's linker lays one out: code at 0x10000 with the headers in front, data on the next 64 KB of
    the file, empty segments for more, then sections that are not loaded and the section headers."""
    data_offset = (text_size + 0xffff) // 0x10000 * 0x10000
    heads = [(1, TEXT, 0, 0x10000, text_size, text_memory or text_size, 0x10000), (1, DATA, data_offset, data_at, data_size, data_memory, 0x10000)]
    heads += [(1, flags, data_offset + data_size, 0, 0, 0, 0x10000) for flags in (4, 6, 0x6600006)[:spares]]
    heads.append((7, 4, data_offset, data_at, 8, 0x10, 8))
    d = bytearray(data_offset + data_size)
    first = 0x40 + 56 * len(heads)
    for i in range(first, text_size, 4):
        struct.pack_into('>I', d, i, 0x38600000 | i >> 2 & 0x7fff)     # li r3, n
    d[data_offset:] = bytes((7 * i + 1) & 255 for i in range(data_size))
    for address, word in (words or {}).items():
        struct.pack_into('>I', d, address - 0x10000, word)
    note = len(d)
    d += after + bytes(-(len(d) + len(after)) % 8)
    shoff, table = len(d), []
    if sections:
        table = [(0, 0, 0, 0, 0), (1, 6, 0x10000 + first, first, text_size - first), (1, 3, data_at, data_offset, data_size),
                 (8, 3, data_at + data_size, note, data_memory - data_size), (1, 0, 0, note, len(after))]
        for kind, flags, address, offset, size in table:
            d += struct.pack('>IIQQQQIIQQ', 0, kind, flags, address, offset, size, 0, 0, 4, 0)
    d[:64] = struct.pack('>4s12sHHIQQQIHHHHHH', b'\x7fELF', b'\x02\x02\x01\x66' + bytes(8), 2, 21, 1, 0x20000, 0x40, shoff if sections else 0, 0, 64, 56, len(heads), 64, len(table), 0)
    for i, (kind, flags, offset, address, size, memory, align) in enumerate(heads):
        struct.pack_into('>IIQQQQQQ', d, 0x40 + 56 * i, kind, flags, offset, address, address, size, memory, align)
    return bytes(d)


def patch_text(elf, *lines, key=None):
    key = key or pe.Program(elf).rpcs3_hash()
    return '\n'.join([f'{key}:', '  "Test: a patch":', '    Games:', '      "A game":', '        TEST00000: [ 01.00 ]', '    Author: "x"',
                      '    Notes: "colons: and [ brackets ]"', '    Patch Version: 1.0', '    Patch:', *(f'      - [ {line} ]' for line in lines)]) + '\n'


def run(elf, *lines, expected=None, force=False, key=None):
    return pe.apply(elf, pe.pick_patch(pe.read_patches(patch_text(elf, *lines, key=key))), expected, force)


def word(raw):
    return struct.unpack('>I', raw)[0]


def branch_target(at, w):
    assert w >> 26 == 18 and not w & 3, hex(w)
    return at + ((w & 0x3fffffc) - ((w & 0x2000000) << 1))


class Writes(unittest.TestCase):
    def test_every_kind_across_segments(self):
        elf = program()
        out, manifest = run(elf, 'be32, 0x00010400, 0x60000000', 'be64, 0x20010, 0x0102030405060708', 'be16, 0x20020, 0xbeef', 'be8, 0x20022, 7', 'byte, 0x20023, 0xff',
                            'le32, 0x20024, 0x11223344', 'bef32, 0x20028, 1.5', 'utf8, 0x20030, "h\\u00e9, ]#"', 'c_utf8, 0x20040, "hi"', "bytes, 0x20050, 'de ad be ef 01'", 'be32, 0x20060, -1')
        self.assertEqual(out[0x400:0x404], b'\x60\0\0\0')
        at = 0x10000        # the data's place in the file
        self.assertEqual(out[at + 0x10:at + 0x18], bytes(range(1, 9)))
        self.assertEqual(out[at + 0x20:at + 0x2c], bytes.fromhex('beef07ff443322113fc00000'))
        self.assertEqual(out[at + 0x30:at + 0x36], 'hé, ]#'.encode()[:6])
        self.assertEqual(out[at + 0x40:at + 0x43], b'hi\0')
        self.assertEqual(out[at + 0x50:at + 0x55], bytes.fromhex('deadbeef01'))
        self.assertEqual(out[at + 0x60:at + 0x64], b'\xff' * 4)
        self.assertEqual(len(out), len(elf))
        changed = {i for a, b in pe.differences(elf, out) for i in range(a, b)}
        self.assertTrue(all(elf[i] == out[i] for i in range(len(elf)) if i not in changed))
        self.assertLess(len(changed), 80)
        self.assertEqual(manifest['after']['sha256'], hashlib.sha256(out).hexdigest())

    def test_what_cannot_be_written(self):
        elf = program()
        for line, why in (('be32, 0x5000000, 1', 'not in the program'), ('be32, 0x20400, 1', '.bss'), ('be16, 0x10400, 0x10000', 'not such a value'), ('be32, 0x10400, x', 'not such a value'),
                          ('jump, 0x10400, 0x10500', 'not supported'), ('bytes, 0x10400, xyz', 'not hex'), ('be32, here, 1', 'not an address')):
            with self.subTest(line), self.assertRaisesRegex(pe.PatchError, why):
                run(elf, line)
        with self.assertRaisesRegex(pe.PatchError, 'twice'):
            run(elf, 'be32, 0x10400, 1', 'be32, 0x10402, 2')

    def test_bss_when_the_file_has_room(self):
        elf = program(sections=False, after=b'')
        out, _ = run(elf, 'be32, 0x20400, 0x01020304')
        self.assertEqual(pe.Program(out).read(0x20400, 4), bytes([1, 2, 3, 4]))
        self.assertEqual(pe.Program(out).read(0x20100, 0x300), bytes(0x300))
        self.assertEqual(pe.Program(out).segments[1].memsz, 0x900)


class Versions(unittest.TestCase):
    HOOK = {0x10800: (0xf821f921, 'the hook')}

    def test_the_right_program(self):
        elf = program(words={0x10800: 0xf821f921})
        out, manifest = run(elf, 'calloc, 0x10800, 1', 'be32, 0x0, 0xf821f921', expected=self.HOOK)
        self.assertFalse(manifest['forced'])
        self.assertNotEqual(out, elf)

    def test_the_wrong_one_and_one_patched_before(self):
        right, wrong = program(words={0x10800: 0xf821f921}), program()
        lines = 'calloc, 0x10800, 1', 'be32, 0x0, 0xf821f921'
        with self.assertRaisesRegex(pe.PatchError, r'the hook: 0x10800 has 0x38600200, not 0xf821f921'):
            run(wrong, *lines, expected=self.HOOK)
        patched, _ = run(right, *lines, expected=self.HOOK)
        key = pe.Program(right).rpcs3_hash()
        with self.assertRaisesRegex(pe.PatchError, 'patched already'):
            run(patched, *lines, expected=self.HOOK, key=key)
        with self.assertRaisesRegex(pe.PatchError, 'the patch is for PPU-'):      # also without game.json
            run(patched, *lines, key=key)
        out, manifest = run(wrong, *lines, expected=self.HOOK, force=True)
        self.assertTrue(manifest['forced'])
        self.assertNotEqual(out, wrong)

    def test_files_that_are_no_program(self):
        good = program()
        for data, why in ((b'SCE\0' + bytes(200), 'Decrypt'), (b'', 'not an ELF'), (b'MZ' + bytes(200), 'not an ELF'), (good[:4] + b'\1' + good[5:], 'not a program for the PS3'),
                          (good[:0x12] + b'\0\x3e' + good[0x14:], 'not a program for the PS3'), (good[:0x3000], 'cut short'), (good[:100], 'damaged')):
            with self.subTest(why), self.assertRaisesRegex(pe.PatchError, why):
                pe.Program(data)


class Code(unittest.TestCase):
    LINES = ('alloc, 0x0f000000, 0x10000', 'calloc, 0x10800, 3', 'be32, 0x0, 0x11111111', 'be32, 0x0, 0x22222222', 'be32, 0x0, 0x33333333', 'be32, 0x10900, 0x44444444',
             'calloc, 0x10a00, 2', 'be32, 0x0, 0x55555555')

    def follow(self, out, hook, words):
        p = pe.Program(out)
        start = branch_target(hook, word(p.read(hook, 4)))
        self.assertEqual([word(p.read(start + 4 * i, 4)) for i in range(len(words))], words)
        back = start + 4 * len(words)
        self.assertEqual(branch_target(back, word(p.read(back, 4))), hook + 4)
        return next(s for s in p.loads() if s.holds(start))

    def valid(self, elf, out):
        p = pe.Program(out).check()
        old = pe.Program(elf)
        for a, b in zip(old.segments, p.segments):
            if not a.spare and a.type == 1 and a.index:
                self.assertEqual(a.pack(), b.pack())        # nothing that was there moved
        self.assertEqual((p.shoff, p.shnum), (old.shoff, old.shnum))
        self.assertEqual(out[p.shoff:p.shoff + p.shnum * 64], elf[p.shoff:p.shoff + p.shnum * 64])
        return p

    def test_into_the_unused_end_of_the_code(self):
        elf = program()
        out, _ = run(elf, *self.LINES)
        p = self.valid(elf, out)
        self.assertEqual(self.follow(out, 0x10800, [0x11111111, 0x22222222, 0x33333333]).index, 0)
        self.follow(out, 0x10a00, [0x55555555, pe.NOP])     # RPCS3 fills the rest of a block with nops
        self.assertEqual(word(p.read(0x10900, 4)), 0x44444444)
        self.assertEqual(p.segments[0].filesz, p.segments[0].memsz)
        page = next(s for s in p.loads() if s.vaddr == 0x0f000000)
        self.assertEqual((page.flags, page.filesz, page.memsz), (DATA, 0, 0x10000))
        self.assertEqual(len(out), len(elf))

    def test_a_segment_of_its_own(self):
        elf = program(text_size=0xfff0)
        out, _ = run(elf, *self.LINES)
        p = self.valid(elf, out)
        s = self.follow(out, 0x10800, [0x11111111, 0x22222222, 0x33333333])
        self.assertEqual((s.index, s.vaddr, s.flags & 7), (2, 0x30000, pe.PF_R | pe.PF_X))
        self.assertEqual((s.offset % s.align, s.offset >= len(elf)), (0, True))
        self.assertEqual([x.vaddr for x in p.loads()], sorted(x.vaddr for x in p.loads()))
        self.assertEqual(len(p.segments), len(pe.Program(elf).segments))

    def test_a_new_header_when_there_is_no_empty_one(self):
        with self.assertRaisesRegex(pe.PatchError, 'no empty program header'):
            run(program(text_size=0xfff0, spares=0), *self.LINES)       # the code starts right behind the headers
        elf = bytearray(program(text_size=0xfff0, spares=0))
        p = pe.Program(bytes(elf))
        first = 0x40 + 56 * len(p.segments)
        elf[first:first + 112] = bytes(112)
        struct.pack_into('>QQQ', elf, p.shoff + 64 + 0x10, 0x10000 + first + 112, first + 112, 0xfff0 - first - 112)
        out, _ = run(bytes(elf), *self.LINES)
        self.assertEqual(len(self.valid(bytes(elf), out).segments), len(p.segments) + 2)
        self.follow(out, 0x10800, [0x11111111, 0x22222222, 0x33333333])

    def test_what_does_not_fit(self):
        with self.assertRaisesRegex(pe.PatchError, 'is taken by segment 1'):
            run(program(), 'alloc, 0x20000, 0x1000', 'be32, 0x10800, 1')
        with self.assertRaisesRegex(pe.PatchError, 'part of memory'):
            run(program(), 'alloc, 0x10000000, 0x1000', 'be32, 0x10800, 1')
        with self.assertRaisesRegex(pe.PatchError, 'multiple of'):
            run(program(), 'alloc, 0x0f000100, 0x1000', 'be32, 0x10800, 1')
        with self.assertRaisesRegex(pe.PatchError, 'too far'):
            run(program(text_size=0xfff0, data_at=0x1ff0000, data_memory=0x30000), 'calloc, 0x10800, 9')
        with self.assertRaisesRegex(pe.PatchError, 'no empty program header'):
            run(program(spares=1), 'alloc, 0x0f000000, 0x10000', 'alloc, 0x0e000000, 0x10000', 'be32, 0x10800, 1')


class Tool(unittest.TestCase):
    def setUp(self):
        t = tempfile.TemporaryDirectory()
        self.addCleanup(t.cleanup)
        self.dir = pathlib.Path(t.name)
        self.elf = self.dir / 'EBOOT.elf'
        self.elf.write_bytes(program(text_size=0xfff0))
        self.yml = self.dir / 'p.yml'
        self.yml.write_text(patch_text(self.elf.read_bytes(), *Code.LINES))
        self.out = self.dir / 'patched.elf'

    def tool(self, *args):
        said, wrong = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(said), contextlib.redirect_stderr(wrong):
            code = pe.main([str(a) for a in args])
        return code, said.getvalue() + wrong.getvalue()

    def test_there_and_back(self):
        before = self.elf.read_bytes()
        code, said = self.tool(self.elf, '--patch', self.yml, '--verify')
        self.assertEqual((code, sorted(p.name for p in self.dir.iterdir())), (0, ['EBOOT.elf', 'p.yml']))
        self.assertIn('0x00010800 -> file 0x800, 4 bytes, segment 0', said)
        self.assertIn(hashlib.sha256(before).hexdigest(), said)

        self.assertEqual(self.tool(self.elf, '--patch', self.yml, '--out', self.out)[0], 0)
        manifest = self.dir / 'patched.elf.json'
        self.assertIn(hashlib.sha256(self.out.read_bytes()).hexdigest(), said)
        code, said = self.tool(self.out, '--diff', manifest)
        self.assertEqual(code, 0)
        self.assertIn('0x900: 38600240 -> 44444444  [patched]', said)
        self.assertEqual((self.tool(self.elf, '--diff', manifest)[0], self.tool(self.elf, '--diff', manifest)[1].count('[original]') > 3), (1, True))

        back = self.dir / 'back.elf'
        self.assertEqual(self.tool(self.out, '--revert', manifest, '--out', back)[0], 0)
        self.assertEqual(back.read_bytes(), before)
        self.assertEqual(self.elf.read_bytes(), before)
        code, said = self.tool(self.elf, '--revert', manifest, '--out', back)
        self.assertEqual((code, 'not the one' in said), (1, True))

    def test_it_never_writes_over_the_original(self):
        code, said = self.tool(self.elf, '--patch', self.yml, '--out', self.elf)
        self.assertEqual((code, 'keep your original' in said), (1, True))

    def test_more_than_one_patch_in_a_file(self):
        self.yml.write_text(self.yml.read_text() + '  "Another":\n    Patch:\n      - [ be32, 0x10900, 0x1 ]  # one\n')
        self.assertIn('--name', self.tool(self.elf, '--patch', self.yml, '--verify')[1])
        code, said = self.tool(self.elf, '--patch', self.yml, '--name', 'Another', '--verify')
        self.assertEqual((code, said.count(' -> file ')), (0, 1))


@unittest.skipUnless(shutil.which('clang') and shutil.which('llvm-mc') and shutil.which('llvm-objcopy'), 'needs clang and llvm')
class GothamCityImpostors(unittest.TestCase):
    """The real agent, in a made-up program with that game's layout and the instructions it hooks."""

    def test_the_built_agent_reads_back_as_built(self):
        game = json.loads((GCI / 'game.json').read_text())
        expected = pe.expected_words(game)
        elf = program(text_size=0x17de268, data_at=0x17f0000, data_size=0x12f124, data_memory=0x337318, words={a: w for a, (w, _) in expected.items()})
        with tempfile.TemporaryDirectory() as t:
            t = pathlib.Path(t)
            (t / 'EBOOT.elf').write_bytes(elf)
            build = [sys.executable, str(HERE / 'build.py'), str(GCI), '--bridge', '192.0.2.1:31400', '--eboot', str(t / 'EBOOT.elf'), '--out', str(t / 'agent.yml')]
            subprocess.run(build, check=True, capture_output=True)
            text = (t / 'agent.yml').read_text()
            r = subprocess.run([*build, '--elf-out', str(t / 'patched.elf')], capture_output=True, text=True)
            # The made-up program is not the real one, and that is told.
            self.assertNotEqual(r.returncode, 0)
            self.assertIn('another version', r.stderr)
            self.assertFalse((t / 'patched.elf').exists())
            self.assertEqual((t / 'agent.yml').read_text(), text)      # --out is as before

        patch = pe.pick_patch(pe.read_patches(text))
        self.assertEqual(patch.key, game['ppu_hash'])
        patch.key = pe.Program(elf).rpcs3_hash()
        out, manifest = pe.apply(elf, patch, expected)
        self.assertFalse(manifest['forced'])
        p = pe.Program(out).check()
        writes, pages, blocks = pe.plan(patch)
        self.assertEqual(sum(len(w) for _, w, _ in blocks) + len(writes), text.count('be32, '))
        self.assertEqual({h for h, _, _ in blocks}, {int(game['hook']['address'], 16)} | {int(h['address'], 16) for h in game['log']['hooks']})
        for address, raw, _ in writes:
            self.assertEqual(p.read(address, len(raw)), raw)
        for hook, words, _ in blocks:
            start = branch_target(hook, word(p.read(hook, 4)))
            self.assertEqual(p.read(start, 4 * len(words)), struct.pack(f'>{len(words)}I', *words))
            self.assertEqual(branch_target(start + 4 * len(words), word(p.read(start + 4 * len(words), 4))), hook + 4)
            self.assertTrue(next(s for s in p.loads() if s.holds(start)).flags & pe.PF_X)
        for address, size in pages:
            s = next(s for s in p.loads() if s.holds(address, size))
            self.assertEqual((s.flags & 7, s.filesz), (pe.PF_R | pe.PF_W, 0))
        self.assertEqual(pe.revert(out, manifest), elf)


if __name__ == '__main__':
    unittest.main()

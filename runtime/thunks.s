# BotAgent runtime thunks (PowerPC 64-bit instructions; the PPU runs in 64-bit mode).
# Assembled with llvm-mc -triple=powerpc64-unknown-linux-gnu, linked by tools/build.py.
#
# The block starts with hook_entry: RPCS3's calloc (or the EBOOT patcher) branches here instead of running the
# hooked instruction. hook_entry saves the hooked function's argument registers, calls agent_tick(r3), restores
# everything, runs the hooked instruction (patched in by build.py at hook_original) and branches to
# __blob_end, which is the calloc block's return slot (a branch back to hook + 4).

#
# The C code is 32-bit: it saves and restores only the low halves of r14-r31. The game's 64-bit code may keep
# values in the upper halves, so hook_entry saves all 64 bits of r14-r31 itself.
#
# The mover (runtime/mover.c) uses the FPU, and the hooked function may hold its own float arguments in f1-f13
# (GCI's server update is hooked at its first instruction), so hook_entry also saves f0-f13 and the FPSCR
# (2026-12-17). f14-f31 are saved by the C code that uses them.

    .text
    .globl hook_entry
hook_entry:
    stdu  1, -0x200(1)
    mflr  0
    std   0, 0x170(1)
    std   2, 0x28(1)
    std   3, 0x30(1)
    std   4, 0x38(1)
    std   5, 0x40(1)
    std   6, 0x48(1)
    std   7, 0x50(1)
    std   8, 0x58(1)
    std   9, 0x60(1)
    std   10, 0x68(1)
    mfcr  0
    stw   0, 0x70(1)
    std   14, 0x78(1)
    std   15, 0x80(1)
    std   16, 0x88(1)
    std   17, 0x90(1)
    std   18, 0x98(1)
    std   19, 0xa0(1)
    std   20, 0xa8(1)
    std   21, 0xb0(1)
    std   22, 0xb8(1)
    std   23, 0xc0(1)
    std   24, 0xc8(1)
    std   25, 0xd0(1)
    std   26, 0xd8(1)
    std   27, 0xe0(1)
    std   28, 0xe8(1)
    std   29, 0xf0(1)
    std   30, 0xf8(1)
    std   31, 0x100(1)
    stfd  0, 0x180(1)
    stfd  1, 0x188(1)
    stfd  2, 0x190(1)
    stfd  3, 0x198(1)
    stfd  4, 0x1a0(1)
    stfd  5, 0x1a8(1)
    stfd  6, 0x1b0(1)
    stfd  7, 0x1b8(1)
    stfd  8, 0x1c0(1)
    stfd  9, 0x1c8(1)
    stfd  10, 0x1d0(1)
    stfd  11, 0x1d8(1)
    stfd  12, 0x1e0(1)
    stfd  13, 0x1e8(1)
    mffs  0
    stfd  0, 0x1f0(1)
    bl    agent_tick
    lfd   0, 0x1f0(1)
    mtfsf 0xff, 0
    lfd   0, 0x180(1)
    lfd   1, 0x188(1)
    lfd   2, 0x190(1)
    lfd   3, 0x198(1)
    lfd   4, 0x1a0(1)
    lfd   5, 0x1a8(1)
    lfd   6, 0x1b0(1)
    lfd   7, 0x1b8(1)
    lfd   8, 0x1c0(1)
    lfd   9, 0x1c8(1)
    lfd   10, 0x1d0(1)
    lfd   11, 0x1d8(1)
    lfd   12, 0x1e0(1)
    lfd   13, 0x1e8(1)
    ld    14, 0x78(1)
    ld    15, 0x80(1)
    ld    16, 0x88(1)
    ld    17, 0x90(1)
    ld    18, 0x98(1)
    ld    19, 0xa0(1)
    ld    20, 0xa8(1)
    ld    21, 0xb0(1)
    ld    22, 0xb8(1)
    ld    23, 0xc0(1)
    ld    24, 0xc8(1)
    ld    25, 0xd0(1)
    ld    26, 0xd8(1)
    ld    27, 0xe0(1)
    ld    28, 0xe8(1)
    ld    29, 0xf0(1)
    ld    30, 0xf8(1)
    ld    31, 0x100(1)
    lwz   0, 0x70(1)
    mtcrf 0xff, 0
    ld    3, 0x30(1)
    ld    4, 0x38(1)
    ld    5, 0x40(1)
    ld    6, 0x48(1)
    ld    7, 0x50(1)
    ld    8, 0x58(1)
    ld    9, 0x60(1)
    ld    10, 0x68(1)
    ld    2, 0x28(1)
    ld    0, 0x170(1)
    mtlr  0
    addi  1, 1, 0x200
    .globl hook_original
hook_original:
    .long 0                  # replaced by build.py with the hooked instruction
    b     __blob_end

# s32 bb_call(u32 code, u32 a0..a5): call a plain entry point (import stub or game function using the game's
# TOC, which r2 still holds: the C code never touches r2). The frame is 64-bit ABI shaped: back chain at 0, the
# callee may store LR at 16 and the TOC at 40 (import stubs do), and parameters from 48.
    .globl bb_call
bb_call:
    stdu  1, -0x90(1)
    mflr  0
    std   0, 0x80(1)
    std   2, 0x28(1)
    clrldi 3, 3, 32
    mtctr 3
    # The agent is 32-bit code: a register's upper half may hold anything (live 2026-12-08: 0xa8_36262a68 reached
    # the loadout writer as an address and crashed it). Game code takes pointers as 64-bit, so zero-extend each.
    clrldi 3, 4, 32
    clrldi 4, 5, 32
    clrldi 5, 6, 32
    clrldi 6, 7, 32
    clrldi 7, 8, 32
    clrldi 8, 9, 32
    bctrl
    ld    2, 0x28(1)
    ld    0, 0x80(1)
    mtlr  0
    addi  1, 1, 0x90
    blr

# s32 bb_call_opd(u32 opd, u32 a0..a5): call through an OPD descriptor {entry, toc}.
    .globl bb_call_opd
bb_call_opd:
    stdu  1, -0x90(1)
    mflr  0
    std   0, 0x80(1)
    std   2, 0x28(1)
    clrldi 3, 3, 32
    lwz   0, 0(3)
    lwz   2, 4(3)
    mtctr 0
    # The agent is 32-bit code: a register's upper half may hold anything (live 2026-12-08: 0xa8_36262a68 reached
    # the loadout writer as an address and crashed it). Game code takes pointers as 64-bit, so zero-extend each.
    clrldi 3, 4, 32
    clrldi 4, 5, 32
    clrldi 5, 6, 32
    clrldi 6, 7, 32
    clrldi 7, 8, 32
    clrldi 8, 9, 32
    bctrl
    ld    2, 0x28(1)
    ld    0, 0x80(1)
    mtlr  0
    addi  1, 1, 0x90
    blr

# log_stub_entry: the shared entry of the log hooks. Each hooked function's own calloc block (written by
# tools/build.py from game.json "log" hooks) runs first: it reads STATE->log_entry (this address, set by the agent),
# and if set calls here with r11 = the hook's index and r0 = the hooked function's return address, every argument
# register as the caller left it. This saves everything, calls log_hook(source, caller, &saved r3..r10) and returns
# to the block, which then runs the hooked function's first instruction and carries on. Runs on any thread.
    .globl log_stub_entry
log_stub_entry:
    stdu  1, -0x180(1)
    std   0, 0x110(1)            # the hooked function's return address
    mflr  0
    std   0, 0x170(1)
    std   2, 0x28(1)
    std   3, 0x30(1)
    std   4, 0x38(1)
    std   5, 0x40(1)
    std   6, 0x48(1)
    std   7, 0x50(1)
    std   8, 0x58(1)
    std   9, 0x60(1)
    std   10, 0x68(1)
    mfcr  0
    stw   0, 0x70(1)
    std   14, 0x78(1)
    std   15, 0x80(1)
    std   16, 0x88(1)
    std   17, 0x90(1)
    std   18, 0x98(1)
    std   19, 0xa0(1)
    std   20, 0xa8(1)
    std   21, 0xb0(1)
    std   22, 0xb8(1)
    std   23, 0xc0(1)
    std   24, 0xc8(1)
    std   25, 0xd0(1)
    std   26, 0xd8(1)
    std   27, 0xe0(1)
    std   28, 0xe8(1)
    std   29, 0xf0(1)
    std   30, 0xf8(1)
    std   31, 0x100(1)
    mr    3, 11
    lwz   4, 0x114(1)            # low word of the return address (addresses are below 2^31)
    addi  5, 1, 0x30
    bl    log_hook
    ld    14, 0x78(1)
    ld    15, 0x80(1)
    ld    16, 0x88(1)
    ld    17, 0x90(1)
    ld    18, 0x98(1)
    ld    19, 0xa0(1)
    ld    20, 0xa8(1)
    ld    21, 0xb0(1)
    ld    22, 0xb8(1)
    ld    23, 0xc0(1)
    ld    24, 0xc8(1)
    ld    25, 0xd0(1)
    ld    26, 0xd8(1)
    ld    27, 0xe0(1)
    ld    28, 0xe8(1)
    ld    29, 0xf0(1)
    ld    30, 0xf8(1)
    ld    31, 0x100(1)
    lwz   0, 0x70(1)
    mtcrf 0xff, 0
    ld    3, 0x30(1)
    ld    4, 0x38(1)
    ld    5, 0x40(1)
    ld    6, 0x48(1)
    ld    7, 0x50(1)
    ld    8, 0x58(1)
    ld    9, 0x60(1)
    ld    10, 0x68(1)
    ld    2, 0x28(1)
    ld    0, 0x170(1)
    mtlr  0
    addi  1, 1, 0x180
    blr

# u32 log_entry_addr(void): the run-time address of log_stub_entry (the block is position-independent).
    .globl log_entry_addr
log_entry_addr:
    mflr  0
    bl    1f
1:  mflr  3
    mtlr  0
    addi  3, 3, log_stub_entry - 1b
    blr

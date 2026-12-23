/* The mover as the console runs it: its PowerPC code out of a built patch, interpreted with 64-bit registers, in place
 * of a native build of runtime/mover.c. tools/movertest.sh and tools/worldsim.sh link this instead of mover.c when given
 * PPC=<patch.yml>.
 *
 * Why: the agent is 32-bit code run in 64-bit mode, so a value that overflows 32 bits keeps its upper half and an
 * address made from it faults. No native build can show that (it crashed the host on 2026-12-08 and 2026-12-22). Every
 * load and store is checked here: an address over 32 bits, or outside what the agent may touch, stops the test with the
 * instruction and its symbol. What the architecture leaves undefined (the upper half after mulhwu and divwu, every
 * register a call may change) is filled with rubbish.
 *
 * The functions mover.c calls (seat_*, bb_call_opd) are the test's own. ppc_image.h (tools/ppcimage.py): the block and
 * its symbols. Only the instructions the block uses are here; an unknown one stops the test.
 */
#include <math.h>
#include <stddef.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include "agent.h"
#include "ppc_image.h"

typedef unsigned long long u64;
typedef long long s64;

#define CODE 0x01b30000u
#define STACK 0xd0000000u
#define STACK_SIZE 0x40000u
#define ARGS (STACK + 0x3f000u)
#define RETURN (CODE + 0xfff0u)
#define FAKE 0x0e000000u /* the tests' stand-in engine objects */
#define HOLDER (MOVER_WORLD_HOLDER & ~0xfffu)
#define RUBBISH 0xdead0018badc0de1ull
#define SYNC_FROM offsetof(struct agent_state, mover)
#define SYNC_TO offsetof(struct agent_state, world_buf)

static u64 g[32], ctr, lr;
static double f[32];
static u32 cr, ca, pc;
static unsigned char m_state[0x10000], m_stack[STACK_SIZE], m_fake[0x1000], m_holder[0x1000];

static void fail(const char *what, u64 value)
{
    const char *name = "?";
    u32 at = 0;
    for (unsigned i = 0; i < sizeof ppc_syms / sizeof *ppc_syms; i++)
        if (ppc_syms[i].at <= pc - CODE && ppc_syms[i].at >= at) {
            at = ppc_syms[i].at;
            name = ppc_syms[i].name;
        }
    fflush(stdout);
    fprintf(stderr, "FAIL PowerPC mover: %s: %#llx at %s+%#x (block +%#x)\n", what, value, name, pc - CODE - at, pc - CODE);
    fflush(0);
    _exit(3);
}

#ifdef PPC_GUEST
static unsigned char *guest(u32 ea, u32 size);
#endif

static unsigned char *mem(u64 ea, u32 size)
{
    if (ea >> 32)
        fail("an address over 32 bits", ea);
    if (ea - AGENT_STATE <= sizeof m_state - size) return m_state + (ea - AGENT_STATE);
    if (ea - STACK <= sizeof m_stack - size) return m_stack + (ea - STACK);
    if (ea - FAKE <= sizeof m_fake - size) return m_fake + (ea - FAKE);
    if (ea - HOLDER <= sizeof m_holder - size) return m_holder + (ea - HOLDER);
#ifdef PPC_GUEST
    unsigned char *p = guest((u32)ea, size); /* tools/ppcseat.c: a made-up host's memory */
    if (p)
        return p;
#endif
    fail("a load or store outside the agent's memory", ea);
    return 0;
}

static u64 load(u64 ea, u32 size)
{
    const unsigned char *p = mem(ea, size);
    u64 v = 0;
    for (u32 i = 0; i < size; i++)
        v = v << 8 | p[i];
    return v;
}

static void store(u64 ea, u32 size, u64 v)
{
    unsigned char *p = mem(ea, size);
    for (u32 i = size; i--; v >>= 8)
        p[i] = (unsigned char)v;
}

static double single(u32 bits) { float x; memcpy(&x, &bits, 4); return x; }
static u32 bits32(double d) { float x = (float)d; u32 b; memcpy(&b, &x, 4); return b; }
static double dbl(u64 bits) { double d; memcpy(&d, &bits, 8); return d; }
static u64 bits64(double d) { u64 b; memcpy(&b, &d, 8); return b; }

static u32 cr_bit(u32 i) { return cr >> (31 - i) & 1; }
static void cr_set(u32 i, u32 v) { cr = (cr & ~(1u << (31 - i))) | (v & 1) << (31 - i); }
static void cr_field(u32 n, u32 v) { cr = (cr & ~(15u << (28 - 4 * n))) | v << (28 - 4 * n); }
static void compare(u32 n, s64 a, s64 b) { cr_field(n, a < b ? 8 : a > b ? 4 : 2); }
static void compare_u(u32 n, u64 a, u64 b) { cr_field(n, a < b ? 8 : a > b ? 4 : 2); }

/* A 32-bit rotate copies the word into both halves; the mask reaches the upper one only when it wraps. */
static u64 rotated(u64 v, u32 n) { u32 x = (u32)v; x = n ? x << n | x >> (32 - n) : x; return (u64)x << 32 | x; }
static u64 mask32(u32 mb, u32 me)
{
    u64 from = ~0ull >> (mb + 32), to = ~0ull << (31 - me);
    return mb <= me ? from & to : from | to;
}

static int branch(u32 w)
{
    u32 bo = w >> 21 & 31, bi = w >> 16 & 31;
    if (!(bo & 4))
        ctr--;
    int ctr_ok = (bo & 4) || ((ctr != 0) ^ (bo >> 1 & 1));
    return ctr_ok && ((bo & 16) || cr_bit(bi) == (bo >> 3 & 1));
}

static void step(u32 w)
{
    u32 op = w >> 26, d = w >> 21 & 31, a = w >> 16 & 31, b = w >> 11 & 31, c = w >> 6 & 31, next = pc + 4;
    s64 si = (short)w;
    u64 ui = w & 0xffff, ra0 = a ? g[a] : 0, r;
    int record = 0, target = -1; /* target: the register written, for the record forms */
#define LOADS(size, sign, upd, ea_) do { u64 at_ = (ea_), v = load(at_, size); g[d] = (sign) ? (u64)(s64)(short)v : v; if (upd) g[a] = at_; } while (0)
#define STORES(size, upd, ea_) do { u64 at_ = (ea_); store(at_, size, g[d]); if (upd) g[a] = at_; } while (0)
    switch (op) {
    case 7: g[d] = (u64)((s64)g[a] * si); break;
    case 8: r = (u64)si - g[a]; ca = (u64)si >= g[a]; g[d] = r; break;
    case 10: if (d & 1) compare_u(d >> 2, g[a], ui); else compare_u(d >> 2, (u32)g[a], ui); break;
    case 11: if (d & 1) compare(d >> 2, (s64)g[a], si); else compare(d >> 2, (int)g[a], si); break;
    case 12: case 13: r = g[a] + (u64)si; ca = r < g[a]; g[d] = r; record = op == 13; target = (int)d; break;
    case 14: g[d] = ra0 + (u64)si; break;
    case 15: g[d] = ra0 + (u64)(si * 65536); break;
    case 16: if (w & 1) lr = pc + 4; if (branch(w)) next = (w & 2 ? 0 : pc) + (u32)(short)(w & 0xfffc); break;
    case 18: if (w & 1) lr = pc + 4; next = (w & 2 ? 0 : pc) + (u32)((int)(w << 6) >> 6 & ~3); break;
    case 19:
        switch (w >> 1 & 1023) {
        case 16: { u64 to = lr; if (w & 1) lr = pc + 4; if (branch(w)) { if (to >> 32) fail("a return address over 32 bits", to); next = (u32)to; } break; }
        case 33: cr_set(d, !(cr_bit(a) | cr_bit(b))); break;
        case 129: cr_set(d, cr_bit(a) & !cr_bit(b)); break;
        case 193: cr_set(d, cr_bit(a) ^ cr_bit(b)); break;
        case 225: cr_set(d, !(cr_bit(a) & cr_bit(b))); break;
        case 257: cr_set(d, cr_bit(a) & cr_bit(b)); break;
        case 289: cr_set(d, !(cr_bit(a) ^ cr_bit(b))); break;
        case 417: cr_set(d, cr_bit(a) | !cr_bit(b)); break;
        case 449: cr_set(d, cr_bit(a) | cr_bit(b)); break;
        case 0: cr_field(d >> 2, cr >> (28 - 4 * (a >> 2)) & 15); break;
        default: fail("unknown instruction", w);
        }
        break;
    case 20: { u64 m = mask32(c, w >> 1 & 31); g[a] = (rotated(g[d], b) & m) | (g[a] & ~m); record = w & 1; target = (int)a; break; }
    case 21: g[a] = rotated(g[d], b) & mask32(c, w >> 1 & 31); record = w & 1; target = (int)a; break;
    case 23: g[a] = rotated(g[d], g[b] & 31) & mask32(c, w >> 1 & 31); record = w & 1; target = (int)a; break;
    case 24: g[a] = g[d] | ui; break;
    case 25: g[a] = g[d] | ui << 16; break;
    case 26: g[a] = g[d] ^ ui; break;
    case 27: g[a] = g[d] ^ ui << 16; break;
    case 28: g[a] = g[d] & ui; record = 1; target = (int)a; break;
    case 29: g[a] = g[d] & ui << 16; record = 1; target = (int)a; break;
    case 30: {
        u32 sh = b | (w >> 1 & 1) << 5, mb = c | (w >> 5 & 1) << 5;
        u64 v = sh ? g[d] << sh | g[d] >> (64 - sh) : g[d];
        if ((w >> 2 & 7) == 0) g[a] = v & ~0ull >> mb;
        else if ((w >> 2 & 7) == 1) g[a] = v & ~0ull << (63 - mb);
        else fail("unknown instruction", w);
        record = w & 1; target = (int)a;
        break;
    }
    case 31: {
        u32 xo = w >> 1 & 1023, sh = (u32)g[b] & 63;
        u64 ea = ra0 + g[b];
        record = w & 1;
        target = (int)a;
        switch (xo) {
        case 0: if (d & 1) compare(d >> 2, (s64)g[a], (s64)g[b]); else compare(d >> 2, (int)g[a], (int)g[b]); record = 0; break;
        case 32: if (d & 1) compare_u(d >> 2, g[a], g[b]); else compare_u(d >> 2, (u32)g[a], (u32)g[b]); record = 0; break;
        case 28: g[a] = g[d] & g[b]; break;
        case 60: g[a] = g[d] & ~g[b]; break;
        case 444: g[a] = g[d] | g[b]; break;
        case 412: g[a] = g[d] | ~g[b]; break;
        case 316: g[a] = g[d] ^ g[b]; break;
        case 124: g[a] = ~(g[d] | g[b]); break;
        case 476: g[a] = ~(g[d] & g[b]); break;
        case 284: g[a] = ~(g[d] ^ g[b]); break;
        case 24: g[a] = sh > 31 ? 0 : (u32)((u32)g[d] << sh); break;
        case 536: g[a] = sh > 31 ? 0 : (u32)g[d] >> sh; break;
        case 792: g[a] = (u64)(s64)((int)g[d] >> (sh > 31 ? 31 : sh)); break;
        case 824: g[a] = (u64)(s64)((int)g[d] >> b); break;
        case 26: g[a] = (u32)g[d] ? (u64)__builtin_clz((u32)g[d]) : 32; break;
        case 922: g[a] = (u64)(s64)(short)g[d]; break;
        case 954: g[a] = (u64)(s64)(signed char)g[d]; break;
        case 986: g[a] = (u64)(s64)(int)g[d]; break;
        case 266: r = g[a] + g[b]; g[d] = r; target = (int)d; break;
        case 40: g[d] = g[b] - g[a]; target = (int)d; break;
        case 8: r = g[b] - g[a]; ca = g[b] >= g[a]; g[d] = r; target = (int)d; break;
        case 10: r = g[a] + g[b]; ca = r < g[a]; g[d] = r; target = (int)d; break;
        case 202: r = g[a] + ca; ca = r < g[a]; g[d] = r; target = (int)d; break;
        case 104: g[d] = 0 - g[a]; target = (int)d; break;
        case 235: g[d] = (u64)((s64)(int)g[a] * (int)g[b]); target = (int)d; break;
        case 11: g[d] = (RUBBISH & ~0xffffffffull) | (u64)(u32)g[a] * (u32)g[b] >> 32; target = (int)d; break;
        case 459: g[d] = (RUBBISH & ~0xffffffffull) | ((u32)g[b] ? (u32)g[a] / (u32)g[b] : 0); target = (int)d; break;
        case 19: g[d] = cr; record = 0; break;
        case 144: for (u32 i = 0; i < 8; i++) if (w >> (19 - i) & 1) cr_field(i, (u32)g[d] >> (28 - 4 * i) & 15); record = 0; break;
        case 339: { u32 spr = a | b << 5; if (spr == 8) g[d] = lr; else if (spr == 9) g[d] = ctr; else fail("unknown register", w); record = 0; break; }
        case 467: { u32 spr = a | b << 5; if (spr == 8) lr = g[d]; else if (spr == 9) ctr = g[d]; else fail("unknown register", w); record = 0; break; }
        case 23: case 55: LOADS(4, 0, xo == 55, ea); record = 0; break;
        case 87: case 119: LOADS(1, 0, xo == 119, ea); record = 0; break;
        case 279: case 311: LOADS(2, 0, xo == 311, ea); record = 0; break;
        case 343: LOADS(2, 1, 0, ea); record = 0; break;
        case 151: case 183: STORES(4, xo == 183, ea); record = 0; break;
        case 215: case 247: STORES(1, xo == 247, ea); record = 0; break;
        case 407: case 439: STORES(2, xo == 439, ea); record = 0; break;
        case 535: f[d] = single((u32)load(ea, 4)); record = 0; break;
        case 663: store(ea, 4, bits32(f[d])); record = 0; break;
        case 599: f[d] = dbl(load(ea, 8)); record = 0; break;
        case 727: store(ea, 8, bits64(f[d])); record = 0; break;
        default: fail("unknown instruction", w);
        }
        break;
    }
    case 32: case 33: LOADS(4, 0, op & 1, ra0 + (u64)si); break;
    case 34: case 35: LOADS(1, 0, op & 1, ra0 + (u64)si); break;
    case 36: case 37: STORES(4, op & 1, ra0 + (u64)si); break;
    case 38: case 39: STORES(1, op & 1, ra0 + (u64)si); break;
    case 40: case 41: LOADS(2, 0, op & 1, ra0 + (u64)si); break;
    case 42: case 43: LOADS(2, 1, op & 1, ra0 + (u64)si); break;
    case 44: case 45: STORES(2, op & 1, ra0 + (u64)si); break;
    case 48: case 49: f[d] = single((u32)load(ra0 + (u64)si, 4)); if (op & 1) g[a] += (u64)si; break;
    case 50: case 51: f[d] = dbl(load(ra0 + (u64)si, 8)); if (op & 1) g[a] += (u64)si; break;
    case 52: case 53: store(ra0 + (u64)si, 4, bits32(f[d])); if (op & 1) g[a] += (u64)si; break;
    case 54: case 55: store(ra0 + (u64)si, 8, bits64(f[d])); if (op & 1) g[a] += (u64)si; break;
    case 58: { u64 ea = ra0 + (u64)(s64)(short)(w & 0xfffc); if (w & 2) fail("unknown instruction", w); g[d] = load(ea, 8); if (w & 1) g[a] = ea; break; }
    case 62: { u64 ea = ra0 + (u64)(s64)(short)(w & 0xfffc); if (w & 2) fail("unknown instruction", w); store(ea, 8, g[d]); if (w & 1) g[a] = ea; break; }
    case 59: {
        float x = (float)f[a], y = (float)f[b], z = (float)f[c];
        switch (w >> 1 & 31) {
        case 18: f[d] = x / y; break;
        case 20: f[d] = x - y; break;
        case 21: f[d] = x + y; break;
        case 22: f[d] = sqrtf(y); break;
        case 25: f[d] = x * z; break;
        case 28: f[d] = fmaf(x, z, -y); break;
        case 29: f[d] = fmaf(x, z, y); break;
        case 30: f[d] = -fmaf(x, z, -y); break;
        case 31: f[d] = -fmaf(x, z, y); break;
        default: fail("unknown instruction", w);
        }
        break;
    }
    case 63:
        switch (w >> 1 & 1023) {
        case 0: cr_field(d >> 2, f[a] < f[b] ? 8 : f[a] > f[b] ? 4 : f[a] == f[b] ? 2 : 1); break;
        case 12: f[d] = (float)f[b]; break;
        case 40: f[d] = -f[b]; break;
        case 72: f[d] = f[b]; break;
        case 264: f[d] = fabs(f[b]); break;
        case 136: f[d] = -fabs(f[b]); break;
        default: fail("unknown instruction", w);
        }
        break;
    default: fail("unknown instruction", w);
    }
    if (record)
        compare(0, (s64)g[target], 0); /* in 64-bit mode the record forms look at the whole register */
    pc = next;
}

static void words_in(u32 at, u32 bytes)
{
    for (u32 i = 0; i < bytes; i += 4)
        store(at + i, 4, *(const u32 *)(unsigned long)(at + i));
}

static void words_out(u32 at, u32 bytes)
{
    for (u32 i = 0; i < bytes; i += 4)
        *(u32 *)(unsigned long)(at + i) = (u32)load(at + i, 4);
}

static void get_words(u64 at, u32 *to, u32 n) { for (u32 i = 0; i < n; i++) to[i] = (u32)load(at + 4 * i, 4); }
static void put_words(u64 at, const u32 *from, u32 n) { for (u32 i = 0; i < n; i++) store(at + 4 * i, 4, from[i]); }

static u32 entry(const char *name)
{
    for (unsigned i = 0; i < sizeof ppc_syms / sizeof *ppc_syms; i++)
        if (!strcmp(ppc_syms[i].name, name))
            return CODE + ppc_syms[i].at;
    fprintf(stderr, "FAIL: the patch has no %s\n", name);
    fflush(0);
    _exit(3);
}

/* A function the test answers: run it, spoil what a call may spoil, return. The bb_call thunks clear their arguments'
 * upper halves themselves; the seat functions are the agent's own C, so what they use as an address is checked. */
static void answer(int which)
{
    u32 buf[3];
    u64 result = 0;
    if (which == 0 || which == 1) {
        result = which ? seat_client_position((u32)g[3], buf) : seat_position((u32)g[3], buf);
        put_words(g[4], buf, 3);
    } else if (which == 2) {
        get_words(g[4], buf, 3);
        seat_place((u32)g[3], buf);
        result = RUBBISH;
    } else if (which == 3) {
        result = seat_clock_ms((u32)g[3]);
    } else {
        u32 in = AGENT_STATE + offsetof(struct agent_state, mover_in), size = sizeof STATE->mover_in + sizeof STATE->mover_out;
        int is_ray = (u32)g[5] == in;
        if (is_ray)
            words_out(in, size);
        result = (u32)bb_call_opd((u32)g[3], (u32)g[4], (u32)g[5], (u32)g[6], (u32)g[7], (u32)g[8], (u32)g[9]);
        if (is_ray)
            words_in(in, size);
    }
    g[0] = ctr = RUBBISH;
    for (int i = 4; i <= 12; i++)
        g[i] = RUBBISH;
    g[3] = result;
    for (int i = 0; i <= 13; i++)
        f[i] = NAN;
    cr = (cr & 0x00fff000u) | 0x50000005u; /* cr2-cr4 are kept over a call */
    if (lr >> 32)
        fail("a return address over 32 bits", lr);
    pc = (u32)lr;
}

unsigned long long ppc_steps; /* instructions run, for the curious */

static u32 run(const char *name, u32 a0, u32 a1, u32 a2, u32 a3)
{
    static const char *const names[] = { "seat_position", "seat_client_position", "seat_place", "seat_clock_ms", "bb_call_opd" };
    static u32 calls[5];
    if (!calls[0])
        for (int i = 0; i < 5; i++)
            calls[i] = entry(names[i]);
    words_in(FAKE, 0x1000);
    words_in(MOVER_WORLD_HOLDER, 4);
    words_in(AGENT_STATE + offsetof(struct agent_state, frame), 4);
    words_in(AGENT_STATE + SYNC_FROM, SYNC_TO - SYNC_FROM);
    for (int i = 0; i < 32; i++) {
        g[i] = RUBBISH + ((u64)i << 40) + (u64)i;
        f[i] = i < 14 ? NAN : i;
    }
    g[1] = STACK + 0x3e000;
    g[3] = a0; g[4] = a1; g[5] = a2; g[6] = a3;
    lr = RETURN;
    pc = entry(name);
    for (u32 n = 0; pc != RETURN; n++) {
        if (n > 2000000)
            fail("it does not end", n);
        if (pc - CODE >= sizeof ppc_code || pc & 3)
            fail("a jump out of the block", pc);
        int i = 0;
        while (i < 5 && pc != calls[i])
            i++;
        if (i < 5) {
            answer(i);
            continue;
        }
        const unsigned char *p = ppc_code + (pc - CODE);
        step((u32)p[0] << 24 | (u32)p[1] << 16 | (u32)p[2] << 8 | p[3]);
        ppc_steps++;
    }
    for (int i = 14; i < 32; i++)
        if ((u32)g[i] != (u32)(RUBBISH + (u64)i) || f[i] != i)
            fail("a register it must keep was changed", (u64)i);
    if (g[1] != STACK + 0x3e000)
        fail("the stack pointer was changed", g[1]);
    words_out(AGENT_STATE + SYNC_FROM, SYNC_TO - SYNC_FROM);
    return (u32)g[3];
}

void mover_init(void) { run("mover_init", 0, 0, 0, 0); }

u32 mover_step(u32 seat, const u32 *in, u32 flags, u32 *out)
{
    put_words(ARGS, in, 7);
    u32 ground = run("mover_step", seat, ARGS, flags, ARGS + 0x40);
    get_words(ARGS + 0x40, out, 6);
    return ground;
}

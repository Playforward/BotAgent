/* Host-side test of runtime/mover.c against a made-up world (no game needed).
 *
 *     tools/movertest.sh      (builds this natively with the GCI manifest's mover values and runs it)
 *
 * The agent addresses everything as u32, so the state page and the fake engine objects are mapped at fixed low
 * addresses (the state page at the game's AGENT_STATE). bb_call_opd stands in for the game: the world's virtual call
 * and hkpWorld::castRay, which this answers against a floor, a wall, a low step and a tall box (in physics units, as
 * the engine sees them after the mover's scale). Checks: walking on a floor, a wall stops and slides, a low step is
 * climbed and a tall one is not, a fall lands, a jump rises and comes down, a ceiling stops a jump; and (2026-12-22)
 * doorways and posts, the server clock, a trailing object, put-backs and jumps that share a server frame.
 */
#include <stdio.h>
#include <string.h>
#include <sys/mman.h>
#include <math.h>
#include "agent.h"

#define FAKE_BASE 0x0e000000u
#define FAKE_OBJ (FAKE_BASE + 0x100)   /* *(MOVER_WORLD_HOLDER) */
#define FAKE_VT (FAKE_BASE + 0x200)
#define FAKE_SIM (FAKE_BASE + 0x400)
#define FAKE_WORLD (FAKE_BASE + 0x800)
#define FAKE_VCALL_OPD (FAKE_BASE + 0x40)

static float body[3];
static int failures;

/* Boxes in game units (cm): min, max. */
struct box { float lo[3], hi[3]; };
static struct box boxes[16];
static int nboxes;

u32 seat_position(u32 seat, u32 *pos)
{
    (void)seat;
    memcpy(pos, body, 12);
    return 0;
}

/* The last update's position (what the mover moves on from), the server clock, and placements asked of the game. */
static float client[3];
static int client_known;
static u32 clock_ms, places;

u32 seat_client_position(u32 seat, u32 *pos)
{
    (void)seat;
    memcpy(pos, client, 12);
    return !client_known;
}

void seat_place(u32 seat, const u32 *pos)
{
    (void)seat;
    memcpy(body, pos, 12);
    memcpy(client, pos, 12);
    places++;
}

u32 seat_clock_ms(u32 seat)
{
    (void)seat;
    return clock_ms;
}

/* Slab test of a segment against an axis-aligned box: entering fraction and normal. */
static int seg_box(const float *a, const float *b, const struct box *x, float *t, float *n)
{
    float t0 = 0, t1 = 1;
    int axis = -1, sign = 0;
    for (int i = 0; i < 3; i++) {
        float d = b[i] - a[i];
        if (d == 0) {
            if (a[i] < x->lo[i] || a[i] > x->hi[i])
                return 0;
            continue;
        }
        float e0 = (x->lo[i] - a[i]) / d, e1 = (x->hi[i] - a[i]) / d;
        int s = -1;
        if (e0 > e1) {
            float tmp = e0; e0 = e1; e1 = tmp;
            s = 1;
        }
        if (e0 > t0) { t0 = e0; axis = i; sign = s; }
        if (e1 < t1) t1 = e1;
        if (t0 > t1)
            return 0;
    }
    if (axis < 0) /* started inside: Havok reports nothing for a ray leaving a convex shape */
        return 0;
    *t = t0;
    n[0] = n[1] = n[2] = 0;
    n[axis] = (float)sign;
    return 1;
}

s32 bb_call_opd(u32 opd, u32 a0, u32 a1, u32 a2, u32 a3, u32 a4, u32 a5)
{
    (void)a3; (void)a4; (void)a5;
    if (opd == FAKE_VCALL_OPD)
        return (s32)FAKE_SIM;
    if (opd == MOVER_CASTRAY) {
        if (a0 != FAKE_WORLD) {
            printf("castRay on the wrong world %#x\n", a0);
            failures++;
            return 0;
        }
        const float *in = (const float *)(unsigned long)a1;
        float *out = (float *)(unsigned long)a2;
        u32 filter = ((const u32 *)in)[9];
        if (filter != MOVER_FILTER) {
            printf("filter %u\n", filter);
            failures++;
        }
        float a[3], b[3], best = 2, bn[3] = { 0, 0, 0 };
        for (int i = 0; i < 3; i++) {
            a[i] = in[i] / 0.01f;  /* back to cm: the fake world is in game units */
            b[i] = in[4 + i] / 0.01f;
        }
        for (int k = 0; k < nboxes; k++) {
            float t, n[3];
            if (seg_box(a, b, &boxes[k], &t, n) && t < best) {
                best = t;
                memcpy(bn, n, 12);
            }
        }
        if (best <= 1) {
            out[4] = best;
            memcpy(out, bn, 12);
            ((u32 *)out)[MOVER_OUT_ROOT / 4] = 0x1234;
        }
        return 0;
    }
    printf("unexpected call %#x\n", opd);
    failures++;
    return 0;
}

s32 bb_call(u32 code, u32 a0, u32 a1, u32 a2, u32 a3, u32 a4, u32 a5)
{
    (void)a0; (void)a1; (void)a2; (void)a3; (void)a4; (void)a5;
    printf("unexpected bb_call %#x\n", code);
    failures++;
    return 0;
}

static u32 bits(float f) { u32 u; memcpy(&u, &f, 4); return u; }
static float flt(u32 u) { float f; memcpy(&f, &u, 4); return f; }

/* n steps of 50 ms at velocity v (cm/s); returns the last on-ground. */
static u32 walk(float vx, float vy, float vz, int n, u32 flags)
{
    u32 g = 0;
    for (int i = 0; i < n; i++) {
        u32 in[7] = { bits(body[0]), bits(body[1]), bits(body[2]), bits(vx), bits(vy), bits(vz), bits(0.05f) }, out[6];
        STATE->frame++;
        g = mover_step(7, in, flags, out);
        for (int k = 0; k < 3; k++)
            body[k] = flt(out[k]);
    }
    return g;
}

#define CHECK(c, ...) do { if (!(c)) { printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); failures++; } else { printf("ok   "); printf(__VA_ARGS__); printf("\n"); } } while (0)

static void add(float x0, float y0, float z0, float x1, float y1, float z1)
{
    boxes[nboxes++] = (struct box){ { x0, y0, z0 }, { x1, y1, z1 } };
}

int main(void)
{
    if (mmap((void *)(unsigned long)AGENT_STATE, 0x10000, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED, -1, 0) == MAP_FAILED ||
        mmap((void *)(unsigned long)FAKE_BASE, 0x10000, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED, -1, 0) == MAP_FAILED ||
        mmap((void *)(unsigned long)(MOVER_WORLD_HOLDER & ~0xfffu), 0x2000, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED, -1, 0) == MAP_FAILED) {
        perror("mmap");
        return 2;
    }
    *(u32 *)(unsigned long)MOVER_WORLD_HOLDER = FAKE_OBJ;
    *(u32 *)(unsigned long)FAKE_OBJ = FAKE_VT;
    *(u32 *)(unsigned long)(FAKE_VT + MOVER_WORLD_VCALL) = FAKE_VCALL_OPD;
    *(u32 *)(unsigned long)(FAKE_SIM + MOVER_WORLD_FIELD) = FAKE_WORLD;
    memset(STATE, 0, sizeof *STATE);
    mover_init();
    float R = flt(MOVER_F_RADIUS); /* the manifest's body radius */

    /* Floor at y = 0 (the body's middle stands at 100), a wall at x = 1000, a 30 cm step and a 60 cm box. */
    add(-5000, -100, -5000, 5000, 0, 5000);
    add(1000, 0, -5000, 1100, 1000, 5000);
    add(300, 0, 400, 500, 30, 600);
    add(300, 0, -600, 500, 60, -400);
    add(-2000, 0, -2000, -1000, 210, -1000); /* a low roof over (-1500, -1500): its underside at 210... */
    boxes[nboxes - 1].lo[1] = 210;           /* ...floating from 210 to 260 */
    boxes[nboxes - 1].hi[1] = 260;

    body[0] = 0; body[1] = 100; body[2] = 0;
    u32 g = walk(300, 0, 0, 10, MOVE_GROUND_BIT);
    CHECK(g && body[1] > 99.9f && body[1] < 100.1f && body[0] > 149 && body[0] < 151, "walks on the floor: (%.1f, %.1f) on ground %u", body[0], body[1], g);

    body[0] = 800; body[1] = 100; body[2] = 0;
    walk(300, 0, 0, 40, MOVE_GROUND_BIT);
    CHECK(body[0] <= 1000 - R + 0.5f && body[0] > 1000 - R - 10, "a wall stops it a radius short: x %.1f", body[0]);
    body[0] = 900; body[1] = 100; body[2] = 0;
    walk(300, 0, 300, 20, MOVE_GROUND_BIT);
    CHECK(body[0] <= 1000 - R + 0.5f && body[2] > 250, "against the wall it slides along it: (%.1f, %.1f)", body[0], body[2]);

    body[0] = 100; body[1] = 100; body[2] = 500;
    walk(300, 0, 0, 20, MOVE_GROUND_BIT);
    CHECK(body[0] > 350 && body[1] > 129 && body[1] < 131, "walks up a 30 cm step: (%.1f, %.1f)", body[0], body[1]);

    body[0] = 100; body[1] = 100; body[2] = -500;
    walk(300, 0, 0, 20, MOVE_GROUND_BIT);
    CHECK(body[0] < 300 - R + 1 && body[1] < 100.5f, "a 60 cm box stops it: (%.1f, %.1f)", body[0], body[1]);

    body[0] = 0; body[1] = 400; body[2] = 0;
    STATE->mover[0].steps = 0;
    g = walk(0, 0, 0, 2, MOVE_GROUND_BIT);
    CHECK(!g && body[1] < 400 && body[1] > 300, "dropped from 3 m it falls: y %.1f, on ground %u", body[1], g);
    g = walk(0, 0, 0, 30, MOVE_GROUND_BIT);
    CHECK(g && body[1] > 99.9f && body[1] < 100.1f, "and lands: y %.1f, on ground %u", body[1], g);

    body[0] = 0; body[1] = 100; body[2] = 0;
    g = walk(0, 900, 0, 1, MOVE_GROUND_BIT);
    float top = body[1];
    for (int i = 0; i < 30; i++) {
        walk(0, 0, 0, 1, MOVE_GROUND_BIT);
        if (body[1] > top)
            top = body[1];
    }
    /* v^2 / 2g = 225 cm; 50 ms steps that move before they slow overshoot it (247.5). */
    CHECK(top > 320 && top < 360 && body[1] > 99.9f && body[1] < 100.1f, "a jump at 900 cm/s rises %.0f cm and comes down to %.1f",
          top - 100, body[1]);

    body[0] = -1500; body[1] = 100; body[2] = -1500;
    walk(0, 900, 0, 1, MOVE_GROUND_BIT);
    top = body[1];
    for (int i = 0; i < 30; i++) {
        walk(0, 0, 0, 1, MOVE_GROUND_BIT);
        if (body[1] > top)
            top = body[1];
    }
    CHECK(top <= 210 - 100 + 0.5f, "a roof at 210 cm stops the jump: the middle rose to %.1f", top);

    body[0] = 0; body[1] = 100; body[2] = 0;
    g = walk(0, 500, 0, 4, MOVE_GROUND_BIT | MOVE_AIRBORNE);
    CHECK(!g && body[1] > 180, "in the bridge's flight its vertical speed stands: y %.1f", body[1]);

    /* A placement: put where the bridge says (a put-back), standing, whatever is in the way. */
    body[0] = 0; body[1] = 3000; body[2] = 0;
    {
        u32 in[7] = { bits(-1500), bits(100), bits(1500), bits(300), bits(0), bits(0), bits(0.05f) }, out[6];
        STATE->frame++;
        g = mover_step(7, in, MOVE_GROUND_BIT | MOVE_PLACE, out);
        CHECK(g && flt(out[0]) == -1500 && flt(out[1]) == 100 && flt(out[2]) == 1500 && STATE->mover_places == 1,
              "MOVE_PLACE puts it at the fallback: (%.0f, %.0f, %.0f)", flt(out[0]), flt(out[1]), flt(out[2]));
        body[0] = -1500; body[1] = 100; body[2] = 1500;
        g = walk(0, 0, 0, 3, MOVE_GROUND_BIT);
        CHECK(g && body[1] > 99.9f && body[1] < 100.1f, "and it stands there after: y %.1f", body[1]);
    }

    /* A doorway just wider than the body in a wall at x = 3000: 15 cm off its middle it is turned aside by the frame. */
    add(3000, 0, -5000, 3020, 300, -(R + 5));
    add(3000, 0, R + 5, 3020, 300, 5000);
    STATE->mover[0].steps = 0;
    body[0] = 2800; body[1] = 100; body[2] = 15;
    walk(390, 0, 0, 30, MOVE_GROUND_BIT);
    CHECK(body[0] > 3100, "goes through a %.0f cm doorway 15 cm off its middle: x %.0f, z %.0f", 2 * (R + 5), body[0], body[2]);
    /* A post 20 cm thick its middle misses by 15 cm: its side may not go through it. (Thinner ones fit between the rays.) */
    add(3500, 0, 5, 3506, 300, 25);
    STATE->mover[0].steps = 0;
    body[0] = 3400; body[1] = 100; body[2] = 0;
    float near = 1000;
    for (int i = 0; i < 30; i++) {
        walk(390, 0, 0, 1, MOVE_GROUND_BIT);
        float dx = body[0] - 3503, dz = body[2] - 15, off = __builtin_sqrtf(dx * dx + dz * dz);
        if (off < near)
            near = off;
    }
    CHECK(body[0] > 3600 && near > R * 0.8f, "slides round a post beside its way: nearest %.0f cm, x %.0f", near, body[0]);

    /* A slit 28 cm wide between two floors: it stands over it, and does not stand on air past a ledge. */
    add(-5000, 1000, -4000, -4014, 1020, -3000);
    add(-3986, 1000, -4000, -3000, 1020, -3000);
    STATE->mover[0].steps = 0;
    body[0] = -4000; body[1] = 1120; body[2] = -3500;
    g = walk(0, 0, 0, 20, MOVE_GROUND_BIT);
    CHECK(g && body[1] > 1119.9f && body[1] < 1120.1f, "stands over a 28 cm slit in the floor: y %.1f", body[1]);
    STATE->mover[0].steps = 0;
    body[0] = -4000; body[1] = 1120; body[2] = -2960; /* 40 cm past the edge */
    walk(0, 0, 0, 10, MOVE_GROUND_BIT);
    CHECK(body[1] < 1000, "and falls past a ledge: y %.1f", body[1]);

    /* With the game's clock and the last update's position (as in the agent). */
    client_known = 1;
    clock_ms = 1000;
    STATE->mover[0].steps = 0;
    body[0] = 0; body[1] = 100; body[2] = 3000;
    memcpy(client, body, 12);
    u32 in[7] = { bits(0), bits(100), bits(3000), bits(300), 0, 0, bits(1.0f / 30) }, out[6];
    float object[3] = { 0, 100, 3000 };
    for (int i = 0; i < 30; i++) {   /* the object never catches up; two updates in one server frame; one of three lost */
        clock_ms += 33;
        STATE->frame++;
        if (i % 3 == 2)
            continue;
        for (int twice = 0; twice < 1 + (i % 2); twice++) {
            memcpy(body, object, 12);
            mover_step(7, in, MOVE_GROUND_BIT, out);
            memcpy(client, out, 12);
        }
        object[0] = client[0] - 20;
    }
    CHECK(client[0] > 270 && client[0] < 300, "0.96 s at 300 cm/s with losses, doubles and a trailing object: %.0f cm", client[0]);
    CHECK(flt(out[3]) > 295 && flt(out[3]) < 305, "and the velocity it reports is its own: %.0f cm/s", flt(out[3]));
    /* A put-back while the object still shows the old spot, then the next update: it stays put back. */
    {
        u32 back[7] = { bits(-1500), bits(100), bits(1500), 0, 0, 0, bits(1.0f / 30) };
        clock_ms += 33;
        mover_step(7, back, MOVE_GROUND_BIT | MOVE_PLACE, out);
        memcpy(client, out, 12);
        clock_ms += 33;
        mover_step(7, in, MOVE_GROUND_BIT, out);
        CHECK(places == 2 && flt(out[0]) > -1500 && flt(out[0]) < -1480 && flt(out[2]) == 1500, "a put-back holds on the next update: (%.0f, %.0f)", flt(out[0]), flt(out[2]));
        memcpy(client, out, 12);
    }
    /* A jump that comes in an update with no server time of its own still happens. */
    {
        u32 hop[7] = { 0, 0, 0, 0, bits(900), 0, bits(1.0f / 30) }, still[7] = { 0, 0, 0, 0, 0, 0, bits(1.0f / 30) };
        body[0] = client[0] = 0; body[1] = client[1] = 100; body[2] = client[2] = 3000;
        clock_ms += 33;
        mover_step(7, still, MOVE_GROUND_BIT, out);
        memcpy(client, out, 12);
        mover_step(7, hop, MOVE_GROUND_BIT, out);
        memcpy(client, out, 12);
        clock_ms += 33;
        mover_step(7, still, MOVE_GROUND_BIT, out);
        CHECK(flt(out[1]) > 125, "a jump sent twice in a server frame is not lost: y %.0f", flt(out[1]));
    }

    /* A match's worth of bots, each with its own slot, clock and velocity; then more bots than slots. (One bot alone hid
     * the 2026-12-22 crash: slot 0 is the only one whose number came out right on the console.) */
    for (int bots = 11; bots <= MOVER_SEATS + 4; bots += MOVER_SEATS + 4 - 11) {
        float at[MOVER_SEATS + 4][3], cl[MOVER_SEATS + 4][3];
        int right = 0, kept = 0, slots = 0;
        memset(STATE->mover, 0, sizeof STATE->mover);
        for (int b = 0; b < bots; b++) {
            at[b][0] = cl[b][0] = -4000 + 200 * (float)b;
            at[b][1] = cl[b][1] = 100;
            at[b][2] = cl[b][2] = 3000;
        }
        client_known = 1;
        for (int frame = 0; frame < 30; frame++) {
            STATE->frame++;
            clock_ms += 33;
            for (int b = 0; b < bots; b++) {
                u32 id = 0x34ec6a40u + 0x500u * (u32)b, out[6], again[6];
                u32 in[7] = { bits(at[b][0]), bits(100), bits(at[b][2]), 0, 0, bits(100 + 10 * (float)b), bits(0.033f) };
                memcpy(body, at[b], 12);
                memcpy(client, cl[b], 12);
                mover_step(id, in, MOVE_GROUND_BIT | (frame == 0 ? MOVE_PLACE : 0), out);
                memcpy(at[b], out, 12);
                memcpy(cl[b], out, 12);
                memcpy(body, at[b], 12);
                memcpy(client, cl[b], 12);
                mover_step(id, in, MOVE_GROUND_BIT, again);
                if (frame) /* (a put-back starts it over, standing) */
                    kept += !memcmp(out, again, sizeof out); /* the same server frame: the same place and speed */
            }
        }
        for (int b = 0; b < bots; b++) {
            float want = 3000 + (100 + 10 * (float)b) * 0.033f * 29;
            right += at[b][2] > want - 1 && at[b][2] < want + 1 && at[b][1] > 99 && at[b][1] < 101;
        }
        for (int i = 0; i < MOVER_SEATS; i++)
            slots += STATE->mover[i].seat != 0;
        if (bots <= MOVER_SEATS)
            CHECK(right == bots && slots == bots && kept == 29 * bots, "%d bots each walk their own way: %d right, %d slots, %d of %d repeats kept",
                  bots, right, slots, kept, 29 * bots);
        else
            CHECK(slots == MOVER_SEATS, "%d bots, more than the slots: %d slots, nothing outside them written", bots, slots);
        client_known = 0;
    }

    /* A push out of a wall and a step up move the body but are no speed: consoles draw it ahead by what it reports. */
    {
        float fastest = 0, steepest = 0;
        memset(STATE->mover, 0, sizeof STATE->mover);
        body[0] = 900, body[1] = 100, body[2] = 100; /* 100 cm from the wall at 1000: walks into it, then stands in it */
        for (int frame = 0; frame < 40; frame++) {
            STATE->frame++;
            clock_ms += 33;
            if (frame == 20)
                body[0] = 985; /* 15 cm from the wall: pushed out 30 cm in one step */
            u32 out[6], in[7] = { bits(body[0]), bits(100), bits(body[2]), bits(frame < 30 ? 300 : 0), 0, 0, bits(0.033f) };
            mover_step(7, in, MOVE_GROUND_BIT, out);
            memcpy(body, out, 12);
            float v[3];
            memcpy(v, out + 3, 12);
            fastest = fmaxf(fastest, sqrtf(v[0] * v[0] + v[2] * v[2]));
        }
        body[0] = 100, body[1] = 100, body[2] = 500; /* up the 30 cm step */
        for (int frame = 0; frame < 25; frame++) {
            STATE->frame++;
            clock_ms += 33;
            u32 out[6], in[7] = { bits(body[0]), bits(body[1]), bits(body[2]), bits(300), 0, 0, bits(0.033f) };
            mover_step(7, in, MOVE_GROUND_BIT, out);
            memcpy(body, out, 12);
            float v[3];
            memcpy(v, out + 3, 12);
            steepest = fmaxf(steepest, fabsf(v[1]));
        }
        CHECK(fastest < 301 && steepest > 0 && steepest < 301 && body[1] > 129 && body[1] < 131, "pushed out of a wall and up a step at 300 cm/s it reports at most %.0f across, %.0f up", fastest, steepest);
    }

    printf("%d rays, %d hits, %u moves, %u fallbacks\n", STATE->mover_rays, STATE->mover_hits, STATE->mover_moves,
           STATE->mover_fallbacks);
    printf(failures ? "%d FAILED\n" : "all passed\n", failures);
    return failures != 0;
}

/* A stand-in for the host's side of a bot's body, for tools/fakeagent.py --level: runtime/mover.c, built natively, runs
 * against a level's real collision mesh (RE-Work/gci/botbrain/<level>.soup, tools/wld.py), and the host's leash
 * (0x861ad8, 0x861420 as read 2026-12-22) moves each body's object after it. No game, no emulator.
 *
 * The object trails the seat's last update as in the game: each frame it moves by the update's velocity, and when it is
 * more than LEASH cm from the update's position it is pulled part of the way; still too far, the host refuses the update
 * (the client position goes back to the object's). [static] the rules and LEASH; [guess] the pull's share.
 * Rays hit both sides of a triangle [guess: Havok's mesh shapes do].
 */
#include <math.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include "agent.h"

#define FAKE_BASE 0x0e000000u
#define FAKE_OBJ (FAKE_BASE + 0x100)
#define FAKE_VT (FAKE_BASE + 0x200)
#define FAKE_SIM (FAKE_BASE + 0x400)
#define FAKE_WORLD (FAKE_BASE + 0x800)
#define FAKE_VCALL_OPD (FAKE_BASE + 0x40)
#define LEASH 16.0f
#define PULL 0.5f

struct node { float lo[3], hi[3]; int left, count; }; /* count > 0: a leaf, left = first triangle */
static float *tri; /* 9 floats a triangle, metres, game axes (y up) */
static int *order, ntri, nnodes;
static struct node *nodes;

struct body { u32 seat; float obj[3], client[3], vel[3], valid[3]; int alive, seen; u32 refused, crossed, placed; };
static struct body bodies[64];
static u32 clock_ms;

static struct body *body_of(u32 seat)
{
    for (int i = 0; i < 64; i++)
        if (bodies[i].seat == seat)
            return &bodies[i];
    for (int i = 0; i < 64; i++)
        if (!bodies[i].seat) {
            bodies[i].seat = seat;
            return &bodies[i];
        }
    return &bodies[63];
}

static int axis_of;
static int by_axis(const void *a, const void *b)
{
    const float *x = tri + 9 * *(const int *)a + axis_of, *y = tri + 9 * *(const int *)b + axis_of;
    float p = x[0] + x[3] + x[6], q = y[0] + y[3] + y[6];
    return p < q ? -1 : p > q;
}

static int build(int first, int count)
{
    int at = nnodes++;
    struct node n;
    for (int a = 0; a < 3; a++) {
        n.lo[a] = 1e30f;
        n.hi[a] = -1e30f;
    }
    for (int i = first; i < first + count; i++)
        for (int v = 0; v < 9; v++) {
            float x = tri[9 * order[i] + v];
            if (x < n.lo[v % 3]) n.lo[v % 3] = x;
            if (x > n.hi[v % 3]) n.hi[v % 3] = x;
        }
    n.left = first;
    n.count = count;
    if (count > 6) {
        axis_of = 0;
        for (int a = 1; a < 3; a++)
            if (n.hi[a] - n.lo[a] > n.hi[axis_of] - n.lo[axis_of])
                axis_of = a;
        qsort(order + first, (size_t)count, sizeof *order, by_axis);
        int half = count / 2;
        build(first, half); /* always at + 1 */
        n.left = build(first + half, count - half);
        n.count = 0;
    }
    nodes[at] = n;
    return at;
}

/* Nearest hit of a segment (metres): 1, its fraction and the normal toward the ray's start. */
static int cast(const float *a, const float *b, float *t, float *normal)
{
    float d[3] = { b[0] - a[0], b[1] - a[1], b[2] - a[2] }, best = 1.0f;
    int stack[64], top = 0, hit = 0;
    stack[top++] = 0;
    while (top) {
        int at = stack[--top];
        const struct node *n = &nodes[at];
        float t0 = 0, t1 = best;
        int out = 0;
        for (int i = 0; i < 3 && !out; i++) {
            if (fabsf(d[i]) < 1e-12f) {
                out = a[i] < n->lo[i] || a[i] > n->hi[i];
                continue;
            }
            float e0 = (n->lo[i] - a[i]) / d[i], e1 = (n->hi[i] - a[i]) / d[i];
            if (e0 > e1) { float x = e0; e0 = e1; e1 = x; }
            if (e0 > t0) t0 = e0;
            if (e1 < t1) t1 = e1;
            out = t0 > t1 + 1e-6f;
        }
        if (out)
            continue;
        if (!n->count) {
            stack[top++] = at + 1;
            stack[top++] = n->left;
            continue;
        }
        for (int i = n->left; i < n->left + n->count; i++) {
            const float *v = tri + 9 * order[i];
            float e1[3], e2[3], p[3], q[3], s[3];
            for (int k = 0; k < 3; k++) { e1[k] = v[3 + k] - v[k]; e2[k] = v[6 + k] - v[k]; s[k] = a[k] - v[k]; }
            p[0] = d[1] * e2[2] - d[2] * e2[1]; p[1] = d[2] * e2[0] - d[0] * e2[2]; p[2] = d[0] * e2[1] - d[1] * e2[0];
            float det = e1[0] * p[0] + e1[1] * p[1] + e1[2] * p[2];
            if (fabsf(det) < 1e-12f)
                continue;
            float u = (s[0] * p[0] + s[1] * p[1] + s[2] * p[2]) / det;
            if (u < 0 || u > 1)
                continue;
            q[0] = s[1] * e1[2] - s[2] * e1[1]; q[1] = s[2] * e1[0] - s[0] * e1[2]; q[2] = s[0] * e1[1] - s[1] * e1[0];
            float w = (d[0] * q[0] + d[1] * q[1] + d[2] * q[2]) / det;
            if (w < 0 || u + w > 1)
                continue;
            float at_t = (e2[0] * q[0] + e2[1] * q[1] + e2[2] * q[2]) / det;
            if (at_t < 0 || at_t >= best)
                continue;
            best = at_t;
            hit = 1;
            normal[0] = e1[1] * e2[2] - e1[2] * e2[1];
            normal[1] = e1[2] * e2[0] - e1[0] * e2[2];
            normal[2] = e1[0] * e2[1] - e1[1] * e2[0];
        }
    }
    if (hit) {
        float len = sqrtf(normal[0] * normal[0] + normal[1] * normal[1] + normal[2] * normal[2]);
        float side = normal[0] * d[0] + normal[1] * d[1] + normal[2] * d[2] > 0 ? -1.0f : 1.0f;
        for (int k = 0; k < 3; k++)
            normal[k] *= side / (len > 0 ? len : 1);
        *t = best;
    }
    return hit;
}

u32 seat_position(u32 seat, u32 *pos)
{
    memcpy(pos, body_of(seat)->obj, 12);
    return 0;
}

u32 seat_client_position(u32 seat, u32 *pos)
{
    memcpy(pos, body_of(seat)->client, 12);
    return 0;
}

void seat_place(u32 seat, const u32 *pos)
{
    struct body *b = body_of(seat);
    memcpy(b->obj, pos, 12);
    memcpy(b->client, pos, 12);
}

u32 seat_clock_ms(u32 seat)
{
    (void)seat;
    return clock_ms;
}

s32 bb_call_opd(u32 opd, u32 a0, u32 a1, u32 a2, u32 a3, u32 a4, u32 a5)
{
    (void)a0; (void)a3; (void)a4; (void)a5;
    if (opd == FAKE_VCALL_OPD)
        return (s32)FAKE_SIM;
    if (opd == MOVER_CASTRAY) {
        const float *in = (const float *)(unsigned long)a1;
        float *out = (float *)(unsigned long)a2, t, n[3];
        if (cast(in, in + 4, &t, n)) {
            out[4] = t;
            memcpy(out, n, 12);
            ((u32 *)out)[MOVER_OUT_ROOT / 4] = 0x1234;
        }
    }
    return 0;
}

s32 bb_call(u32 code, u32 a0, u32 a1, u32 a2, u32 a3, u32 a4, u32 a5)
{
    (void)code; (void)a0; (void)a1; (void)a2; (void)a3; (void)a4; (void)a5;
    return 0;
}

/* --- for fakeagent.py (ctypes) --- */

int ws_load(const char *soup)
{
    FILE *f = fopen(soup, "rb");
    u32 head[4];
    if (!f || fread(head, 4, 4, f) != 4 || memcmp(head, "BBSP", 4))
        return -1;
    int nv = (int)head[2];
    ntri = (int)head[3];
    float *v = malloc((size_t)nv * 12);
    int *t = malloc((size_t)ntri * 12);
    if (fread(v, 12, (size_t)nv, f) != (size_t)nv || fread(t, 12, (size_t)ntri, f) != (size_t)ntri)
        return -2;
    fclose(f);
    tri = malloc((size_t)ntri * 36);
    order = malloc((size_t)ntri * 4);
    nodes = malloc((size_t)ntri * 2 * sizeof *nodes);
    for (int i = 0; i < ntri; i++) {
        order[i] = i;
        for (int k = 0; k < 3; k++) { /* brain x, y, z = game x, z, y */
            tri[9 * i + 3 * k] = v[3 * t[3 * i + k]];
            tri[9 * i + 3 * k + 1] = v[3 * t[3 * i + k] + 2];
            tri[9 * i + 3 * k + 2] = v[3 * t[3 * i + k] + 1];
        }
    }
    free(v);
    free(t);
    build(0, ntri);
    int prot = PROT_READ | PROT_WRITE, flags = MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED_NOREPLACE;
    if (mmap((void *)(unsigned long)AGENT_STATE, 0x10000, prot, flags, -1, 0) == MAP_FAILED ||
        mmap((void *)(unsigned long)FAKE_BASE, 0x10000, prot, flags, -1, 0) == MAP_FAILED ||
        mmap((void *)(unsigned long)(MOVER_WORLD_HOLDER & ~0xfffu), 0x2000, prot, flags, -1, 0) == MAP_FAILED)
        return -3;
    *(u32 *)(unsigned long)MOVER_WORLD_HOLDER = FAKE_OBJ;
    *(u32 *)(unsigned long)FAKE_OBJ = FAKE_VT;
    *(u32 *)(unsigned long)(FAKE_VT + MOVER_WORLD_VCALL) = FAKE_VCALL_OPD;
    *(u32 *)(unsigned long)(FAKE_SIM + MOVER_WORLD_FIELD) = FAKE_WORLD;
    STATE->frame = 1;
    mover_init();
    return ntri;
}

/* The game puts a seat's new body somewhere (a spawn). */
void ws_spawn(u32 seat, const float *pos)
{
    struct body *b = body_of(seat);
    memcpy(b->obj, pos, 12);
    memcpy(b->client, pos, 12);
    memcpy(b->valid, pos, 12);
    memset(b->vel, 0, 12);
    b->alive = 1;
    b->seen = 0;
}

/* One player update's op 10, and what the host does with the message (0x87adf0). */
u32 ws_step(u32 seat, const float *in, u32 flags, float *out)
{
    struct body *b = body_of(seat);
    u32 ground = mover_step(seat, (const u32 *)in, flags, (u32 *)out);
    /* Did the body's middle go through a surface? (a placement may: it is a teleport) */
    if (!(flags & MOVE_PLACE)) {
        float from[3], to[3], n[3], t;
        for (int i = 0; i < 3; i++) {
            from[i] = b->client[i] * 0.01f;
            to[i] = out[i] * 0.01f;
        }
        float moved = fabsf(to[0] - from[0]) + fabsf(to[1] - from[1]) + fabsf(to[2] - from[2]);
        /* Over a step the straight way can cut its edge: the body went across, then up or down. */
        float c[3] = { to[0], from[1], to[2] };
        if (moved > 1e-4f && cast(from, to, &t, n) && (cast(from, c, &t, n) || cast(c, to, &t, n)))
            b->crossed++;
    } else
        b->placed++;
    memcpy(b->client, out, 12);
    memcpy(b->vel, out + 3, 12);
    return ground;
}

/* A server frame of ms milliseconds: every object moves on by its velocity, then the leash. */
void ws_frame(u32 ms)
{
    clock_ms += ms;
    STATE->frame++;
    for (int i = 0; i < 64; i++) {
        struct body *b = &bodies[i];
        if (!b->seat || !b->alive)
            continue;
        float gap = 0, speed = 0;
        for (int k = 0; k < 3; k++) {
            b->obj[k] += b->vel[k] * (float)ms * 0.001f;
            gap += (b->obj[k] - b->client[k]) * (b->obj[k] - b->client[k]);
            speed += b->vel[k] * b->vel[k];
        }
        if (gap <= LEASH * LEASH)
            continue;
        float room = sqrtf(speed) * 0.14f, left = 0;
        if (room < LEASH)
            room = LEASH;
        for (int k = 0; k < 3; k++) {
            b->obj[k] += PULL * (b->client[k] - b->obj[k]);
            left += (b->obj[k] - b->client[k]) * (b->obj[k] - b->client[k]);
        }
        if (left > room * room) {
            memcpy(b->client, b->obj, 12);
            memset(b->vel, 0, 12);
            b->refused++;
        }
    }
}

/* Where the seat's object is, and how high its middle is over the nearest surface below (cm; -1: none within 60 m). */
float ws_object(u32 seat, float *pos)
{
    struct body *b = body_of(seat);
    memcpy(pos, b->obj, 12);
    float a[3] = { pos[0] * 0.01f, pos[1] * 0.01f, pos[2] * 0.01f }, c[3] = { a[0], a[1] - 60.0f, a[2] }, t, n[3];
    if (cast(a, c, &t, n))
        return t * 6000.0f;
    float best = -1.0f;
    for (int i = 0; i < 4; i++) { /* over a slit narrower than its feet it stands on both sides, as the mover has it */
        float d = (i & 1) ? -0.225f : 0.225f, from[3] = { a[0], a[1], a[2] }, to[3] = { c[0], c[1], c[2] };
        from[i < 2 ? 0 : 2] += d;
        to[i < 2 ? 0 : 2] += d;
        if (cast(from, to, &t, n) && (best < 0 || t * 6000.0f < best))
            best = t * 6000.0f;
    }
    return best;
}

void ws_counts(u32 seat, u32 *out)
{
    struct body *b = body_of(seat);
    out[0] = b->crossed;
    out[1] = b->refused;
    out[2] = b->placed;
}

void ws_mover_counts(u32 *out)
{
    out[0] = STATE->mover_moves;
    out[1] = STATE->mover_fallbacks;
    out[2] = STATE->mover_rays;
    out[3] = STATE->mover_hits;
}

/* A ray between two points (cm): the fraction to the first surface, or -1 (RE-Work/gci/tools/playerfit.py). */
float ws_ray(const float *a, const float *b)
{
    float x[3], y[3], t, n[3];
    for (int i = 0; i < 3; i++) {
        x[i] = a[i] * 0.01f;
        y[i] = b[i] * 0.01f;
    }
    return cast(x, y, &t, n) ? t : -1.0f;
}

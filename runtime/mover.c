/* BotAgent runtime: the host-physics mover (seat message operation MSG_OP_MOVE).
 *
 * The bridge sends what a bot wants to do (its velocity, the tick's length, whether it is in a flight the bridge runs,
 * crouched) and a fallback position; this moves the bot from where the host really has it, against the host's own
 * physics world, with the engine's ray cast, and the operation writes the result into the player update. Nothing here
 * knows a game: games/<game>/game.json "mover" gives the world's address path, the ray cast, the collision filter, the
 * unit scale, the up axis and the body's sizes (docs/P2P-BOT-PLAYBOOK.md step 7).
 *
 * Built with the hardware FPU (tools/build.py compiles only this file so; hook_entry saves f0-f13 and the FPSCR).
 * The block has no data section, so no float literal may appear here, not even 0: every constant comes from
 * STATE->mover_k (raw bits written by mover_init from the manifest) through volatile loads. Floats never cross into
 * the soft-float files: the interface takes and gives raw bits (u32).
 *
 * The ray cast is called as the engine's own segment test calls it (GCI: CLTPhysicsSimServer slot 95, 0x1e68d8):
 * world->castRay(&input, &output); input from, to (scaled 4-vectors), byte, filter info; output normal, fraction
 * (start 1), extra info and the first shape key (-1), key index and root collidable (0); hit = root collidable set.
 */
#include "agent.h"

#ifdef MOVER

#define U MOVER_UP              /* index of the up axis */
#define H1 (MOVER_UP == 0 ? 1 : 0) /* the two ground axes */
#define H2 (MOVER_UP == 2 ? 1 : 2)

enum {
    K_ZERO, K_ONE, K_SCALE, K_GRAVITY, K_STEP, K_RADIUS, K_HALF, K_HALF_CROUCH, K_CLEAR, K_TINY, K_TELEPORT, K_MS, K_SIDE, K_FRONT, K_MAX_FALL, K_SIDE2, K_FRONT2, K_DIAGONAL, K_FOOT, K_COUNT
};
_Static_assert(K_COUNT <= MOVER_CONSTANTS, "more constants than agent_state.mover_k holds");

static inline float k(u32 i) { return ((volatile float *)STATE->mover_k)[i]; }
static inline float f_of(u32 bits) { union { u32 u; float f; } c; c.u = bits; return *(volatile float *)&c.f; }
static inline u32 bits_of(float f) { union { u32 u; float f; } c; c.f = f; return c.u; }

void mover_init(void)
{
    u32 *kk = STATE->mover_k;
    kk[K_ZERO] = 0;
    kk[K_ONE] = 0x3f800000u;
    kk[K_SCALE] = MOVER_F_SCALE;
    kk[K_GRAVITY] = MOVER_F_GRAVITY;
    kk[K_STEP] = MOVER_F_STEP;
    kk[K_RADIUS] = MOVER_F_RADIUS;
    kk[K_HALF] = MOVER_F_HALF;
    kk[K_HALF_CROUCH] = MOVER_F_HALF_CROUCH;
    kk[K_CLEAR] = MOVER_F_CLEAR;
    kk[K_TINY] = MOVER_F_TINY;
    kk[K_TELEPORT] = MOVER_F_TELEPORT;
    kk[K_MS] = 0x3a83126fu;             /* 0.001: ms to s */
    kk[K_SIDE] = 0x3f59999au;           /* 0.85: the shoulder rays' offset, in radii */
    kk[K_FRONT] = 0x3f06db7bu;          /* sqrt(1 - 0.85^2) = 0.5268: how far a round body reaches ahead at that offset */
    kk[K_SIDE2] = 0x3ee66666u;          /* 0.45: a second pair at the middle, or a post passes between the rays */
    kk[K_FRONT2] = 0x3f649c1au;         /* sqrt(1 - 0.45^2) = 0.8930 */
    kk[K_DIAGONAL] = 0x3f3504f3u;       /* 1 / sqrt(2) */
    kk[K_FOOT] = 0x3f000000u;           /* 0.5: how far out the feet feel for a floor, in radii */
    kk[K_MAX_FALL] = MOVER_F_MAX_FALL;
}

/* A range test, not v < 0x80000000: clang merges a sign-bit test with v & 3 into a wrapping-mask rotate (build.py). */
static int pointer(u32 v) { return v - 0x10000u < 0x7fff0000u && !(v & 3); }

/* The host's physics world: holder -> object, optional virtual call, optional field. 0 if any step is missing. */
static u32 physics_world(void)
{
    struct agent_state *s = STATE;
    if (s->mover_world_frame == s->frame)
        return s->mover_world;
    s->mover_world_frame = s->frame;
    s->mover_world = 0;
    s->mover_frame_rays = 0;
    u32 o = *(volatile u32 *)MOVER_WORLD_HOLDER;
    if (!pointer(o))
        return 0;
#if MOVER_WORLD_VCALL
    u32 vt = *(volatile u32 *)o;
    if (!pointer(vt))
        return 0;
    o = (u32)bb_call_opd(*(volatile u32 *)(vt + MOVER_WORLD_VCALL), o, 0, 0, 0, 0, 0);
    if (!pointer(o))
        return 0;
#endif
#if MOVER_WORLD_FIELD
    o = *(volatile u32 *)(o + MOVER_WORLD_FIELD);
    if (!pointer(o))
        return 0;
#endif
    s->mover_world = o;
    return o;
}

/* One ray in game units: 1 and the hit's fraction and normal if it hit something. */
static int ray(u32 world, const float *from, const float *to, float *frac, float *normal)
{
    struct agent_state *s = STATE;
    float *in = (float *)s->mover_in, *out = (float *)s->mover_out;
    float scale = k(K_SCALE), zero = k(K_ZERO);
    for (int i = 0; i < 3; i++) {
        in[i] = from[i] * scale;
        in[4 + i] = to[i] * scale;
    }
    in[3] = zero;
    in[7] = zero;
    s->mover_in[8] = 0;                 /* +0x20: shape collection filter off (u8, then padding) */
    s->mover_in[9] = MOVER_FILTER;      /* +0x24: filter info */
    memset(s->mover_out, 0, sizeof s->mover_out);
    out[4] = k(K_ONE);                  /* +0x10: hit fraction */
    s->mover_out[5] = 0xffffffffu;      /* +0x14: extra info */
    s->mover_out[8] = 0xffffffffu;      /* +0x20: first shape key */
    s->mover_rays++;
    s->mover_frame_rays++;
    bb_call_opd(MOVER_CASTRAY, world, (u32)s->mover_in, (u32)s->mover_out, 0, 0, 0);
    if (!s->mover_out[MOVER_OUT_ROOT / 4])
        return 0;
    s->mover_hits++;
    *frac = out[4];
    for (int i = 0; i < 3; i++)
        normal[i] = out[i];
    return 1;
}

/* The seat's slot in mover[], mover_ms[] and mover_vel[]. An index, never the difference of two pointers: the compiler
 * divides that by the struct's size with a 32-bit multiply that overflows, and on the console the overflow stays in the
 * register's upper half and goes into the address (it crashed the host when the second bot moved, 2026-12-22). */
static u32 seat_slot(u32 seat)
{
    struct agent_state *s = STATE;
    u32 free_slot = MOVER_SEATS, oldest = 0;
    for (u32 i = 0; i < MOVER_SEATS; i++) {
        if (s->mover[i].seat == seat)
            return i;
        if (!s->mover[i].seat && free_slot == MOVER_SEATS)
            free_slot = i;
        if (s->mover[i].frame < s->mover[oldest].frame)
            oldest = i;
    }
    u32 slot = free_slot < MOVER_SEATS ? free_slot : oldest;
    memset(&s->mover[slot], 0, sizeof s->mover[slot]);
    s->mover[slot].seat = seat;
    return slot;
}

static float dot(const float *a, const float *b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }

/* A small whole number as a float, by hand: the compiler's own conversion wants a constant from a data section, which
 * the agent has not. */
static float whole(u32 n)
{
    if (!n)
        return k(K_ZERO);
    u32 lead = (u32)__builtin_clz(n);
    return f_of(((158 - lead) << 23) | (((n << lead) >> 8) & 0x7fffff));
}

/* A clear way across at the body's middle from a to b (heights of a). */
static int way_clear(u32 world, const float *a, const float *b)
{
    float from[3], to[3], n[3], frac;
    for (int i = 0; i < 3; i++) {
        from[i] = a[i];
        to[i] = b[i];
    }
    to[U] = a[U];
    return !ray(world, from, to, &frac, n);
}

/* in: fallback position x,y,z, velocity x,y,z (game units/s), dt (s) as raw bits; out: position, velocity. Returns
 * 1 when the body ends on the ground.
 *
 * Where it moves on from (since 2026-12-22): where the seat's last update put it, as a console's own body does, not the
 * host's object, which trails that by some frames (moving on from the object lost motion, gave the object a velocity
 * that was too high, and undid a put-back). How long it moves: the server's time since its last step, so lost, late or
 * bunched updates change nothing; the bridge's dt only for a first step. */
u32 mover_step(u32 seat, const u32 *in, u32 flags, u32 *out)
{
    struct agent_state *s = STATE;
    u32 cur_bits[3], client_bits[3];
    u32 world = physics_world();
    if (!world || s->mover_frame_rays > MOVER_MAX_RAYS || seat_position(seat, cur_bits)) {
        memcpy(out, in, 24);
        s->mover_fallbacks++;
        return (flags & MOVE_AIRBORNE) ? 0 : 1;
    }
    float zero = k(K_ZERO), one = k(K_ONE), tiny = k(K_TINY), clear = k(K_CLEAR);
    float radius = k(K_RADIUS), step = k(K_STEP), teleport = k(K_TELEPORT) * k(K_TELEPORT);
    float half = (flags & MOVE_CROUCHED) ? k(K_HALF_CROUCH) : k(K_HALF);
    float cur[3], p[3], v[3], d[3], from[3], to[3], n[3], bn[3] = { zero, zero, zero }, frac = zero;
    for (int i = 0; i < 3; i++) {
        cur[i] = f_of(cur_bits[i]);
        v[i] = f_of(in[3 + i]);
    }
    if (!seat_client_position(seat, client_bits)) {
        /* Near the object it is the newer of the two; far from it, it is another life's or not set yet. */
        for (int i = 0; i < 3; i++)
            d[i] = f_of(client_bits[i]) - cur[i];
        if (dot(d, d) <= teleport)
            for (int i = 0; i < 3; i++)
                cur[i] = f_of(client_bits[i]);
    }
    for (int i = 0; i < 3; i++)
        p[i] = cur[i];
    u32 slot = seat_slot(seat), now = seat_clock_ms(seat);
    struct mover_seat *m = &s->mover[slot];
    m->frame = s->frame;
    if (flags & MOVE_PLACE) {
        /* A put-back: where the bridge says, standing, as an update without the mover would put it. */
        seat_place(seat, in);
        memcpy(out, in, 24);
        memcpy(m->last, in, 12);
        memset(s->mover_vel[slot], 0, 12);
        s->mover_ms[slot] = now;
        m->vy = 0;
        m->ground = 1;
        m->steps++;
        s->mover_places++;
        return 1;
    }
    /* Put somewhere else since the last step (a respawn, a teleport): start over, standing. */
    float last[3];
    for (int i = 0; i < 3; i++)
        last[i] = f_of(m->last[i]) - cur[i];
    int fresh = !m->steps || dot(last, last) > teleport;
    if (fresh) {
        m->vy = 0;
        m->ground = 1;
        s->mover_ms[slot] = 0;
    }
    /* A jump from the ground is kept even when this update has no time of its own. */
    if (!(flags & MOVE_AIRBORNE) && m->ground && v[U] > zero) {
        m->vy = in[3 + U];
        m->ground = 2;
    }
    float dt = f_of(in[6]);
    u32 since = now - s->mover_ms[slot];
    if (now && s->mover_ms[slot] && since < 0x80000000u) {
        if (!since) {
            for (int i = 0; i < 3; i++)
                out[i] = bits_of(cur[i]);
            memcpy(out + 3, s->mover_vel[slot], 12);
            s->mover_same_frame++;
            return m->ground == 1;
        }
        if (since > MOVER_MAX_STEP_MS)
            since = MOVER_MAX_STEP_MS;
        dt = whole(since) * k(K_MS);
    }
    s->mover_ms[slot] = now;
    if (!(dt > zero)) {
        for (int i = 0; i < 3; i++) {
            out[i] = bits_of(cur[i]);
            out[3 + i] = 0;
        }
        return m->ground == 1;
    }
    m->steps++;
    s->mover_moves++;

    /* Across: up to three tries (the next slides along what stopped the last), each with rays at the knee (above
     * a step), the middle and the head, and at the knee and the middle from both shoulders (two pairs at the middle):
     * with middle rays alone a body's side went through corners, posts and door frames. */
    d[U] = zero;
    d[H1] = v[H1] * dt;
    d[H2] = v[H2] * dt;
    int touched = 0;
    for (int pass = 0; pass < 3; pass++) {
        float len2 = dot(d, d);
        if (!(len2 > tiny))
            break;
        float len = __builtin_sqrtf(len2), reach = len + radius, allowed = len, dir[3];
        int blocked = 0;
        for (int i = 0; i < 3; i++)
            dir[i] = d[i] / len;
        float heights[3] = { p[U] - half + step + clear, p[U], p[U] + half - clear };
        for (int h = 0; h < 3; h++) {
            for (int side = 0; side < (h == 0 ? 3 : h == 1 ? 5 : 1); side++) {
                float off = side == 0 ? zero : radius * k(side < 3 ? K_SIDE : K_SIDE2);
                if (side == 2 || side == 4)
                    off = -off;
                for (int i = 0; i < 3; i++)
                    from[i] = p[i];
                from[H1] = p[H1] - dir[H2] * off;
                from[H2] = p[H2] + dir[H1] * off;
                for (int i = 0; i < 3; i++)
                    to[i] = from[i] + dir[i] * reach;
                from[U] = heights[h];
                to[U] = heights[h];
                if (!ray(world, from, to, &frac, n))
                    continue;
                float room = frac * reach;
                if (side == 0) {
                    /* Stop where the body's side is a radius from the surface, measured along its normal (not along
                     * the move: meeting a wall at an angle would otherwise leave it closer than a radius). */
                    float facing = -dot(dir, n);
                    room = facing > tiny ? room - radius / facing : len;
                } else {
                    /* A round body touches what a shoulder ray meets where its own side is; it slides off that point
                     * (the way from the touched point to the body's middle), so a door frame turns it aside. */
                    float s = room;
                    room -= radius * k(side < 3 ? K_FRONT : K_FRONT2);
                    if (room > zero)
                        s -= room;
                    n[U] = zero;
                    n[H1] = -(dir[H1] * s - dir[H2] * off) / radius;
                    n[H2] = -(dir[H2] * s + dir[H1] * off) / radius;
                }
                if (room < zero)
                    room = zero;
                if (!blocked || room < allowed) {
                    blocked = 1;
                    if (room < allowed)
                        allowed = room;
                    for (int i = 0; i < 3; i++)
                        bn[i] = n[i];
                }
            }
        }
        if (!blocked) {
            for (int i = 0; i < 3; i++)
                p[i] += d[i];
            break;
        }
        for (int i = 0; i < 3; i++) {
            p[i] += dir[i] * allowed;
            d[i] -= dir[i] * allowed;
        }
        bn[U] = zero;
        float nn = dot(bn, bn), along = dot(d, bn);
        if (nn > tiny && along < zero)
            for (int i = 0; i < 3; i++)
                d[i] -= bn[i] * (along / nn);
        d[U] = zero;
        m->blocked++;
        touched = 1;
    }

    /* Out of walls: a ray along the move misses a wall met at a shallow angle until the body is already in it, so
     * four short rays (the ground axes, a radius long, at the middle) push the body back to a radius off anything; when
     * something stopped it this step, four between them too (a corner it slides round, which the axes miss). */
    for (int probe = 0; probe < (touched ? 8 : 4); probe++) {
        float dir[3] = { zero, zero, zero };
        if (probe < 4) {
            dir[probe < 2 ? H1 : H2] = (probe & 1) ? -one : one;
        } else {
            dir[H1] = (probe & 1) ? -k(K_DIAGONAL) : k(K_DIAGONAL);
            dir[H2] = (probe & 2) ? -k(K_DIAGONAL) : k(K_DIAGONAL);
        }
        for (int i = 0; i < 3; i++) {
            from[i] = p[i];
            to[i] = p[i] + dir[i] * radius;
        }
        if (ray(world, from, to, &frac, n)) {
            float push = radius * (one - frac);
            for (int i = 0; i < 3; i++)
                p[i] -= dir[i] * push;
        }
    }
    /* Whatever the slides and pushes made of it, the body's middle never crosses a surface: if the straight way from
     * where it was is blocked, it stays there this step. */
    for (int i = 0; i < 3; i++)
        d[i] = p[i] - cur[i];
    d[U] = zero;
    if (dot(d, d) > tiny && !way_clear(world, cur, p)) {
        p[H1] = cur[H1];
        p[H2] = cur[H2];
        s->mover_undone++;
    }

    /* Up and down: the bridge's own flight keeps its vertical speed; otherwise gravity, and a jump from the ground. */
    float vy = f_of(m->vy);
    if (flags & MOVE_AIRBORNE)
        vy = v[U];
    else if (m->ground == 1)
        vy = zero;
    else if (!m->ground)
        vy -= k(K_GRAVITY) * dt;
    if (vy < -k(K_MAX_FALL))
        vy = -k(K_MAX_FALL);
    float dy = vy * dt;
    u32 ground = 0;
    if (vy > zero) {
        for (int i = 0; i < 3; i++)
            from[i] = to[i] = p[i];
        to[U] = p[U] + half + dy;
        if (ray(world, from, to, &frac, n)) {
            float room = frac * (half + dy) - half;
            dy = room > zero ? room : zero;
            vy = zero;
        }
        p[U] += dy;
    } else {
        /* Down from the middle: far enough for this step's fall, and to keep to the floor over a step down. A floor
         * more than a step above the feet is no step but the top of something the body is beside or under: it does not
         * go there, and stands (or falls) where it was across. */
        float reach = half + clear + (m->ground ? step : zero) + (dy < zero ? -dy : zero);
        for (int again = 0; again < 2; again++) {
            for (int i = 0; i < 3; i++)
                from[i] = to[i] = p[i];
            to[U] = p[U] - reach;
            if (!ray(world, from, to, &frac, n)) {
                /* Nothing under the middle: the feet are wider than that. Levels have slits between their pieces
                 * (28 cm on Amusement Mile's stairs), and a body stands on a ledge's edge. */
                float best = zero;
                int found = 0;
                for (int foot = 0; foot < 4; foot++) {
                    float off = radius * k(K_FOOT);
                    for (int i = 0; i < 3; i++)
                        from[i] = to[i] = p[i];
                    from[foot < 2 ? H1 : H2] += (foot & 1) ? -off : off;
                    to[H1] = from[H1];
                    to[H2] = from[H2];
                    to[U] = p[U] - reach;
                    if (!ray(world, from, to, &frac, n))
                        continue;
                    float at = p[U] - frac * reach + half;
                    if (at <= p[U] + step + clear && at >= p[U] + dy - clear && (!found || at > best)) {
                        best = at;
                        found = 1;
                    }
                }
                if (found) {
                    p[U] = best;
                    vy = zero;
                    ground = 1;
                } else {
                    p[U] += dy;
                }
                break;
            }
            float stand = p[U] - frac * reach + half;
            if (stand > p[U] + step + clear) {
                if (again) {
                    /* Its legs are in something where it already was: up onto that, if there is room over it. */
                    for (int i = 0; i < 3; i++)
                        from[i] = to[i] = p[i];
                    to[U] = stand + half;
                    if (!ray(world, from, to, &frac, n)) {
                        p[U] = stand;
                        ground = 1;
                    }
                    vy = zero;
                    break;
                }
                p[H1] = cur[H1];
                p[H2] = cur[H2];
                s->mover_undone++;
                continue;
            }
            if (stand >= p[U] + dy - clear) {
                p[U] = stand;
                vy = zero;
                ground = 1;
            } else {
                p[U] += dy;
            }
            break;
        }
    }
    m->vy = bits_of(vy);
    m->ground = ground;
    for (int i = 0; i < 3; i++) {
        out[i] = bits_of(p[i]);
        m->last[i] = out[i];
        d[i] = (p[i] - cur[i]) / dt;
    }
    /* The velocity goes on to the host's physics and to consoles, which draw a body ahead by it. A push out of a wall (up
     * to 50 cm in one step) or a step up (36 cm) is no speed: as one it is over 10 m/s, and a bot brushing a wall was
     * drawn into it. So never faster across than was asked for, and on the ground no steeper than one up for one along. */
    float asked = v[H1] * v[H1] + v[H2] * v[H2], got = d[H1] * d[H1] + d[H2] * d[H2];
    if (got > asked) {
        float scale = asked > tiny ? __builtin_sqrtf(asked / got) : zero;
        d[H1] *= scale;
        d[H2] *= scale;
        got = asked > tiny ? asked : zero;
    }
    float rise = ground ? __builtin_sqrtf(got) : k(K_MAX_FALL);
    if (d[U] > rise)
        d[U] = rise;
    if (d[U] < -rise)
        d[U] = -rise;
    for (int i = 0; i < 3; i++)
        out[3 + i] = bits_of(d[i]);
    memcpy(s->mover_vel[slot], out + 3, 12);
    return ground;
}

#endif

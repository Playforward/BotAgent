/* Runs a patch's own seat_tick (games/gci/seat.c) as PowerPC code against a made-up host, with every load and store
 * checked (tools/ppcmover.c): living bots a death has left broken are put right, dead ones and people are left alone.
 *   tools/seattest.sh <patch.yml>
 * A crash in seat.c would otherwise first show in the game. The game functions are the test's: it records the calls. */
#define PPC_GUEST 1
#include "ppcmover.c"

/* The mover's side of the interpreter is not used here. */
u32 seat_position(u32 s, u32 *p) { (void)s; (void)p; return 1; }
u32 seat_client_position(u32 s, u32 *p) { (void)s; (void)p; return 1; }
void seat_place(u32 s, const u32 *p) { (void)s; (void)p; }
u32 seat_clock_ms(u32 s) { (void)s; return 0; }
s32 bb_call_opd(u32 o, u32 a, u32 b, u32 c, u32 d, u32 e, u32 f_) { (void)o; (void)a; (void)b; (void)c; (void)d; (void)e; (void)f_; return 0; }

/* The host's memory: 4 KB pages, there once the test has put something on them. */
static struct { u32 page; unsigned char b[0x1000]; } pages[256];
static int page_count;

static unsigned char *page_of(u32 ea, int make)
{
    for (int i = 0; i < page_count; i++)
        if (pages[i].page == ea >> 12)
            return pages[i].b + (ea & 0xfff);
    if (!make || page_count == 256)
        return 0;
    pages[page_count].page = ea >> 12;
    return pages[page_count++].b + (ea & 0xfff);
}

static unsigned char *guest(u32 ea, u32 size) { return (ea & 0xfff) + size <= 0x1000 ? page_of(ea, 0) : 0; }

static void w32(u32 ea, u32 v) { unsigned char *p = page_of(ea, 1); for (int i = 4; i--; v >>= 8) p[i] = (unsigned char)v; }
static void w8(u32 ea, u32 v) { *page_of(ea, 1) = (unsigned char)v; }
static u32 r32(u32 ea) { return (u32)load(ea, 4); }
static u32 r8(u32 ea) { return (u32)load(ea, 1); }

enum { GETFLAGS = 0x01900010, PLAYING = 0x01900020, HIDE = 0x01900030, SERVER = 0x30000000, COMMON = 0x30001000, MODEL = 0x30002000,
       MISSION = 0x30003000, CONNMGR = 0x30004000, PLAYERS = 0x30005000 };
enum { WELL, TPOSE, HIDDEN, SPECTATING, DEAD, BLINK, PERSON, HOST, KINDS };
static const char *const kind_name[] = { "a well bot", "a T-posed bot", "a hidden bot", "a bot left spectating", "a dead bot",
                                         "a bot hidden for one look", "another person", "the host" };
static u32 client_of(int i) { return 0x31000000u + 0x1000u * (u32)i; }
static u32 player_of(int i) { return 0x32000000u + 0x4000u * (u32)i; }
static u32 object_of(int i) { return 0x33000000u + 0x1000u * (u32)i; }
static u32 tracker_of(int i, int t) { return object_of(i) + 0x200 + 0x80 * (u32)t; }
static u32 flags_of[KINDS], shown[KINDS], unspectated[KINDS], stopped[KINDS], marked[KINDS], respawns[KINDS], looks[KINDS];
static const u32 ids[3] = { 0x16, 0x1a, 0xff };

static int who(u32 ea, u32 (*of)(int))
{
    for (int i = 0; i < KINDS; i++)
        if (of(i) == ea)
            return i;
    fail("a call for something that is no player", ea);
    return 0;
}

static void build(void)
{
    w32(SEAT_SERVER_MGR_PTR, SERVER);
    w32(SEAT_CONNMGR_PTR, CONNMGR);
    w32(CONNMGR + SEAT_CONNMGR_SLOTS, CONNMGR + 0x800);
    w32(SEAT_MISSION_MGR_PTR, MISSION);
    w32(MISSION + SEAT_GAME_STATE, 6);
    w32(SEAT_COMMON_PTR, COMMON);
    w32(COMMON, COMMON + 0x100);
    w32(COMMON + 0x100 + SEAT_COMMON_GET_FLAGS, GETFLAGS);
    w32(ANIM_MODEL_PTR, MODEL);
    w32(MODEL, MODEL + 0x100);
    w32(MODEL + 0x100 + ANIM_SET_PLAYING, PLAYING);
    w32(SEAT_PLAYER_LIST_BEGIN, PLAYERS);
    w32(SEAT_PLAYER_LIST_END, PLAYERS + 4 * KINDS);
    u32 head = SERVER + SEAT_SM_CLIENTS, before = head;
    for (int i = 0; i < KINDS; i++) {
        u32 c = client_of(i), node = c + 0x800, gcd = c + 0x900 - 0x900 + 0x10000000u, machine = c + 0xa00, conn = c + 0xb00;
        w32(before + 4, node);
        w32(node + 8, c);
        w32(node + 4, head);
        before = node;
        w8(c + SEAT_CLIENT_ID, (u32)i);
        w32(c + SEAT_CLIENT_FLAGS, i == HOST ? SEAT_FLAG_LOCAL : 0);
        w32(c + SEAT_CLIENT_CONN, conn);
        w32(conn + SEAT_CONN_NET, i == PERSON || i == HOST ? 0x35000000 : 0);
        w32(CONNMGR + 0x800 + 4 * (u32)i, gcd);
        w32(gcd + SEAT_GCD_LAST_PING, 0);
        w32(gcd + SEAT_GCD_LAST_UPDATE, 0);
        w32(gcd + SEAT_GCD_STATE_MACHINE, machine);
        w32(machine + SEAT_SM_STATE, SEAT_STATE_IN_WORLD);
        w8(gcd + SEAT_GCD_IN_WORLD, 1);
        u32 p = player_of(i), o = object_of(i);
        w32(PLAYERS + 4 * (u32)i, p);
        w32(p, p + 0x3000);
        w32(p + 0x3000 + SEAT_PLAYER_HIDE, HIDE);
        w32(p + SEAT_PLAYER_CLIENT, c);
        w32(p + SEAT_PLAYER_HOBJECT, o);
        w8(p + SEAT_PLAYER_STATE, i == DEAD ? SEAT_PLAYER_DYING : SEAT_PLAYER_ALIVE);
        w32(p + SEAT_PLAYER_SPECTATING, i == SPECTATING ? 5 : 0);
        u32 last = o + ANIM_OBJ_TRACKERS;
        int broken = i == TPOSE || i == DEAD || i == PERSON;
        w8(o + ANIM_OBJ_BLEND_DIRTY, 0);
        for (int t = 0; t < 3; t++) {
            u32 n = o + 0x180 + 0x10 * (u32)t, tr = tracker_of(i, t);
            w32(last + 4, n);
            w32(n + 4, o + ANIM_OBJ_TRACKERS);
            w32(n + ANIM_TRACKER_NODE, tr);
            last = n;
            w8(tr + ANIM_TRACKER_ID, ids[t]);
            w32(tr + ANIM_TRACKER_WEIGHT, broken && t < 2 ? 0 : ANIM_WEIGHT_ONE);
            w8(tr + ANIM_TRACKER_FLAGS, t < 2 || broken ? 3 : 0);
        }
        flags_of[i] = i == HIDDEN || i == SPECTATING || i == DEAD || i == BLINK ? 0x20 : 0x10031;
    }
}

/* The game's functions the tick may call. */
static u32 game_call(u32 code, const u32 *a)
{
    if (code == ANIM_MARK_CHANGED) {
        if (a[0] != SERVER || a[2] != ANIM_MARK_ANIM)
            fail("the change mark's arguments", a[2]);
        marked[who(a[1], object_of)]++;
    } else if (code == GETFLAGS) {
        int i = who(a[1], object_of);
        looks[i]++;
        store(a[3], 4, flags_of[i]);
        if (i == BLINK && looks[i] == 1)
            flags_of[i] = 0x10031; /* the game shows it by itself */
    } else if (code == PLAYING) {
        int i = who(a[1], object_of);
        if (a[2] != 0xff || a[3])
            fail("SetPlaying's arguments", a[2]);
        store(tracker_of(i, 2) + ANIM_TRACKER_FLAGS, 1, r8(tracker_of(i, 2) + ANIM_TRACKER_FLAGS) & ~1u);
        stopped[i]++;
    } else if (code == HIDE) {
        int i = who(a[0], player_of);
        if (a[1])
            fail("it hid a body", a[1]);
        flags_of[i] |= 0x10011;
        shown[i]++;
    } else if (code == SEAT_SET_SPECTATOR) {
        int i = who(a[0], player_of);
        if (a[1] || a[2] != 1)
            fail("the spectator call's arguments", a[1]);
        store(a[0] + SEAT_PLAYER_SPECTATING, 4, 0); /* and the flags it kept, those of a hidden body, stay as they are */
        unspectated[i]++;
    } else if (code == SEAT_RESPAWN_REQUEST) {
        respawns[who(a[0], player_of)]++;
    } else {
        fail("a game function the tick has no business calling", code);
    }
    return 0;
}

static void tick(u32 frame)
{
    static u32 calls[2];
    if (!calls[0])
        calls[0] = entry("bb_call"), calls[1] = entry("bb_call_opd");
    for (int i = 0; i < 32; i++) {
        g[i] = RUBBISH + ((u64)i << 40) + (u64)i;
        f[i] = NAN;
    }
    g[1] = STACK + 0x3e000;
    g[3] = frame;
    lr = RETURN;
    pc = entry("seat_tick");
    for (u32 n = 0; pc != RETURN; n++) {
        if (n > 2000000)
            fail("it does not end", n);
        if (pc - CODE >= sizeof ppc_code || pc & 3)
            fail("a jump out of the block", pc);
        if (pc == calls[0] || pc == calls[1]) {
            u32 a[6];
            for (int i = 0; i < 6; i++)
                a[i] = (u32)g[4 + i];
            u32 r = game_call((u32)g[3], a);
            g[0] = ctr = RUBBISH;
            for (int i = 4; i <= 12; i++)
                g[i] = RUBBISH;
            g[3] = r;
            cr = (cr & 0x00fff000u) | 0x50000005u;
            if (lr >> 32)
                fail("a return address over 32 bits", lr);
            pc = (u32)lr;
            continue;
        }
        const unsigned char *p = ppc_code + (pc - CODE);
        step((u32)p[0] << 24 | (u32)p[1] << 16 | (u32)p[2] << 8 | p[3]);
    }
    for (int i = 14; i < 32; i++)
        if ((u32)g[i] != (u32)(RUBBISH + (u64)i))
            fail("a register it must keep was changed", (u64)i);
    if (g[1] != STACK + 0x3e000)
        fail("the stack pointer was changed", g[1]);
}

static int failures;
#define CHECK(ok, ...) do { printf((ok) ? "ok   " : "FAIL "); printf(__VA_ARGS__); printf("\n"); failures += !(ok); } while (0)

int main(void)
{
    build();
    for (u32 frame = 1; frame <= 90; frame++)
        tick(frame);
    for (int i = 0; i < KINDS; i++) {
        u32 w0 = r32(tracker_of(i, 0) + ANIM_TRACKER_WEIGHT), w1 = r32(tracker_of(i, 1) + ANIM_TRACKER_WEIGHT);
        int weights = w0 == ANIM_WEIGHT_ONE && w1 == ANIM_WEIGHT_ONE, main_on = r8(tracker_of(i, 2) + ANIM_TRACKER_FLAGS) & 1;
        int visible = flags_of[i] & 1, left_alone = i == DEAD || i == PERSON;
        int calls = (int)(shown[i] + unspectated[i] + stopped[i] + marked[i]);
        int want = i == TPOSE ? 2 : i == HIDDEN ? 1 : i == SPECTATING ? 2 : 0;
        CHECK((left_alone ? !weights && main_on : weights && !main_on && visible) && calls == want && respawns[i] == (i == DEAD ? 3 : 0),
              "%s: layers %s, death animation %s, %s; %d calls to put it right, %u respawn requests", kind_name[i],
              weights ? "shown" : "at weight 0", main_on ? "on" : "off", visible ? "drawn" : "hidden", calls, respawns[i]);
    }
    CHECK(r32(AGENT_STATE + BODY_CHECK_OFFSET + 8) == 2 && r32(AGENT_STATE + BODY_CHECK_OFFSET + 12) == 1
          && r32(AGENT_STATE + BODY_CHECK_OFFSET + 16) == 1 && r32(AGENT_STATE + BODY_CHECK_OFFSET + 20) == 2,
          "counted: 2 layers, 1 death animation, 1 spectator, 2 shown");
    /* A second death of the same body, on the same object: put right again. */
    store(tracker_of(TPOSE, 0) + ANIM_TRACKER_WEIGHT, 4, 0);
    store(player_of(TPOSE) + SEAT_PLAYER_STATE, 1, SEAT_PLAYER_DYING);
    tick(91);
    int waits = r32(tracker_of(TPOSE, 0) + ANIM_TRACKER_WEIGHT) == 0;
    store(player_of(TPOSE) + SEAT_PLAYER_STATE, 1, SEAT_PLAYER_ALIVE);
    tick(92);
    CHECK(waits && r32(tracker_of(TPOSE, 0) + ANIM_TRACKER_WEIGHT) == ANIM_WEIGHT_ONE, "a later life on the same object: left while dying, put right in the first frame alive");
    printf(failures ? "%d FAILED\n" : "all passed\n", failures);
    return failures != 0;
}

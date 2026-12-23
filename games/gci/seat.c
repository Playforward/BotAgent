/* GCI bot seats: a bot is an engine client with no network connection.
 *
 * It does what the game's hello handler (0x115ae0) does for a real player, from the server frame:
 *   1. a connection record copied from the host's, with no network connection (+0x24 = 0), so every send to the
 *      bot is dropped by SendToClient;
 *   2. the engine's new-client function on that record, slot 0, not local;
 *   3. the hello data (NetClientData) copied from the host's, with the bot's name and a unique id;
 *   4. the "got hello" flag, then the server shell's OnAddClient, which builds the GameClientData;
 *   5. the game's connection state machine moved to LoggedIn (whose OnEnter marks security passed and goes on to
 *      Loading, which calls FinishClientConnect), then to Loaded. The game's own Loaded update moves it to InWorld
 *      once the engine has called OnClientEnterWorld.
 * Closing moves the state machine to Error, whose handler kicks the client after a short delay.
 * Every frame, seat_tick does for each seat what a real client's messages would make the server do:
 *   - keepalive: a seat sends no messages, so the game's last-update time would never move; it is moved up to the
 *     game's own last keepalive time;
 *   - joining: the player info announcement a real client's Hello message triggers (to every client), then, once
 *     the game has the seat's player in the world, what the InWorld message handler (0x8f3434) does
 *     with a client's InWorld message: the team (the open's, or the smaller team), team and loadout setup, ClientInit,
 *     the in-world flag, the mission manager's OnPlayerInWorld, and spectator mode if not alive;
 *   - spawning: while the seat's player isn't alive and the game is playing, the respawn request (message 112's
 *     handler), every RESPAWN_EVERY frames. The game's own can-respawn check decides when it actually spawns.
 * seat_move places a seat's alive player the way the server takes a client's position update (0x87adf0): last
 * client position, velocity, the player's rigid body, then the object's position and rotation. The server doesn't
 * simulate players (each client moves its own), so this is how a seat moves. (Teleport alone was undone: live
 * 2026-12-07 the bot stayed at its spawn.)
 * Every address and offset is a SEAT_* define from game.json "seats" (see the notes there and RE-Work/gci/NOTES.md).
 */
#include "agent.h"

#ifdef SEATS

/* Status codes (relay seat reply). */
#define ST_NO_SERVER 1
#define ST_NO_HOST 2
#define ST_ALLOC 3
#define ST_NEW_CLIENT 4
#define ST_NO_CLIENT_DATA 5
#define ST_REJECTED 6
#define ST_NOT_A_SEAT 7

#define CLIENT_LIST_MAX 64

static inline u32 rd32(u32 a) { return *(volatile u32 *)a; }
static inline void wr32(u32 a, u32 v) { *(volatile u32 *)a = v; }
static inline u8 rd8(u32 a) { return *(volatile u8 *)a; }
static inline void wr8(u32 a, u8 v) { *(volatile u8 *)a = v; }

static u32 server_mgr(void) { return rd32(SEAT_SERVER_MGR_PTR); }

/* The first local client with a connection record: the host's own player. */
static u32 host_client(u32 sm)
{
    u32 head = sm + SEAT_SM_CLIENTS;
    u32 node = rd32(head + 4);
    for (int i = 0; node && node != head && i < CLIENT_LIST_MAX; i++, node = rd32(node + 4)) {
        u32 c = rd32(node + 8);
        if (c && (rd32(c + SEAT_CLIENT_FLAGS) & SEAT_FLAG_LOCAL) && rd32(c + SEAT_CLIENT_CONN))
            return c;
    }
    return 0;
}

/* Is c a client in the server's list that isn't local? (Seat ids come from the bridge, so check before use.) */
static int is_remote_client(u32 sm, u32 c)
{
    u32 head = sm + SEAT_SM_CLIENTS;
    u32 node = rd32(head + 4);
    for (int i = 0; node && node != head && i < CLIENT_LIST_MAX; i++, node = rd32(node + 4))
        if (rd32(node + 8) == c)
            return !(rd32(c + SEAT_CLIENT_FLAGS) & SEAT_FLAG_LOCAL);
    return 0;
}

/* The client's GameClientData, through the ServerConnectionMgr's slots by engine client id. */
static u32 game_client_data(u32 client)
{
    u32 mgr = rd32(SEAT_CONNMGR_PTR);
    if (!mgr)
        return 0;
    u32 slots = rd32(mgr + SEAT_CONNMGR_SLOTS);
    return slots ? rd32(slots + 4 * rd8(client + SEAT_CLIENT_ID)) : 0;
}

/* The client's game connection state machine. */
static u32 state_machine(u32 client)
{
    u32 gcd = game_client_data(client);
    return gcd ? rd32(gcd + SEAT_GCD_STATE_MACHINE) : 0;
}

static void set_state(u32 machine, u32 state)
{
    bb_call_opd(rd32(rd32(machine) + SEAT_SM_SET_STATE), machine, state, 0, 0, 0, 0);
}

static u32 alloc(u32 size) { return (u32)bb_call(SEAT_ALLOC, size, 0, 0, 0, 0, 0); }
static void dealloc(u32 ptr) { if (ptr) bb_call(SEAT_FREE, ptr, 0, 0, 0, 0, 0); }

void seat_open(const struct relay_seat_open *q, struct relay_seat_reply *r)
{
    u32 sm = server_mgr();
    if (!sm) {
        r->status = ST_NO_SERVER;
        return;
    }
    u32 host = host_client(sm);
    u32 hconn = host ? rd32(host + SEAT_CLIENT_CONN) : 0;
    u32 hhello = host ? rd32(host + SEAT_CLIENT_HELLO) : 0;
    u32 hlen = host ? rd32(host + SEAT_CLIENT_HELLO_LEN) : 0;
    if (!hconn || !hhello || hlen < SEAT_HELLO_MIN || hlen > SEAT_HELLO_MAX) {
        r->status = ST_NO_HOST;
        return;
    }

    /* 1. Connection record: the host's, unlinked, not local, no network connection. Freed here only when the engine
     * never got it (allocation or new client failed). Once a client holds it, the engine's client removal (0x1fcedc)
     * frees the hello data (client +0xc, same allocator) and only lowers the record's client count (+0x34); the
     * record itself (0x38 bytes) stays allocated: a small leak per seat, accepted, because freeing it while the client
     * still lives (it is kicked some frames after its state is Error) leaves engine code reading a freed record. */
    u32 conn = alloc(SEAT_CONN_SIZE);
    u32 hello = alloc(hlen);
    if (!conn || !hello) {
        dealloc(hello);
        hello = 0;
        dealloc(conn);
        conn = 0;
        r->status = ST_ALLOC;
        return;
    }
    memcpy((void *)conn, (const void *)hconn, SEAT_CONN_SIZE);
    wr32(conn + 0, conn);
    wr32(conn + 4, conn);
    wr32(conn + 8, conn);
    wr8(conn + SEAT_CONN_LOCAL, 0);
    wr32(conn + SEAT_CONN_NET, 0);
    wr32(conn + SEAT_CONN_LIST, conn + SEAT_CONN_LIST);
    wr32(conn + SEAT_CONN_LIST + 4, conn + SEAT_CONN_LIST);
    wr8(conn + SEAT_CONN_REFS, 1);

    /* 3. Hello data: the host's, with the bot's name and a unique id (the record's address). */
    memcpy((void *)hello, (const void *)hhello, hlen);
    u16 *name = (u16 *)(hello + SEAT_HELLO_NAME);
    int i = 0;
    for (; i < SEAT_HELLO_NAME_CHARS - 1 && i < SEAT_NAME_MAX && q->name[i]; i++)
        name[i] = q->name[i];
    for (; i < SEAT_HELLO_NAME_CHARS; i++)
        name[i] = 0;
    wr32(hello + SEAT_HELLO_ID, conn);

    /* 2. The engine client. */
    u32 client = (u32)bb_call(SEAT_NEW_CLIENT, sm, conn, 0, 0, 0, 0);
    if (!client) {
        dealloc(hello);
        hello = 0;
        dealloc(conn);
        conn = 0;
        r->status = ST_NEW_CLIENT;
        return;
    }
    r->seat = client;
    r->detail = rd8(client + SEAT_CLIENT_ID);

    /* 4. Hello received, then the game's OnAddClient. */
    wr32(client + SEAT_CLIENT_HELLO, hello);
    wr32(client + SEAT_CLIENT_HELLO_LEN, hlen);
    wr32(client + SEAT_CLIENT_FLAGS, rd32(client + SEAT_CLIENT_FLAGS) | SEAT_FLAG_GOT_HELLO);
    u32 shell = rd32(SEAT_SHELL_PTR);
    bb_call_opd(rd32(rd32(shell) + SEAT_SHELL_ON_ADD_CLIENT), shell, client, 0, 0, 0, 0);
    u32 gcd = game_client_data(client);
    if (gcd)
        wr8(gcd + SEAT_GCD_TEAM_REQUEST, q->team); /* read when the seat joins (seat_tick) */

    /* 5. Past the handshake. */
    u32 machine = state_machine(client);
    if (!machine) {
        /* The client holds the hello and the record now: the engine frees the hello when it removes the client. */
        r->status = ST_NO_CLIENT_DATA;
        return;
    }
    if (rd32(machine + SEAT_SM_STATE) == SEAT_STATE_ERROR) {
        /* The client holds the hello and the record now: the engine frees the hello when it removes the client. */
        r->status = ST_REJECTED;
        r->state = SEAT_STATE_ERROR;
        return;
    }
    set_state(machine, SEAT_STATE_LOGGED_IN);
    set_state(machine, SEAT_STATE_LOADED);
    r->state = (u8)rd32(machine + SEAT_SM_STATE);
    r->status = 0;
}

/* A seat is a client whose connection record has no network connection; every real remote client has one. */
static int is_seat(u32 client)
{
    if (rd32(client + SEAT_CLIENT_FLAGS) & SEAT_FLAG_LOCAL)
        return 0;
    u32 conn = rd32(client + SEAT_CLIENT_CONN);
    return conn && !rd32(conn + SEAT_CONN_NET);
}

/* The CPlayerObj the game made for this client, from the player list: its living one if there is one (a dead body may
 * keep its client for a while and comes first in the list), else the first. */
static u32 find_player(u32 client)
{
    u32 begin = rd32(SEAT_PLAYER_LIST_BEGIN), end = rd32(SEAT_PLAYER_LIST_END), first = 0;
    if (!begin || end < begin || ((end - begin) & 3))
        return 0;
    for (u32 p = begin; p < end; p += 4) {
        u32 obj = rd32(p);
        if (obj && !(obj & 3) && rd32(obj + SEAT_PLAYER_CLIENT) == client) {
            if (rd8(obj + SEAT_PLAYER_STATE) == SEAT_PLAYER_ALIVE)
                return obj;
            if (!first)
                first = obj;
        }
    }
    return first;
}

static u32 vcall1(u32 obj, u32 off) { return (u32)bb_call_opd(rd32(rd32(obj) + off), obj, 0, 0, 0, 0, 0); }

#define TEAMS_MAX 8

/* The team with the fewest players (the other players' GetTeamID), or 255 if the game has no teams. */
static u8 smaller_team(u32 self)
{
    u32 shell = rd32(SEAT_TEAM_MGR_SHELL_PTR);
    if (!shell)
        return 255;
    u32 teams = (u32)bb_call(SEAT_TEAM_COUNT, shell + SEAT_TEAM_MGR, 0, 0, 0, 0, 0) & 0xff;
    if (!teams || teams > TEAMS_MAX)
        return 255;
    u32 count[TEAMS_MAX];
    for (u32 i = 0; i < TEAMS_MAX; i++)
        count[i] = 0;
    u32 begin = rd32(SEAT_PLAYER_LIST_BEGIN), end = rd32(SEAT_PLAYER_LIST_END);
    if (begin && end >= begin && !((end - begin) & 3)) {
        for (u32 p = begin; p < end; p += 4) {
            u32 obj = rd32(p);
            if (!obj || (obj & 3) || obj == self)
                continue;
            u32 t = vcall1(obj, SEAT_PLAYER_GET_TEAM) & 0xff;
            if (t < teams)
                count[t]++;
        }
    }
    u32 best = 0;
    for (u32 i = 1; i < teams; i++)
        if (count[i] < count[best])
            best = i;
    return (u8)best;
}

/* What the InWorld message handler does with a client's InWorld message (minus the name, loadout and insignia it
 * reads from the message: the seat keeps the host's copies from its hello data). */
static void player_info(u32 client, u32 type)
{
    u32 shell = rd32(SEAT_TEAM_MGR_SHELL_PTR);
    if (shell)
        bb_call(SEAT_SEND_PLAYER_INFO, shell, 0, client, type, 0, 0); /* to: 0 = every client */
}

static void join(u32 client, u32 gcd, u32 player)
{
    /* A real client's Hello message makes the server announce it to every other client (0x8f16e0); a seat skips
     * Hello, so it is announced here. Without this no client lists or draws the seat's player. */
    player_info(client, SEAT_PI_JOIN);
    u8 team = rd8(gcd + SEAT_GCD_TEAM_REQUEST);
    if (team == 255)
        team = smaller_team(player);
    wr8(gcd + SEAT_GCD_LOADOUT_TOGGLE, 1);
    wr8(gcd + SEAT_GCD_TEAM_REQUEST, team);
    bb_call(SEAT_APPLY_TEAM, gcd, 0, 0, 0, 0, 0);
    if (!(bb_call(SEAT_PLAYER_CLIENT_INIT, player, 0, 0, 0, 0, 0) & 0xff))
        return; /* tried again on a later frame */
    bb_call(SEAT_PLAYER_POST_INIT, player, 0, 0, 0, 0, 0);
    wr8(gcd + SEAT_GCD_IN_WORLD, 1);
    bb_call(SEAT_MISSION_ON_PLAYER_IN_WORLD, rd32(SEAT_MISSION_MGR_PTR), player, 0, 0, 0, 0);
    if (!(vcall1(player, SEAT_PLAYER_IS_ALIVE) & 0xff))
        bb_call(SEAT_SET_SPECTATOR, player, 5, 0, 0, 0, 0);
    player_info(client, SEAT_PI_UPDATE); /* team and loadout as set above */
}

static int game_playing(void)
{
    u32 mission = rd32(SEAT_MISSION_MGR_PTR);
    if (!mission)
        return 0;
    u32 st = rd32(mission + SEAT_GAME_STATE);
    return st >= SEAT_STATE_PLAYING_FIRST && st <= SEAT_STATE_PLAYING_LAST;
}

static void recover_stuck_human(u32 sm, u32 frame)
{
    struct agent_state *s = STATE;
    if (!game_playing()) {
        s->human_dying_player = 0;
        s->human_dying_since = 0;
        return;
    }
    u32 host = host_client(sm);
    if (!host) {
        s->human_dying_player = 0;
        s->human_dying_since = 0;
        return;
    }
    u32 begin = rd32(SEAT_PLAYER_LIST_BEGIN), end = rd32(SEAT_PLAYER_LIST_END);
    if (!begin || end < begin || ((end - begin) & 3)) {
        s->human_dying_player = 0;
        s->human_dying_since = 0;
        return;
    }
    u32 dying_obj = 0;
    for (u32 p = begin; p < end; p += 4) {
        u32 obj = rd32(p);
        if (!obj || (obj & 3) || rd32(obj + SEAT_PLAYER_CLIENT) != host)
            continue;
        u8 st = rd8(obj + SEAT_PLAYER_STATE);
        if (st == SEAT_PLAYER_ALIVE || st == SEAT_PLAYER_SPECTATOR) {
            s->human_dying_player = 0;
            s->human_dying_since = 0;
            return;
        }
        if (st == SEAT_PLAYER_DYING)
            dying_obj = obj;
    }
    if (!dying_obj) {
        s->human_dying_player = 0;
        s->human_dying_since = 0;
        return;
    }
    if (s->human_dying_player != dying_obj) {
        s->human_dying_player = dying_obj;
        s->human_dying_since = frame;
        return;
    }
    u32 stuck = frame - s->human_dying_since;
    if (stuck >= SEAT_HUMAN_DYING_TIMEOUT && !(frame % SEAT_RESPAWN_EVERY)) {
        if (stuck >= SEAT_HUMAN_DYING_TIMEOUT + 90)
            bb_call(SEAT_SET_SPECTATOR, dying_obj, SEAT_PLAYER_SPECTATOR, 0, 0, 0, 0);
        bb_call(SEAT_RESPAWN_REQUEST, dying_obj, 0, 0, 0, 0, 0);
    }
}

#ifdef ANIMS
static inline u16 rd16(u32 a) { return *(volatile u16 *)a; }

/* The tracker with this id on a model instance, or 0. */
static u32 find_tracker(u32 obj, u32 id)
{
    u32 head = obj + ANIM_OBJ_TRACKERS;
    u32 node = rd32(head + 4);
    for (int i = 0; node && node != head && i < CLIENT_LIST_MAX; i++, node = rd32(node + 4)) {
        u32 t = rd32(node + ANIM_TRACKER_NODE);
        if (t && rd8(t + ANIM_TRACKER_ID) == id)
            return t;
    }
    return 0;
}

/* A living bot's body as the game itself leaves one that has just come alive. The game keeps one player object for all
 * of a client's lives, and what a death does to it stays unless something undoes it (static, 2026-12-23):
 *   - 0x700dec (CPlayerObj vtable +0x194 -> 0x701df0 -> 0x7017b8) stops every animation tracker, sets its blend weight to 0
 *     and plays the death on the main one. Coming alive (0x84a2dc) stops the main one, but no server code found sets the
 *     two networked layers' weights again, nor does a player update (0x84fd10): the bind pose shows, the T-pose.
 *   - spectator mode (0x8800e8) hides the body and keeps its flags to put back later; flags kept from a body already
 *     hidden leave a living bot nobody can see.
 * Each is put right with the game's own calls and counted (struct body_check), so a match shows which really happen. */
static void seat_check_body(u32 client, u32 player, u32 frame)
{
    struct body_check *b = BODY_CHECK;
    u32 obj = rd32(player + SEAT_PLAYER_HOBJECT), model = rd32(ANIM_MODEL_PTR);
    if (!obj || (obj & 3) || !model)
        return;
    b->checks++;
    u32 changed = 0;
    for (u32 layer = 0; layer < 2; layer++) {
        u32 t = find_tracker(obj, layer ? ANIM_LAYER_UPPER : ANIM_LAYER_LOWER);
        if (!t) {
            b->no_layer++;
            continue;
        }
        u32 weight = rd32(t + ANIM_TRACKER_WEIGHT);
        if (weight == ANIM_WEIGHT_ONE)
            continue;
        b->weights++;
        b->last_player = player;
        b->last_weight = weight;
        wr32(t + ANIM_TRACKER_WEIGHT, ANIM_WEIGHT_ONE);
        changed = 1;
    }
    if (changed) { /* as the server's own SetTrackerWeight (0x1ff4ac) after a change */
        wr8(obj + ANIM_OBJ_BLEND_DIRTY, 1);
        bb_call(ANIM_MARK_CHANGED, server_mgr(), obj, ANIM_MARK_ANIM, 0, 0, 0);
    }
    u32 main = find_tracker(obj, ANIM_LAYER_MAIN);
    if (main && (rd8(main + ANIM_TRACKER_FLAGS) & 1)) {
        b->mains++;
        b->last_player = player;
        bb_call_opd(rd32(rd32(model) + ANIM_SET_PLAYING), model, obj, ANIM_LAYER_MAIN, 0, 0, 0);
    }
    if (frame % SEAT_BODY_LOOK_EVERY)
        return;
    u32 common = rd32(SEAT_COMMON_PTR), flags = SEAT_FLAG_VISIBLE, id = rd8(client + SEAT_CLIENT_ID) & 31;
    if (!common || bb_call_opd(rd32(rd32(common) + SEAT_COMMON_GET_FLAGS), common, obj, 0, (u32)&flags, 0, 0) != 0)
        return;
    int hidden = !(flags & SEAT_FLAG_VISIBLE);
    if (hidden && b->hidden_before[id]) { /* twice running: not a moment of the game's own in between */
        b->last_player = player;
        b->last_flags = flags;
        if (rd32(player + SEAT_PLAYER_SPECTATING)) {
            b->spectators++;
            bb_call(SEAT_SET_SPECTATOR, player, 0, 1, 0, 0, 0);
        } else {
            b->hidden++;
            bb_call_opd(rd32(rd32(player) + SEAT_PLAYER_HIDE), player, 0, 0, 0, 0, 0);
        }
        hidden = 0;
    }
    b->hidden_before[id] = (u8)hidden;
}
#endif

void seat_tick(u32 frame)
{
    u32 sm = server_mgr();
    if (!sm)
        return;
    u32 head = sm + SEAT_SM_CLIENTS;
    u32 node = rd32(head + 4);
    for (int i = 0; node && node != head && i < CLIENT_LIST_MAX; i++, node = rd32(node + 4)) {
        u32 c = rd32(node + 8);
        if (!c || !is_seat(c))
            continue;
        u32 gcd = game_client_data(c);
        if (!gcd)
            continue;
        u32 ping = rd32(gcd + SEAT_GCD_LAST_PING), last = rd32(gcd + SEAT_GCD_LAST_UPDATE);
        if (ping && (s32)(ping - last) > 0) /* only ever forward */
            wr32(gcd + SEAT_GCD_LAST_UPDATE, ping);

        u32 machine = rd32(gcd + SEAT_GCD_STATE_MACHINE);
        if (!machine || rd32(machine + SEAT_SM_STATE) < SEAT_STATE_IN_WORLD)
            continue;
        u32 player = find_player(c);
        if (!player)
            continue;
#ifdef ANIMS
        if (rd8(gcd + SEAT_GCD_IN_WORLD) && rd8(player + SEAT_PLAYER_STATE) == SEAT_PLAYER_ALIVE)
            seat_check_body(c, player, frame);
#endif
        if (frame % SEAT_RESPAWN_EVERY)
            continue; /* joining and spawning are retried about once a second */
        if (!rd8(gcd + SEAT_GCD_IN_WORLD))
            join(c, gcd, player);
        else if (rd8(player + SEAT_PLAYER_STATE) != SEAT_PLAYER_ALIVE && game_playing())
            bb_call(SEAT_RESPAWN_REQUEST, player, 0, 0, 0, 0, 0);
    }
    recover_stuck_human(sm, frame);
}

/* Status codes of seat_move (counted by the runtime in agent_state.move_status). */
#define MV_APPLIED 0
#define MV_NOT_A_SEAT 1
#define MV_NO_PLAYER 2
#define MV_NOT_ALIVE 3

#ifdef ANIMS
/* Sets the seat's animation layers (game.json "anims") for standing still or moving, as a real client's player
 * update would: animation by name (looked up on this player's own model: indexes differ between bodies), playing,
 * looping, and the layer's weight. Only networked trackers reach clients, so the layers are those. Only a layer that differs is touched, then the object is marked changed so the
 * clients get it. */
static void seat_animate(u32 player, int moving)
{
    u32 obj = rd32(player + SEAT_PLAYER_HOBJECT);
    u32 model = rd32(ANIM_MODEL_PTR);
    if (!obj || !model)
        return;
    u32 vt = rd32(model);
    u32 name[ANIM_NAME_MAX / 4];
    u32 tracker, weight, changed = 0;
    for (u32 i = 0; anim_layer(i, moving, &tracker, name, &weight); i++) {
        u32 t = find_tracker(obj, tracker);
        if (!t)
            continue;
        u32 index = 0xffffffffu;
        if (bb_call_opd(rd32(vt + ANIM_GET_ANIM_INDEX), model, obj, (u32)name, (u32)&index, 0, 0) != 0 || index > 0xffff)
            continue;
        if (rd16(t + ANIM_TRACKER_ANIM) == index && rd32(t + ANIM_TRACKER_WEIGHT) == weight &&
            (rd8(t + ANIM_TRACKER_FLAGS) & 3) == 3)
            continue;
        wr32(t + ANIM_TRACKER_WEIGHT, weight);
        if (rd16(t + ANIM_TRACKER_ANIM) != index)
            bb_call_opd(rd32(vt + ANIM_SET_CUR_ANIM), model, obj, tracker, index, 1, 0);
        bb_call_opd(rd32(vt + ANIM_SET_LOOPING), model, obj, tracker, 1, 0, 0);
        bb_call_opd(rd32(vt + ANIM_SET_PLAYING), model, obj, tracker, 1, 0, 0);
        changed = 1;
    }
    if (changed)
        bb_call(ANIM_MARK_CHANGED, server_mgr(), obj, ANIM_MARK_ANIM, 0, 0, 0);
}
#endif

u32 seat_move(u32 seat, const u32 *pos, const u32 *rot)
{
    u32 sm = server_mgr();
    if (!sm || !seat || (seat & 3) || !is_remote_client(sm, seat) || !is_seat(seat))
        return MV_NOT_A_SEAT;
    u32 player = find_player(seat);
    if (!player)
        return MV_NO_PLAYER;
    if (rd8(player + SEAT_PLAYER_STATE) != SEAT_PLAYER_ALIVE)
        return MV_NOT_ALIVE;
    /* What the position update (0x87adf0) does with a client's position: last client position and velocity, then
     * the player's rigid body. Then the object's position and rotation, and the view rotation (as Teleport stores
     * it), so the server shows the seat where the bridge put it. */
#ifdef ANIMS
    /* Moving: the position differs from the last one placed (compared as bits; the agent has no float maths). */
    int moving = 0;
    for (int i = 0; i < 3; i++)
        moving |= rd32(player + SEAT_PLAYER_CLIENT_POS + 4 * i) != pos[i];
#endif
    for (int i = 0; i < 3; i++) {
        wr32(player + SEAT_PLAYER_CLIENT_POS + 4 * i, pos[i]);
        wr32(player + SEAT_PLAYER_CLIENT_VEL + 4 * i, 0);
    }
    bb_call(SEAT_RIGID_BODY_UPDATE, player + SEAT_PLAYER_RIGID_BODY, (u32)pos, 0, 0, 0, 0);
    u32 lt = rd32(SEAT_LTSERVER_PTR);
    u32 hobj = rd32(player + SEAT_PLAYER_HOBJECT);
    if (lt && hobj) {
        bb_call_opd(rd32(rd32(lt) + SEAT_LT_SET_OBJECT_POS), lt, hobj, (u32)pos, 0, 0, 0);
        bb_call_opd(rd32(rd32(lt) + SEAT_LT_SET_OBJECT_ROT), lt, hobj, (u32)rot, 0, 0, 0);
    }
    for (int i = 0; i < 4; i++) {
        wr32(player + SEAT_PLAYER_VIEW_ROT + 4 * i, rot[i]);
        wr32(player + SEAT_PLAYER_VIEW_ROT2 + 4 * i, rot[i]);
    }
#ifdef ANIMS
    seat_animate(player, moving);
#endif
    return MV_APPLIED;
}

#ifdef MESSAGES
/* Seat messages (relay type 9): the bridge writes the game's own client messages; these four give the runtime what
 * it needs from the game. Values for MSG_OP_VALUE, by index: 0 = the seat's movement code (GameClientData
 * +MSG_GCD_MOVE_CODE), which the player update's position part must repeat or the server drops it; 1 = the
 * server's clock in ms, the update's time. */
u32 seat_check(u32 seat)
{
    u32 sm = server_mgr();
    if (!sm || !seat || (seat & 3) || !is_remote_client(sm, seat) || !is_seat(seat))
        return MSG_NOT_A_SEAT;
    return MSG_OK;
}

u32 seat_model(u32 seat)
{
    u32 player = find_player(seat);
    return player ? rd32(player + SEAT_PLAYER_HOBJECT) : 0;
}

/* Where the host has the seat's body now: its engine object's position (the world readout's "pos", object +0x14). */
u32 seat_position(u32 seat, u32 *pos)
{
    u32 player = find_player(seat);
    u32 obj = player ? rd32(player + SEAT_PLAYER_HOBJECT) : 0;
    /* A range test, not obj >= 0x80000000: clang merges that with obj & 3 into one wrapping-mask rotate (build.py). */
    if ((obj & 3) || obj - 0x10000u >= 0x7fff0000u)
        return 1;
    for (int i = 0; i < 3; i++)
        pos[i] = rd32(obj + SEAT_OBJECT_POS + 4 * i);
    return 0;
}

/* Where the seat's last player update put it (player +0x1078, stored by 0x87adf0; the host's own teleports and
 * corrections, 0x861420, set it to the object's position). The object trails it: each frame 0x861ad8 pulls the object
 * toward it. A console moves its body on from here, so the mover does too. */
u32 seat_client_position(u32 seat, u32 *pos)
{
    u32 player = find_player(seat);
    if (!player || rd8(player + SEAT_PLAYER_STATE) != SEAT_PLAYER_ALIVE)
        return 1;
    for (int i = 0; i < 3; i++)
        pos[i] = rd32(player + SEAT_PLAYER_CLIENT_POS + 4 * i);
    return 0;
}

/* Puts the seat's body somewhere at once: its object too, as seat_move does. Without that the host sees an update far
 * from the object and may refuse it (0x861ad8 -> 0x861420: the client position goes back to the object's). */
void seat_place(u32 seat, const u32 *pos)
{
    u32 player = find_player(seat);
    if (!player || rd8(player + SEAT_PLAYER_STATE) != SEAT_PLAYER_ALIVE)
        return;
    for (int i = 0; i < 3; i++) {
        wr32(player + SEAT_PLAYER_CLIENT_POS + 4 * i, pos[i]);
        wr32(player + SEAT_PLAYER_CLIENT_VEL + 4 * i, 0);
    }
    bb_call(SEAT_RIGID_BODY_UPDATE, player + SEAT_PLAYER_RIGID_BODY, (u32)pos, 0, 0, 0, 0);
    u32 lt = rd32(SEAT_LTSERVER_PTR), hobj = rd32(player + SEAT_PLAYER_HOBJECT);
    if (lt && hobj)
        bb_call_opd(rd32(rd32(lt) + SEAT_LT_SET_OBJECT_POS), lt, hobj, (u32)pos, 0, 0, 0);
}

u32 seat_clock_ms(u32 seat)
{
    u32 ms = 0;
    return seat_value(seat, 1, &ms) ? 0 : ms;
}

u32 seat_value(u32 seat, u32 index, u32 *value)
{
    if (index == 0) {
        u32 gcd = game_client_data(seat);
        if (!gcd)
            return 1;
        *value = rd8(gcd + MSG_GCD_MOVE_CODE);
        return 0;
    }
    if (index == 1) {
        /* The server's millisecond clock: a player update older than player +0x1090 (set from it on a teleport or
         * respawn) is dropped, so the update carries this. */
        u32 lt = rd32(MSG_LTSERVER_PTR);
        if (!lt)
            return 1;
        *value = (u32)bb_call_opd(rd32(rd32(lt) + MSG_LT_TIME_MS), lt, 0, 0, 0, 0, 0);
        return 0;
    }
    return 1;
}

/* Client data for the struct / field operations: the host player's GameClientData (the data its own console sent in
 * its player info, e.g. its loadout at +0xa8), or the seat's own; offset and size must fit in MSG_GCD_SIZE. */
u32 seat_source(u32 seat, u32 source, u32 size)
{
    u32 offset = source & (MSG_SOURCE_SEAT - 1); /* not & ~MSG_SOURCE_SEAT: a mask with a hole compiles to an rlwinm that copies the low word into the upper half (64-bit mode), and the address faults */
    if (!size || size > MSG_GCD_SIZE || offset > MSG_GCD_SIZE - size)
        return 0;
    u32 client = seat;
    if (!(source & MSG_SOURCE_SEAT)) {
        u32 sm = server_mgr();
        client = sm ? host_client(sm) : 0;
    }
    u32 gcd = client ? game_client_data(client) : 0;
    return gcd ? gcd + offset : 0;
}

/* What a packet from the seat's client would reach: the server shell's OnMessage(shell, client, message). */
void seat_deliver(u32 seat, u32 reader)
{
    u32 shell = rd32(SEAT_SHELL_PTR);
    if (shell)
        bb_call_opd(rd32(rd32(shell) + MSG_SHELL_ON_MESSAGE), shell, seat, reader, 0, 0, 0);
}
#endif

void seat_close(const struct relay_seat_close *q, struct relay_seat_reply *r)
{
    u32 sm = server_mgr();
    u32 client = q->seat;
    r->seat = client;
    if (!sm || !client || (client & 3) || !is_remote_client(sm, client) || !is_seat(client)) {
        r->status = ST_NOT_A_SEAT;
        return;
    }
    r->detail = rd8(client + SEAT_CLIENT_ID);
    u32 machine = state_machine(client);
    if (machine) {
        set_state(machine, SEAT_STATE_ERROR);
        r->state = (u8)rd32(machine + SEAT_SM_STATE);
    }
    /* Nothing freed here: the client still lives until the engine kicks it (state Error), and its removal (0x1fcedc)
     * frees the hello itself (see seat_open). */
    if (!machine) {
        r->status = ST_NO_CLIENT_DATA;
        return;
    }
    r->status = 0;
}

#endif

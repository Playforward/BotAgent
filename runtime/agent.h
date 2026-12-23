/* BotAgent runtime: shared by every game's in-game agent.
 *
 * Built with clang for 32-bit PowerPC (big-endian), linked by tools/build.py into one position-independent
 * block of code. Rules for code in this block:
 *  - No static or global variables: all state lives in struct agent_state at AGENT_STATE, a fixed page the patch
 *    allocates. The block itself can't be written at run time.
 *  - No string literals, jump tables or floating-point constants (they would need a data section).
 *  - Game functions are called only through the thunks in runtime/thunks.s, which build the 64-bit ABI frame
 *    the game's code expects.
 *  - Addresses are below 0x80000000 (the PPU runs in 64-bit mode; never build an address with a high bit set).
 */
#ifndef BOTAGENT_AGENT_H
#define BOTAGENT_AGENT_H

typedef unsigned char u8;
typedef unsigned short u16;
typedef unsigned int u32;
typedef signed int s32;

/* Set by tools/build.py from the game's game.json and the build's command line. */
#ifndef AGENT_STATE
#error AGENT_STATE (address of the agent's state page) must be defined
#endif
#ifndef BRIDGE_IP
#error BRIDGE_IP (bridge IPv4 address as a 32-bit number) must be defined
#endif
#ifndef BRIDGE_PORT
#error BRIDGE_PORT must be defined
#endif

/* Relay protocol, agent → bridge. Big-endian. See docs/RELAY-PROTOCOL.md. */
#define RELAY_MAGIC 0x42414754u /* 'BAGT' */
#define RELAY_VERSION 2 /* 2: seat message batches (11) and acks (12); 2026-12-10 */
#define RELAY_HEARTBEAT 1
#define RELAY_WORLD 2      /* agent → bridge: one record per player */
#define RELAY_PEEK 3       /* bridge → agent: read guest memory (adapter development) */
#define RELAY_PEEK_REPLY 4 /* agent → bridge */
#define RELAY_SEAT_OPEN 5  /* bridge → agent: add a bot seat */
#define RELAY_SEAT_CLOSE 6 /* bridge → agent: remove a bot seat */
#define RELAY_SEAT_REPLY 7 /* agent → bridge: result of an open or close */
#define RELAY_SEAT_MOVES 8 /* bridge → agent: place seats (one message per tick for all seats) */
#define RELAY_SEAT_MESSAGE 9 /* bridge → agent: one game message, delivered to the server as if the seat sent it */
#define RELAY_LOG 10         /* agent → bridge: the game's own error reports (log hooks) */
#define RELAY_SEAT_BATCH 11  /* bridge → agent: several seat messages in one packet */
#define RELAY_ACK 12         /* agent → bridge: requests of reliable seat messages handled (or seen before) */

struct relay_header {
    u32 magic;
    u16 version;
    u16 type;
    u32 seq;
};

struct relay_heartbeat {
    struct relay_header h;
    u32 frame;      /* hooked frames since the agent started */
    u32 context;    /* game-specific: the object the hook received (GCI: the server shell) */
    u32 socket_err; /* last socket error, 0 if none */
};

struct relay_world {
    struct relay_header h;
    u32 frame;
    u16 count;       /* records that follow */
    u16 record_size; /* bytes per record: u32 id, then the game's fields (games/<game>/game.json "world") */
};

struct relay_peek {
    struct relay_header h;
    u32 addr;
    u16 len;
    u16 status; /* reply: 0 ok, 1 refused (address range or length) */
};

#define SEAT_NAME_MAX 32

struct relay_seat_open {
    struct relay_header h;
    u32 request;              /* echoed in the reply */
    u8 team;                  /* 255 = let the game choose */
    u8 flags;                 /* reserved, 0 */
    u16 reserved;
    u8 name[SEAT_NAME_MAX];   /* Latin-1, NUL-padded */
};

struct relay_seat_close {
    struct relay_header h;
    u32 request;
    u32 seat;                 /* seat id from the open's reply */
};

struct relay_seat_reply {
    struct relay_header h;
    u32 request;
    u32 seat;                 /* game-specific seat id (GCI: the engine Client), 0 on failure */
    u16 status;               /* 0 ok; otherwise the game's step that failed; 0xffff: no seat support */
    u8 op;                    /* RELAY_SEAT_OPEN or RELAY_SEAT_CLOSE */
    u8 state;                 /* game-specific connection state after the call */
    u32 detail;               /* game-specific (GCI: the engine client id) */
};

struct relay_seat_moves {
    struct relay_header h;
    u16 count;    /* records that follow */
    u16 reserved; /* 0 */
};

/* Floats travel as their raw IEEE bits (u32): the agent copies them and never does float arithmetic. */
struct relay_seat_move {
    u32 seat;    /* from the seat open's reply */
    u32 pos[3];  /* f32 x, y, z in game units */
    u32 rot[4];  /* f32 quaternion x, y, z, w */
};

/* Seat message: the agent builds a game message from these operations with the engine's own message writer, then
 * hands it to the game's server as a message from the seat's client (games/<game>: seat_deliver). Each operation
 * starts on a 4-byte boundary. On failure the agent answers with a seat reply (op RELAY_SEAT_MESSAGE): status
 * MSG_* and detail = index of the failing operation. */
struct seat_message_body {
    u32 request;
    u32 seat;
    u16 ops;   /* operations that follow */
    u16 flags; /* MSG_FLAG_* */
};

struct relay_seat_message {
    struct relay_header h;
    struct seat_message_body b;
};

#define MSG_FLAG_RELIABLE 1 /* answer with an ack (RELAY_ACK), and run a repeat of a request seen lately only once */

/* Seat message batch: count entries, each u16 length (of the body and its ops), u16 0, then a seat_message_body and
 * its operations, padded to 4. The whole packet fits the agent's rx buffer. */
struct relay_seat_batch {
    struct relay_header h;
    u16 count;
    u16 reserved;
};

/* Ack: count request ids (u32) follow. */
struct relay_ack {
    struct relay_header h;
    u16 count;
    u16 reserved;
};

#define SEEN_MAX 64 /* reliable requests remembered, so a resend is not run twice */
#define ACK_MAX 64  /* acks gathered in a frame before they are sent */

#define MSG_OP_BITS 1  /* u8 op, u8 n (1-32), u16 0, u32 value */
#define MSG_OP_DATA 2  /* u8 op, u8 0, u16 bits, then the bytes, padded to 4 */
#define MSG_OP_WRITE 3 /* u8 op, u8 writer method index (game.json "messages" writer_methods), u16 0, 16 bytes */
#define MSG_OP_ANIM 4  /* u8 op, u8 n, u16 0, then a NUL-ended animation name padded to 4: its index on the seat's model */
#define MSG_OP_VALUE 5 /* u8 op, u8 n, u16 value index (game-specific: seat_value) */
/* Game data already in the host, written by the game's own code, so the bridge needs no knowledge of its format.
 * Source (u16): bit 15 set = the seat's own client data, clear = the host player's; low 15 bits = offset into it
 * (game-specific: seat_source checks it). */
#define MSG_OP_STRUCT 6 /* u8 op, u8 serializer index (game.json "messages" serializers), u16 source */
#define MSG_OP_FIELD 7  /* u8 op, u8 n (1-32), u16 source: the field's low n bits (u8 if n <= 8, u16 if <= 16, else u32) */
#define MSG_OP_TEXT 8   /* u8 op, u8 writer method index, u16 bytes (<= MSG_TEXT_MAX; the agent ends it), the text padded to 4 */
/* Bytes into the seat's own client data (source bit 15 must be set: never the host player's), before the operations
 * after it serialize them (approved 2026-12-15: a bot's own loadout grid). u8 op, u8 0, u16 source, u16 bytes
 * (1-MSG_SET_MAX), u16 0, then the bytes padded to 4. Writes nothing to the message. */
#define MSG_OP_SET 9
#define MSG_SET_MAX 64
/* The host-physics mover (added 2026-12-17; runtime/mover.c, docs/P2P-BOT-PLAYBOOK.md step 7). u8 op, u8 flags
 * (MOVE_*), u16 0, then 7 f32 as raw bits: fallback position x, y, z, velocity x, y, z (game units/s: what the bot
 * wants), dt (s). Writes position and velocity (raw, 96 bits each): with the game's "mover", moved from where the host
 * has the seat's body against the host's own physics world; without it (or no world yet), the fallback position and
 * the velocity as sent. With MOVE_GROUND_BIT, then one bit: on the ground. */
#define MSG_OP_MOVE 10
#define MOVE_AIRBORNE 1   /* in a flight the bridge runs (a jump, a launch): its vertical speed stands */
#define MOVE_GROUND_BIT 2 /* write the on-ground bit after the velocity */
#define MOVE_CROUCHED 4   /* the crouched body's height */
#define MOVE_PLACE 8      /* put the body at the fallback position (a put-back, a teleport), standing; added 2026-12-17 */
#define MSG_SOURCE_SEAT 0x8000u
#define MSG_TEXT_MAX 256

#define MSG_OK 0
#define MSG_NOT_A_SEAT 1
#define MSG_NO_MESSAGE 2 /* the engine could not create a message */
#define MSG_BAD_OP 3
#define MSG_NO_ANIM 4
#define MSG_NO_VALUE 5
#define MSG_NO_SOURCE 6 /* no client data, or the offset is outside it */
#define MSG_NO_SUPPORT 0xffff

/* Log: the game's error reports, as the hooks caught them (formatted at the call, while its pointers are valid). */
struct relay_log {
    struct relay_header h;
    u16 count;   /* reports that follow */
    u16 dropped; /* reports lost since the last message (the ring was full) */
};

struct relay_log_entry {
    u8 source;   /* index of the hook in game.json "log" hooks */
    u8 reserved;
    u16 len;     /* text bytes; the text follows, padded to 4 */
    u32 caller;  /* the hooked function's return address */
    u32 frame;   /* agent frame when it was caught */
};

#define LOG_SLOTS 32
#define LOG_TEXT 116
#define LOG_THROTTLE 64     /* caller buckets */
#define LOG_QUIET_FRAMES 60 /* a caller reports at most once in this many frames */

struct log_slot {
    u32 ready;   /* written last by the hook, cleared by the drain */
    u8 source;
    u8 reserved;
    u16 len;
    u32 caller;
    u32 frame;
    char text[LOG_TEXT];
};

/* PS3 sys_net sockaddr_in (BSD layout with a length byte). */
struct ps3_sockaddr_in {
    u8 sin_len;
    u8 sin_family;
    u16 sin_port;
    u32 sin_addr;
    u8 sin_zero[8];
};

#define AGENT_STATE_MAGIC 0x42414731u /* 'BAG1' */

#define WORLD_MESSAGE_MAX 2580 /* tools/build.py WORLD_MTU and its header: over one Ethernet frame, IP splits it */
#define MOVER_SEATS 24
#define MOVER_CONSTANTS 24 /* 16 until 2026-12-22: tools/moverwatch.py finds the fields after it by this */
/* One bot's mover state: vertical speed (f32 bits), on the ground, where the last step put it (f32 bits). */
struct mover_seat {
    u32 seat;
    u32 frame;   /* agent frame of its last step */
    u32 steps;
    u32 blocked; /* steps a wall cut short */
    u32 vy;
    u32 ground;
    u32 last[3];
};

struct agent_state {
    u32 magic;    /* AGENT_STATE_MAGIC once initialised */
    s32 sock;     /* UDP socket, or negative */
    u32 frame;
    u32 seq;
    u32 next_heartbeat;
    u32 socket_err;
    struct ps3_sockaddr_in bridge;
    struct ps3_sockaddr_in from; /* recvfrom's source address */
    u32 fromlen;
    u32 one;                     /* setsockopt value */
    u32 next_world;
    u32 move_status[8]; /* seat moves by the game's status (0 = applied); read with peek at AGENT_STATE + 0x44 */
    u32 log_entry;      /* +0x64: address of log_stub_entry, for the log hook blocks (0 until the agent runs) */
    u32 log_head;       /* reports written by the hooks */
    u32 log_tail;       /* reports sent */
    u32 log_dropped;
    u32 message_status[8]; /* seat messages by status (MSG_*) */
    u8 rx[1024];
    u8 buf[1536];
    struct log_slot log[LOG_SLOTS];
    u32 log_caller[LOG_THROTTLE]; /* per-caller throttle: last caller in each bucket and the frame it reported */
    u32 log_frame[LOG_THROTTLE];
    u32 log_quiet;                /* reports held back by the throttle since the last message */
    u32 seen[SEEN_MAX];           /* reliable seat message requests handled lately (ring) */
    u32 seen_next;
    u32 acks[ACK_MAX];            /* this frame's acks, sent at the end of the poll */
    u32 ack_count;
    u32 batches;                  /* batch packets read */
    u32 repeats;                  /* reliable requests seen before (acked again, not run) */
    u32 human_dying_player;       /* CPlayerObj* of host player stuck in state 3 (PS_DYING) */
    u32 human_dying_since;        /* frame when it was first observed in state 3 */
    /* The mover (runtime/mover.c). Kept last so every offset above stays as tools and docs know it. */
    struct mover_seat mover[MOVER_SEATS];
    u32 mover_k[MOVER_CONSTANTS]; /* constants as raw f32 bits (mover_init) */
    u32 mover_world;        /* the host's physics world this frame, 0 if not found */
    u32 mover_world_frame;
    u32 mover_frame_rays;   /* rays this frame (at most MOVER_MAX_RAYS, then fallbacks) */
    u32 mover_moves;        /* steps moved by the mover */
    u32 mover_fallbacks;    /* steps that wrote the bridge's fallback (no world, no body, too many rays) */
    u32 mover_rays;
    u32 mover_hits;
    u32 mover_places;       /* steps that placed the body at the fallback (MOVE_PLACE) */
    u32 mover_in[12] __attribute__((aligned(16)));  /* ray cast input (vectors want 16-byte alignment) */
    u32 mover_out[20] __attribute__((aligned(16))); /* ray cast output */
    /* Added 2026-12-22, by the index of mover[]: the server clock (ms) of the seat's last step, and the velocity it
     * was given then (f32 bits), repeated when a second update arrives in the same server frame. */
    u32 mover_ms[MOVER_SEATS];
    u32 mover_vel[MOVER_SEATS][3];
    u32 mover_undone;       /* steps whose way across a last ray found blocked, so the body stayed */
    u32 mover_same_frame;   /* updates that came with no server time since the last one (no move, same velocity) */
    u8 world_buf[WORLD_MESSAGE_MAX] __attribute__((aligned(4))); /* the world message, built apart from buf: it can be larger */
};
/* What seat_check_body (games/gci/seat.c) found wrong with living bots' bodies and put right. At a fixed offset of the
 * state page, apart from agent_state, so the bridge can read it (game.json bridge "body_check") whatever else changes. */
#define BODY_CHECK_OFFSET 0xf000
#define BODY_CHECK_MAGIC 0x42434b31u /* 'BCK1' */
struct body_check {
    u32 magic;
    u32 checks;        /* living bots looked at */
    u32 weights;       /* networked animation layers whose blend weight was not 1 (0: the bind pose shows, a T-pose) */
    u32 mains;         /* a full-body animation (a death) still playing on the main tracker */
    u32 spectators;    /* alive, but still in spectator mode */
    u32 hidden;        /* alive, but not drawn */
    u32 no_layer;      /* a networked layer missing from the model */
    u32 last_player;   /* the last body put right, its layer's weight (f32 bits) and its object flags then */
    u32 last_weight;
    u32 last_flags;
    u8 hidden_before[32]; /* by engine client id: not drawn at the last look either */
};
#define BODY_CHECK ((struct body_check *)(AGENT_STATE + BODY_CHECK_OFFSET))
_Static_assert(sizeof(struct agent_state) <= BODY_CHECK_OFFSET, "agent_state runs into the body check block");

#define AGENT_LOG_ENTRY_OFFSET 0x64 /* tools/build.py writes it into the log hook blocks */

#define STATE ((struct agent_state *)AGENT_STATE)

/* Thunks (runtime/thunks.s): call game code at `code` with up to six arguments, in a 64-bit ABI frame.
 * bb_call: code is a plain entry point that uses the caller's TOC (import stubs, or game functions).
 * bb_call_opd: code is the address of an OPD descriptor (entry, TOC). */
s32 bb_call(u32 code, u32 a0, u32 a1, u32 a2, u32 a3, u32 a4, u32 a5);
s32 bb_call_opd(u32 opd, u32 a0, u32 a1, u32 a2, u32 a3, u32 a4, u32 a5);

/* Per-game imports: addresses of the game's import stubs, passed as -DIMPORT_<name>=0x... by tools/build.py
 * from games/<game>/game.json. */
#if !defined(IMPORT_socket) || !defined(IMPORT_sendto) || !defined(IMPORT_recvfrom) || !defined(IMPORT_setsockopt)
#error IMPORT_socket, IMPORT_sendto, IMPORT_recvfrom and IMPORT_setsockopt must be defined
#endif

/* Generated by tools/build.py from game.json "world" (see world_gen.h in the build's work directory):
 * WORLD_BEGIN / WORLD_END: addresses of the player list's begin and end pointers (a vector of u32 object pointers);
 * WORLD_FIELDS_SIZE: bytes of fields per record after the u32 id; WORLD_MAX: records per message;
 * WORLD_EVERY: send every N frames; world_read_fields(obj, out): fill one record's fields.
 * Without "world" in game.json, WORLD_BEGIN is undefined and no world messages are sent. */
#ifdef WORLD_BEGIN
void world_read_fields(u32 obj, u8 *out);
#endif

/* Called once per hooked frame by the hook entry, with the hooked function's first argument. */
void agent_tick(u32 context);

/* Bot seats, provided by the game's own C file in games/<game> when game.json has "seats"; tools/build.py then
 * defines SEATS and the SEAT_* values. Called from the server frame. They fill r's request-independent fields
 * (seat, status, state, detail). */
#ifdef SEATS
void seat_open(const struct relay_seat_open *q, struct relay_seat_reply *r);
void seat_close(const struct relay_seat_close *q, struct relay_seat_reply *r);
void seat_tick(u32 frame); /* once per server frame: whatever the game needs to keep its seats playing */
u32 seat_move(u32 seat, const u32 *pos, const u32 *rot); /* place a seat's player; returns a game status, 0 = applied */
/* Seat messages: is seat a bot seat (0 = yes, else MSG_*); the seat's model instance (for animation names) and
 * game values (MSG_OP_VALUE); deliver a finished message reader to the server as if the seat's client sent it. */
u32 seat_check(u32 seat);
u32 seat_model(u32 seat);
u32 seat_value(u32 seat, u32 index, u32 *value);
/* Address of source (MSG_OP_STRUCT / MSG_OP_FIELD) for size bytes, or 0 if there is none or it doesn't fit. */
u32 seat_source(u32 seat, u32 source, u32 size);
void seat_deliver(u32 seat, u32 reader);
/* For the mover (f32 bits, game units; 0 = ok). seat_position: the seat's body where the host shows it now, which
 * trails its last update. seat_client_position: where its last update put it (what a console's own body is at), which
 * the host also sets when it moves the player itself. seat_place: puts the body there at once, so the host does not
 * refuse the update that follows as too far off. seat_clock_ms: the server's clock, 0 if not known. */
u32 seat_position(u32 seat, u32 *pos);
u32 seat_client_position(u32 seat, u32 *pos);
void seat_place(u32 seat, const u32 *pos);
u32 seat_clock_ms(u32 seat);
#endif
#ifdef MOVER
/* runtime/mover.c, from game.json "mover". mover_step: in = fallback position, velocity, dt (raw f32 bits); out =
 * position, velocity; returns 1 when the body ends on the ground. */
void mover_init(void);
u32 mover_step(u32 seat, const u32 *in, u32 flags, u32 *out);
#endif
#ifdef ANIMS
/* Generated by tools/build.py from game.json "anims" layers: layer i's tracker, and its animation name (NUL-ended,
 * into a word-aligned buffer of ANIM_NAME_MAX bytes) and weight (f32 bits) when standing still or moving; 0 past the
 * last layer. */
u32 anim_layer(u32 i, u32 moving, u32 *tracker, u32 *name, u32 *weight);
#endif

#ifdef LOG_HOOKS
/* Called by log_stub_entry (runtime/thunks.s) from any thread: source = hook index, caller = the hooked function's
 * return address, regs = its r3..r10 as saved 64-bit words. */
void log_hook(u32 source, u32 caller, const u32 *regs);
u32 log_entry_addr(void); /* address of log_stub_entry */
u32 log_format_reg(u32 source); /* generated: which argument register (0 = r3) holds hook source's format; 8+ = none */
void log_drain(void);     /* from the server frame: send what the hooks caught */
#endif
#ifdef MESSAGES
/* Generated from game.json "messages" writer_methods: vtable offset of writer method i, 0 if none. */
u32 msg_writer_method(u32 i);
/* Generated from game.json "messages" serializers: serializer i's code address, how it is called (*method = 1: a
 * writer method, called (writer, data); 0: a game function, called (data, writer)) and the bytes it reads; 0 if
 * none. */
u32 msg_serializer(u32 i, u32 *method, u32 *size);
#endif
void send_buf(u32 len);
void header(struct relay_header *h, u16 type);

void *memset(void *d, int c, unsigned long n);
void *memcpy(void *d, const void *s, unsigned long n);

#endif

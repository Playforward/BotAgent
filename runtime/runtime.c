/* BotAgent runtime: heartbeat, world readout, memory peek and bot seats, run from the host's server frame. */
#include "agent.h"

#define PS3_AF_INET 2
#define PS3_SOCK_DGRAM 2
#define PS3_SOL_SOCKET 0xffff
#define PS3_SO_NBIO 0x1100
#define HEARTBEAT_EVERY 30 /* frames */
#define RX_PER_FRAME 24    /* packets read from the bridge per frame at most (seat messages come batched: many per packet) */
#define PEEK_MAX 1024
#define GUEST_LOW 0x10000u /* peek refuses addresses outside [GUEST_LOW, GUEST_HIGH) */
#define GUEST_HIGH 0x80000000u

void *memset(void *d, int c, unsigned long n)
{
    u8 *p = d;
    while (n--)
        *p++ = (u8)c;
    return d;
}

void *memcpy(void *d, const void *s, unsigned long n)
{
    u8 *p = d;
    const u8 *q = s;
    while (n--)
        *p++ = *q++;
    return d;
}

static void init(void)
{
    struct agent_state *s = STATE;
    memset(s, 0, sizeof *s);
    memset(BODY_CHECK, 0, sizeof *BODY_CHECK);
    BODY_CHECK->magic = BODY_CHECK_MAGIC;
    s->sock = bb_call(IMPORT_socket, PS3_AF_INET, PS3_SOCK_DGRAM, 0, 0, 0, 0);
    if (s->sock < 0) {
        s->socket_err = (u32)s->sock;
    } else {
        /* Non-blocking, so reading the bridge's requests never stalls the server frame. */
        s->one = 1;
        s32 r = bb_call(IMPORT_setsockopt, (u32)s->sock, PS3_SOL_SOCKET, PS3_SO_NBIO, (u32)&s->one, 4, 0);
        if (r < 0)
            s->socket_err = (u32)r;
    }
    s->bridge.sin_len = sizeof s->bridge;
    s->bridge.sin_family = PS3_AF_INET;
    s->bridge.sin_port = BRIDGE_PORT;
    s->bridge.sin_addr = BRIDGE_IP;
    s->magic = AGENT_STATE_MAGIC;
#ifdef MOVER
    mover_init();
#endif
#ifdef LOG_HOOKS
    /* The engine only calls its (compiled-out) log function above this level; raise it so the hooks see reports. */
    if (*(volatile u32 *)LOG_LEVEL_PTR < LOG_LEVEL)
        *(volatile u32 *)LOG_LEVEL_PTR = LOG_LEVEL;
    s->log_entry = log_entry_addr();
#endif
}

void header(struct relay_header *h, u16 type)
{
    struct agent_state *s = STATE;
    h->magic = RELAY_MAGIC;
    h->version = RELAY_VERSION;
    h->type = type;
    h->seq = s->seq++;
}

static void send_from(const u8 *data, u32 len)
{
    struct agent_state *s = STATE;
    s32 r = bb_call(IMPORT_sendto, (u32)s->sock, (u32)data, len, 0, (u32)&s->bridge, sizeof s->bridge);
    s->socket_err = r < 0 ? (u32)r : 0;
}

void send_buf(u32 len) { send_from(STATE->buf, len); }

static void send_heartbeat(u32 context)
{
    struct agent_state *s = STATE;
    struct relay_heartbeat *m = (struct relay_heartbeat *)s->buf;
    header(&m->h, RELAY_HEARTBEAT);
    m->frame = s->frame;
    m->context = context;
    m->socket_err = s->socket_err;
    send_buf(sizeof *m);
}

#ifdef WORLD_BEGIN
/* One record per entry of the game's player list: u32 id (the object's address), then the game's fields. The living come
 * first, so that dead bodies left in the list never push one out of a full message. */
static void send_world(void)
{
    struct agent_state *s = STATE;
    struct relay_world *m = (struct relay_world *)s->world_buf;
    u32 begin = *(volatile u32 *)WORLD_BEGIN;
    u32 end = *(volatile u32 *)WORLD_END;
    u32 n = 0;
    u8 *out = s->world_buf + sizeof *m;
    for (int pass = 0; pass < 2; pass++) {
        if (begin && end > begin && !((end - begin) & 3)) {
            for (u32 p = begin; p < end && n < WORLD_MAX; p += 4) {
                u32 obj = *(volatile u32 *)p;
                if (!obj || (obj & 3))
                    continue;
                *(u32 *)out = obj;
                world_read_fields(obj, out + 4);
                if ((out[WORLD_STATE_AT] == WORLD_ALIVE) == pass)
                    continue;
                out += 4 + WORLD_FIELDS_SIZE;
                n++;
            }
        }
    }
    header(&m->h, RELAY_WORLD);
    m->frame = s->frame;
    m->count = (u16)n;
    m->record_size = 4 + WORLD_FIELDS_SIZE;
    send_from(s->world_buf, (u32)(out - s->world_buf));
}
#endif

static void handle_peek(const struct relay_peek *q)
{
    struct agent_state *s = STATE;
    struct relay_peek *m = (struct relay_peek *)s->buf;
    u32 addr = q->addr, len = q->len;
    header(&m->h, RELAY_PEEK_REPLY);
    m->addr = addr;
    m->len = (u16)len;
    m->status = 0;
    if (len > PEEK_MAX || addr < GUEST_LOW || addr >= GUEST_HIGH || len > GUEST_HIGH - addr) {
        m->status = 1;
        m->len = 0;
        len = 0;
    }
    memcpy(s->buf + sizeof *m, (const void *)addr, len);
    send_buf(sizeof *m + len);
}

/* Seat open/close: the game's code does the work (a C file in games/<game>); the runtime only routes and replies. */
static void handle_seat(const struct relay_header *q, u16 op)
{
    struct agent_state *s = STATE;
    struct relay_seat_reply *m = (struct relay_seat_reply *)s->buf;
    memset(m, 0, sizeof *m);
    m->request = ((const struct relay_seat_close *)q)->request; /* same offset in open and close */
    m->op = (u8)op;
    m->status = 0xffff;
#ifdef SEATS
    if (op == RELAY_SEAT_OPEN)
        seat_open((const struct relay_seat_open *)q, m);
    else
        seat_close((const struct relay_seat_close *)q, m);
#endif
    header(&m->h, RELAY_SEAT_REPLY);
    send_buf(sizeof *m);
}

/* Seat moves: applied at once, no reply (they come every tick; the world messages show the result). */
static void handle_moves(const struct relay_seat_moves *q, s32 len)
{
#ifdef SEATS
    u32 n = q->count;
    u32 room = ((u32)len - sizeof *q) / sizeof(struct relay_seat_move);
    if (n > room)
        n = room;
    const struct relay_seat_move *m = (const struct relay_seat_move *)(q + 1);
    struct agent_state *s = STATE;
    for (u32 i = 0; i < n; i++) {
        u32 st = seat_move(m[i].seat, m[i].pos, m[i].rot);
        s->move_status[st < 8 ? st : 7]++;
    }
#else
    (void)q;
    (void)len;
#endif
}

#ifdef MESSAGES
/* Seat message: build a game message with the engine's writer from the bridge's operations, then hand it to the
 * server as if the seat's client sent it. Answers only on failure. */
static u32 run_ops(u32 seat, u32 writer, const u8 *p, const u8 *end, u32 ops, u32 *failed)
{
    u32 wvt = *(volatile u32 *)writer;
    for (u32 i = 0; i < ops; i++) {
        *failed = i;
        if (p + 4 > end)
            return MSG_BAD_OP;
        u8 op = p[0], n = p[1];
        u16 arg = (u16)(p[2] << 8 | p[3]);
        if (op == MSG_OP_BITS) {
            if (p + 8 > end || n < 1 || n > 32)
                return MSG_BAD_OP;
            bb_call_opd(*(volatile u32 *)(wvt + MSG_WRITE_BITS), writer, *(const u32 *)(p + 4), n, 0, 0, 0);
            p += 8;
        } else if (op == MSG_OP_DATA) {
            u32 bytes = ((u32)arg + 7) / 8;
            if (p + 4 + bytes > end)
                return MSG_BAD_OP;
            bb_call_opd(*(volatile u32 *)(wvt + MSG_WRITE_DATA), writer, (u32)(p + 4), arg, 0, 0, 0);
            p += 4 + ((bytes + 3) & ~3u);
        } else if (op == MSG_OP_WRITE) {
            u32 method = msg_writer_method(n);
            if (!method || p + 20 > end)
                return MSG_BAD_OP;
            u32 tmp[4];
            memcpy(tmp, p + 4, 16);
            bb_call_opd(*(volatile u32 *)(wvt + method), writer, (u32)tmp, 0, 0, 0, 0);
            p += 20;
        } else if (op == MSG_OP_ANIM) {
            const u8 *name = p + 4;
            u32 len = 0;
            while (name + len < end && name[len])
                len++;
            if (name + len >= end || n < 1 || n > 32)
                return MSG_BAD_OP;
            u32 name_buf[16];
            if (len >= sizeof name_buf)
                return MSG_BAD_OP;
            memcpy(name_buf, name, len + 1);
            u32 obj = seat_model(seat), index = 0xffffffffu;
            u32 model = *(volatile u32 *)MSG_MODEL_PTR;
            if (!obj || !model ||
                bb_call_opd(*(volatile u32 *)(*(volatile u32 *)model + MSG_GET_ANIM_INDEX), model, obj, (u32)name_buf,
                            (u32)&index, 0, 0) != 0)
                return MSG_NO_ANIM;
            bb_call_opd(*(volatile u32 *)(wvt + MSG_WRITE_BITS), writer, index, n, 0, 0, 0);
            p += 4 + ((len + 1 + 3) & ~3u);
        } else if (op == MSG_OP_VALUE) {
            u32 v;
            if (n < 1 || n > 32 || seat_value(seat, arg, &v))
                return MSG_NO_VALUE;
            bb_call_opd(*(volatile u32 *)(wvt + MSG_WRITE_BITS), writer, v, n, 0, 0, 0);
            p += 4;
        } else if (op == MSG_OP_STRUCT) {
            u32 method = 0, size = 0, fn = msg_serializer(n, &method, &size);
            if (!fn)
                return MSG_BAD_OP;
            u32 data = seat_source(seat, arg, size);
            if (!data)
                return MSG_NO_SOURCE;
            if (method)
                bb_call_opd(*(volatile u32 *)(wvt + fn), writer, data, 0, 0, 0, 0);
            else
                bb_call(fn, data, writer, 0, 0, 0, 0);
            p += 4;
        } else if (op == MSG_OP_FIELD) {
            if (n < 1 || n > 32)
                return MSG_BAD_OP;
            u32 size = n <= 8 ? 1 : n <= 16 ? 2 : 4, a = seat_source(seat, arg, size), v;
            if (!a || (a & (size - 1)))
                return MSG_NO_SOURCE;
            v = size == 1 ? *(volatile u8 *)a : size == 2 ? *(volatile u16 *)a : *(volatile u32 *)a;
            if (n < 32)
                v &= (1u << n) - 1;
            bb_call_opd(*(volatile u32 *)(wvt + MSG_WRITE_BITS), writer, v, n, 0, 0, 0);
            p += 4;
        } else if (op == MSG_OP_TEXT) {
            u32 method = msg_writer_method(n), padded = ((u32)arg + 3) & ~3u;
            u32 text[MSG_TEXT_MAX / 4 + 1]; /* a zero word after the longest text: always ended, 8- or 16-bit */
            if (!method || arg < 1 || arg > MSG_TEXT_MAX || p + 4 + padded > end)
                return MSG_BAD_OP;
            memset(text, 0, sizeof text);
            memcpy(text, p + 4, arg);
            bb_call_opd(*(volatile u32 *)(wvt + method), writer, (u32)text, 0, 0, 0, 0);
            p += 4 + padded;
        } else if (op == MSG_OP_SET) {
            u32 bytes = p + 8 <= end ? (u32)(p[4] << 8 | p[5]) : 0, padded = (bytes + 3) & ~3u;
            if (bytes < 1 || bytes > MSG_SET_MAX || p + 8 + padded > end)
                return MSG_BAD_OP;
            u32 a = (arg & MSG_SOURCE_SEAT) ? seat_source(seat, arg, bytes) : 0;
            if (!a)
                return MSG_NO_SOURCE;
            memcpy((void *)a, p + 8, bytes);
            p += 8 + padded;
        } else if (op == MSG_OP_MOVE) {
            u32 in[7], out[6], ground;
            if (p + 32 > end)
                return MSG_BAD_OP;
            memcpy(in, p + 4, 28);
#ifdef MOVER
            ground = mover_step(seat, in, n, out);
#else
            memcpy(out, in, 24); /* no mover: the fallback, as a plain position (a MOVE_PLACE is the same) */
            ground = (n & MOVE_AIRBORNE) ? 0 : 1;
#endif
            bb_call_opd(*(volatile u32 *)(wvt + MSG_WRITE_DATA), writer, (u32)out, 96, 0, 0, 0);
            bb_call_opd(*(volatile u32 *)(wvt + MSG_WRITE_DATA), writer, (u32)(out + 3), 96, 0, 0, 0);
            if (n & MOVE_GROUND_BIT)
                bb_call_opd(*(volatile u32 *)(wvt + MSG_WRITE_BITS), writer, ground, 1, 0, 0, 0);
            p += 32;
        } else {
            return MSG_BAD_OP;
        }
    }
    return MSG_OK;
}

/* Whether a reliable request was handled lately (then it is only acked again); otherwise remembers it. */
static int seen_before(u32 request)
{
    struct agent_state *s = STATE;
    for (u32 i = 0; i < SEEN_MAX; i++)
        if (s->seen[i] == request && request != 0)
            return 1;
    s->seen[s->seen_next] = request;
    s->seen_next = (s->seen_next + 1) % SEEN_MAX;
    return 0;
}

static void ack(u32 request)
{
    struct agent_state *s = STATE;
    if (s->ack_count < ACK_MAX)
        s->acks[s->ack_count++] = request;
}

static void send_acks(void)
{
    struct agent_state *s = STATE;
    if (!s->ack_count)
        return;
    struct relay_ack *m = (struct relay_ack *)s->buf;
    header(&m->h, RELAY_ACK);
    m->count = (u16)s->ack_count;
    m->reserved = 0;
    memcpy(s->buf + sizeof *m, s->acks, s->ack_count * 4);
    send_buf(sizeof *m + s->ack_count * 4);
    s->ack_count = 0;
}

/* One seat message (alone, or an entry of a batch): its body, and the end of its operations. */
static void handle_seat_message(const struct seat_message_body *q, const u8 *end)
{
    struct agent_state *s = STATE;
    if (q->flags & MSG_FLAG_RELIABLE) {
        ack(q->request);
        if (seen_before(q->request)) {
            s->repeats++;
            return;
        }
    }
    u32 failed = 0, status = seat_check(q->seat);
    if (status == MSG_OK) {
        u32 common = *(volatile u32 *)MSG_COMMON_PTR, writer = 0;
        if (!common ||
            bb_call_opd(*(volatile u32 *)(*(volatile u32 *)common + MSG_CREATE), common, (u32)&writer, 0, 0, 0, 0) != 0 ||
            !writer) {
            status = MSG_NO_MESSAGE;
        } else {
            u32 wvt = *(volatile u32 *)writer;
            bb_call_opd(*(volatile u32 *)(wvt + MSG_ADD_REF), writer, 0, 0, 0, 0, 0);
            status = run_ops(q->seat, writer, (const u8 *)(q + 1), end, q->ops, &failed);
            if (status == MSG_OK) {
                u32 reader = (u32)bb_call_opd(*(volatile u32 *)(wvt + MSG_READ), writer, 0, 0, 0, 0, 0);
                if (reader) {
                    u32 rvt = *(volatile u32 *)reader;
                    bb_call_opd(*(volatile u32 *)(rvt + MSG_ADD_REF), reader, 0, 0, 0, 0, 0);
                    seat_deliver(q->seat, reader);
                    bb_call_opd(*(volatile u32 *)(rvt + MSG_RELEASE), reader, 0, 0, 0, 0, 0);
                } else {
                    status = MSG_NO_MESSAGE;
                }
            }
            bb_call_opd(*(volatile u32 *)(wvt + MSG_RELEASE), writer, 0, 0, 0, 0, 0);
        }
    }
    s->message_status[status < 8 ? status : 7]++;
    if (status == MSG_OK)
        return;
    struct relay_seat_reply *m = (struct relay_seat_reply *)s->buf;
    memset(m, 0, sizeof *m);
    m->request = q->request;
    m->seat = q->seat;
    m->status = (u16)status;
    m->op = RELAY_SEAT_MESSAGE;
    m->detail = failed;
    header(&m->h, RELAY_SEAT_REPLY);
    send_buf(sizeof *m);
}

/* A batch: each entry is a seat message body with its length in front. */
static void handle_seat_batch(const struct relay_seat_batch *q, s32 len)
{
    struct agent_state *s = STATE;
    const u8 *p = (const u8 *)(q + 1), *end = s->rx + len;
    s->batches++;
    for (u32 i = 0; i < q->count; i++) {
        if (p + 4 > end)
            return;
        u32 n = (u32)(p[0] << 8 | p[1]);
        const u8 *body = p + 4;
        if (n < sizeof(struct seat_message_body) || body + n > end)
            return;
        handle_seat_message((const struct seat_message_body *)body, body + n);
        p = body + ((n + 3) & ~3u);
    }
}
#endif

/* Requests from the bridge. Only packets from the bridge's address are read. */
static void poll_bridge(void)
{
    struct agent_state *s = STATE;
    for (int i = 0; i < RX_PER_FRAME; i++) {
        s->fromlen = sizeof s->from;
        s32 r = bb_call(IMPORT_recvfrom, (u32)s->sock, (u32)s->rx, sizeof s->rx, 0, (u32)&s->from, (u32)&s->fromlen);
        if (r < (s32)sizeof(struct relay_header))
            return; /* nothing waiting (or an error) */
        const struct relay_header *h = (const struct relay_header *)s->rx;
        if (s->from.sin_addr != BRIDGE_IP || h->magic != RELAY_MAGIC || h->version != RELAY_VERSION)
            continue;
        if (h->type == RELAY_PEEK && r >= (s32)sizeof(struct relay_peek))
            handle_peek((const struct relay_peek *)s->rx);
        else if (h->type == RELAY_SEAT_OPEN && r >= (s32)sizeof(struct relay_seat_open))
            handle_seat(h, RELAY_SEAT_OPEN);
        else if (h->type == RELAY_SEAT_CLOSE && r >= (s32)sizeof(struct relay_seat_close))
            handle_seat(h, RELAY_SEAT_CLOSE);
        else if (h->type == RELAY_SEAT_MOVES && r >= (s32)sizeof(struct relay_seat_moves))
            handle_moves((const struct relay_seat_moves *)s->rx, r);
#ifdef MESSAGES
        else if (h->type == RELAY_SEAT_MESSAGE && r >= (s32)sizeof(struct relay_seat_message))
            handle_seat_message(&((const struct relay_seat_message *)s->rx)->b, s->rx + r);
        else if (h->type == RELAY_SEAT_BATCH && r >= (s32)sizeof(struct relay_seat_batch))
            handle_seat_batch((const struct relay_seat_batch *)s->rx, r);
#endif
    }
}

void agent_tick(u32 context)
{
    struct agent_state *s = STATE;
    if (s->magic != AGENT_STATE_MAGIC)
        init();
    s->frame++;
    if (s->sock < 0)
        return;
    poll_bridge();
#ifdef MESSAGES
    send_acks();
#endif
#ifdef LOG_HOOKS
    log_drain();
#endif
#ifdef SEATS
    seat_tick(s->frame);
#endif
#ifdef WORLD_BEGIN
    if (s->frame >= s->next_world) {
        s->next_world = s->frame + WORLD_EVERY;
        send_world();
    }
#endif
    if (s->frame >= s->next_heartbeat) {
        s->next_heartbeat = s->frame + HEARTBEAT_EVERY;
        send_heartbeat(context);
    }
}

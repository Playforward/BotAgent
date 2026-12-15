/* BotAgent runtime: the game's own error reports, caught by the log hooks (game.json "log", built by tools/build.py).
 *
 * The hooks run on whatever thread called the hooked function, so log_hook only fills one ring slot (no game calls,
 * no socket) and formats the text right away, while the caller's pointers are still good. The server frame sends the
 * slots to the bridge (log_drain). Each hook's game.json entry says which argument register holds the format; the
 * arguments after it are formatted printf-style: %s (only pointers into the EBOOT or the user heap are read),
 * %d %i %u %x %X %p %c, anything else (floats) as its raw bits in hex. */
#include "agent.h"

#ifdef LOG_HOOKS

#define LOG_MAX_PER_MESSAGE 1400

static int readable(u32 p)
{
    return (p >= 0x10000u && p < 0x2000000u) || (p >= 0x30000000u && p < 0x40000000u);
}

static u32 put(char *out, u32 n, char c)
{
    if (n < LOG_TEXT - 1)
        out[n++] = c;
    return n;
}

static u32 put_str(char *out, u32 n, u32 p)
{
    if (!readable(p)) {
        n = put(out, n, '<');
        n = put(out, n, '?');
        return put(out, n, '>');
    }
    const char *s = (const char *)p;
    for (u32 i = 0; i < 80 && s[i]; i++)
        n = put(out, n, s[i]);
    return n;
}

static u32 put_num(char *out, u32 n, u32 v, u32 base, int is_signed)
{
    char digits[12];
    u32 k = 0;
    if (is_signed && (s32)v < 0) {
        n = put(out, n, '-');
        v = (u32)(-(s32)v);
    }
    do {
        u32 d = v % base;
        digits[k++] = (char)(d < 10 ? '0' + d : 'a' + d - 10);
        v /= base;
    } while (v && k < sizeof digits);
    while (k)
        n = put(out, n, digits[--k]);
    return n;
}

/* regs: the hooked function's r3..r10 as 64-bit words; argument i is the low half of word i. */
static u32 arg(const u32 *regs, u32 i)
{
    return i < 8 ? regs[2 * i + 1] : 0;
}

void log_hook(u32 source, u32 caller, const u32 *regs)
{
    struct agent_state *s = STATE;
    if (s->magic != AGENT_STATE_MAGIC)
        return;
    /* One caller (a check failing every frame) must not crowd out the rest: at most one report per caller in
     * LOG_QUIET_FRAMES. Buckets by return address; a collision just lets a report through. */
    u32 b = (caller >> 2) % LOG_THROTTLE;
    if (s->log_caller[b] == caller && s->frame - s->log_frame[b] < LOG_QUIET_FRAMES) {
        s->log_quiet++;
        return;
    }
    s->log_caller[b] = caller;
    s->log_frame[b] = s->frame;
    if (s->log_head - s->log_tail >= LOG_SLOTS) {
        s->log_dropped++;
        return;
    }
    struct log_slot *slot = &s->log[s->log_head++ % LOG_SLOTS];
    slot->ready = 0;
    slot->source = (u8)source;
    slot->caller = caller;
    slot->frame = s->frame;
    char *out = slot->text;
    u32 n = 0;
    u32 fmt_reg = log_format_reg(source);
    if (fmt_reg >= 8) {
        /* No format: the arguments as numbers. */
        for (u32 i = 0; i < 4; i++) {
            n = put_num(out, n, arg(regs, i), 16, 0);
            n = put(out, n, ' ');
        }
    } else if (readable(arg(regs, fmt_reg))) {
        const char *f = (const char *)arg(regs, fmt_reg);
        u32 next = fmt_reg + 1;
        for (u32 i = 0; i < 200 && f[i]; i++) {
            if (f[i] != '%') {
                n = put(out, n, f[i]);
                continue;
            }
            i++;
            while (f[i] == '-' || f[i] == '+' || f[i] == ' ' || f[i] == '#' || f[i] == '.' || (f[i] >= '0' && f[i] <= '9') ||
                   f[i] == 'l' || f[i] == 'h' || f[i] == 'z')
                i++;
            char c = f[i];
            if (!c)
                break;
            if (c == '%') {
                n = put(out, n, '%');
                continue;
            }
            u32 v = arg(regs, next++);
            if (c == 's')
                n = put_str(out, n, v);
            else if (c == 'd' || c == 'i')
                n = put_num(out, n, v, 10, 1);
            else if (c == 'u')
                n = put_num(out, n, v, 10, 0);
            else if (c == 'c')
                n = put(out, n, (char)v);
            else
                n = put_num(out, n, v, 16, 0);
        }
    } else {
        n = put_num(out, n, arg(regs, fmt_reg), 16, 0);
    }
    out[n] = 0;
    slot->len = (u16)n;
    slot->ready = 1;
}

void log_drain(void)
{
    struct agent_state *s = STATE;
    if (s->log_tail == s->log_head && !s->log_dropped)
        return;
    struct relay_log *m = (struct relay_log *)s->buf;
    u8 *out = s->buf + sizeof *m;
    u32 count = 0;
    while (s->log_tail != s->log_head) {
        struct log_slot *slot = &s->log[s->log_tail % LOG_SLOTS];
        if (!slot->ready)
            break; /* a hook is still writing it */
        u32 size = sizeof(struct relay_log_entry) + ((slot->len + 3u) & ~3u);
        if ((u32)(out - s->buf) + size > LOG_MAX_PER_MESSAGE)
            break;
        struct relay_log_entry *e = (struct relay_log_entry *)out;
        e->source = slot->source;
        e->reserved = 0;
        e->len = slot->len;
        e->caller = slot->caller;
        e->frame = slot->frame;
        memcpy(out + sizeof *e, slot->text, slot->len);
        memset(out + sizeof *e + slot->len, 0, ((slot->len + 3u) & ~3u) - slot->len);
        out += size;
        count++;
        slot->ready = 0;
        s->log_tail++;
    }
    header(&m->h, RELAY_LOG);
    m->count = (u16)count;
    m->dropped = (u16)(s->log_dropped > 0xffff ? 0xffff : s->log_dropped);
    s->log_dropped = 0;
    send_buf((u32)(out - s->buf));
}

#endif

"""Finds agent code that uses a register with something in its upper half as an address (tools/build.py runs it).

The agent is 32-bit code run in 64-bit mode. A 32-bit result that overflowed, or a negative number, leaves its upper half
set, which 32-bit code never looks at; a load or store adds the whole register and faults. Per function, along every
path, this follows which registers may hold such a value: from mullw, subtractions, negations, sign extensions and what the architecture leaves undefined, through adds and copies, until a load, a rotate-and-mask or a
clear makes them clean. Live crashes it finds: 2026-12-22 (a pointer difference divided by a struct's size).
Not followed: values through other calls (arguments and results are taken as clean) and 64-bit loads.
"""


ADDRESS_ARGS = {'memset': (3,), 'memcpy': (3, 4)}  # the agent's own functions whose arguments are surely addresses


def dirty_uses(words, syms):
    """[(offset, function, word)] for each load, store, memset or memcpy whose address may have its upper half set."""
    calls = {syms[k] // 4: regs for k, regs in ADDRESS_ARGS.items() if k in syms}
    starts = sorted({v // 4: k for k, v in syms.items() if k != '__blob_end' and v < 4 * len(words)}.items())
    found = []
    for n, (first, name) in enumerate(starts):
        end = starts[n + 1][0] if n + 1 < len(starts) else len(words)
        state, work = {first: 0}, [first]
        hits = set()
        while work:
            i = work.pop()
            d, targets, hit = _step(words, i, state[i], calls)
            if hit:
                hits.add(i)
            for t in targets:
                if first <= t < end and (t not in state or d | state[t] != state[t]):
                    state[t] = d | state.get(t, 0)
                    work.append(t)
        found += [(4 * i, name, words[i]) for i in sorted(hits)]
    return found


def _step(words, i, dirty, calls):
    w = words[i]
    op, d, a, b = w >> 26, w >> 21 & 31, w >> 16 & 31, w >> 11 & 31
    xo, si = w >> 1 & 1023, (w & 0xffff) - ((w & 0x8000) << 1)
    is_dirty = lambda r: dirty >> r & 1
    ra0 = a != 0 and is_dirty(a)
    nxt, hit = [i + 1], False

    def put(r, v):
        nonlocal dirty
        dirty = dirty & ~(1 << r) | (1 << r if v else 0)

    if op == 18:
        to = i + ((w & 0x3fffffc) - ((w & 0x2000000) << 1)) // 4
        if w & 1:
            hit = any(is_dirty(r) for r in calls.get(to, ()))
            dirty &= ~0x1ff9  # r0, r3-r12: what a call returns or may change
        else:
            nxt = [to]
    elif op == 16:
        if w & 1:
            dirty &= ~0x1ff9
        else:
            nxt = [i + 1, i + (si & ~3) // 4]
    elif op == 19:
        if xo in (16, 528):
            if w & 1:
                dirty &= ~0x1ff9
            elif d & 20 == 20:
                nxt = []
    elif op == 7:
        put(d, is_dirty(a) or si < 0)
    elif op == 8:
        put(d, True)
    elif op in (12, 13):
        put(d, is_dirty(a))
    elif op in (14, 15):
        put(d, ra0)  # a constant offset, negative too, is right on a clean address
    elif op == 20:
        put(a, is_dirty(a))
    elif op in (21, 23):
        put(a, (w >> 6 & 31) > (w >> 1 & 31))
    elif op in (24, 25, 26, 27):
        put(a, is_dirty(d))
    elif op in (28, 29):
        put(a, False)
    elif op == 30:
        put(a, not (w >> 2 & 7 == 0 and (w >> 6 & 31 | (w >> 5 & 1) << 5) >= 32) and is_dirty(d))
    elif 32 <= op <= 55 or op in (58, 62):
        hit = ra0
        if op in (32, 33, 34, 35, 40, 41, 58):
            put(d, False)
        elif op in (42, 43):
            put(d, True)
    elif op == 31:
        if xo in (28,):
            put(a, is_dirty(d) and is_dirty(b))
        elif xo == 60:
            put(a, is_dirty(d))
        elif xo in (444, 316):
            put(a, is_dirty(d) or is_dirty(b))
        elif xo in (412, 124, 476, 284, 792, 824, 922, 954, 986):
            put(a, True)
        elif xo in (24, 536, 26):
            put(a, False)
        elif xo in (266, 10):
            put(d, is_dirty(a) or is_dirty(b))
        elif xo == 202:
            put(d, is_dirty(a))
        elif xo in (40, 8, 104, 235, 11, 75, 459, 491):
            put(d, True)
        elif xo in (19, 339):
            put(d, False)
        elif xo in (23, 55, 87, 119, 279, 311, 343, 151, 183, 215, 247, 407, 439, 535, 663, 599, 727, 983, 21, 149):
            hit = ra0 or is_dirty(b)
            if xo in (23, 55, 87, 119, 279, 311, 21):
                put(d, False)
            elif xo == 343:
                put(d, True)
    return dirty, nxt, hit

#!/usr/bin/env python3
"""A stand-in agent for testing the bridge without the game: speaks the relay protocol like runtime/ + games/gci.

    fakeagent.py <points.json> [--bridge 127.0.0.1:31400] [--seconds 60] [--lift 1.0]

Puts one person at the first team-0 spawn of a level's points file (RE-Work/gci/tools/wld.py output), sends
heartbeats and world messages at 30 Hz with the GCI record layout (games/gci/game.json world), opens a seat for every
seat open (alive at a spawn of its team a second later), and applies every seat move to that seat's record, as the
host's server does. Seat messages: a player update (id 100) moves the seat; a player info (103) arms it (world
field weapon) and sets what it owns: the primary of the grid it serializes (the host's, or with a "set" (op 9) and a
seat+0xa8 loadout the seat's own, as the host's setter does), its secondary, and Unarmed; an equip (129) takes only an owned weapon;
shots (133) are counted with their aim and perturb byte and spend the weapon's ammo (weapons.json "ammo"); the
level's care stations (games/gci/supply.json) refill a seat standing in one as the host does; reloads (152) are counted. Prints each seat's distance walked, info and shots at the end.
The person stands still.
"""
import argparse
import collections
import random
import json
import os
import math
import socket
import struct
import time

MAGIC, VERSION = 0x42414754, 2


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('points')
    ap.add_argument('--bridge', default='127.0.0.1:31400')
    ap.add_argument('--seconds', type=float, default=60)
    ap.add_argument('--lift', type=float, default=1.0, help='object height above the spawn point, metres')
    ap.add_argument('--lag', type=int, default=0, help='report each player position this many frames late, as the game '
                    'does (its copy trails what the bridge sent)')
    ap.add_argument('--deaths', type=float, default=0, help='every this many seconds one seat dies as in the game: its '
                    'record stays in the list as a dead body (state 2) and 2 s later a new record (new id) comes alive '
                    'at a spawn, after it in the list')
    ap.add_argument('--loss', type=float, default=0, help='drop this share of the bridge\'s packets and of the acks, '
                    'as a lossy network would (reliable messages must still all arrive, once, in order)')
    ap.add_argument('--end-after', type=float, default=0, help='the match ends this many seconds in: the host\'s game '
                    'state (peeked through game.json bridge "playing") goes from 6 to 9, and every seat message after '
                    'that is counted as sent during the end of the match')
    ap.add_argument('--person-weapon', type=int, default=13, help='arsenal index of the weapon the person holds (36 = '
                    'Unarmed, as live 2026-12-10)')
    ap.add_argument('--grid', default='00000000000200000000000000000000'[:30], help='the host\'s loadout grid, 15 bytes hex '
                    '(slot s: entry s, configuration 5+s); default primary AssaultRifle configuration 2 = index 13')
    a = ap.parse_args()
    gdir = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'games', 'gci')
    gj = json.load(open(os.path.join(gdir, 'game.json')))['bridge']
    table = json.load(open(os.path.join(gdir, 'weapons.json')))
    wnames = table['weapons']
    ammo_of = table.get('ammo') or [None] * len(wnames)
    refill_of = table.get('refill') or [None] * len(wnames)
    care = table.get('care_station') or {'radius_cm': 300, 'update_ms': 400}
    supply_path = os.path.join(gdir, 'supply.json')
    level = os.path.basename(a.points).split('.')[0]
    stations = (json.load(open(supply_path))['maps'].get(f'gci_{level}_tdm', []) if os.path.exists(supply_path) else [])
    next_care = 0.0

    def primary_of(grid):
        """The arsenal index a grid's primary gives (entry byte 0, configuration byte 5; the Joker side)."""
        try:
            return table['slots'][0]['entries'][grid[0]]['configs'][grid[5]][0]
        except (IndexError, TypeError):
            return None

    def secondary_of(grid):
        """The arsenal index a grid's secondary gives (entry byte 1, configuration byte 6; the Joker side)."""
        try:
            return table['slots'][1]['entries'][grid[1]]['configs'][grid[6]][0]
        except (IndexError, TypeError):
            return None
    gate, lo = gj.get('playing'), gj.get('loadout')
    MISSION, MGR, SLOTS, HOST_GCD = 0x30100000, 0x30200000, 0x30210000, 0x30300000
    REC = lambda slot: 0x30a30000 + slot * 0x88  # a weapon record per arsenal index
    DEFAULT = 36  # Unarmed: what the host gives at a respawn
    peekmem = {}
    if lo:
        cd = lo['client_data']
        peekmem[int(cd['pointer'], 16)] = struct.pack('>I', MGR)
        peekmem[MGR + int(cd['slots'], 16)] = struct.pack('>I', SLOTS)
        peekmem[SLOTS + 4 * cd['host_client']] = struct.pack('>I', HOST_GCD)
        peekmem[HOST_GCD + int(lo['grid'], 16)] = bytes.fromhex(a.grid)
    host, port = a.bridge.rsplit(':', 1)
    bridge = (host, int(port))
    pts = json.load(open(a.points))['points']
    spawns = {t: [p for p in pts if p['kind'] == 'spawn' and p['team'] == t] for t in (0, 1)}

    def game(p):
        return [p['x'] * 100, (p['z'] + a.lift) * 100, p['y'] * 100]

    players = [dict(id=0x30000100, state=1, team=0, pos=game(spawns[0][0]), rot=[0, 0, 0, 1], client=0x30001000,
                    net=0x30002000, name='person', weapon=REC(a.person_weapon), cached=REC(a.person_weapon))]
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.setblocking(False)
    seq, frame, pending, start, walked = 0, 0, [], {}, {}

    stats = dict(batches=0, messages=0, reliable=0, repeats=0, out_of_order=0, dropped=0, acks_dropped=0)
    seen, acks, last_reliable = collections.deque(maxlen=64), [], {}

    def seat_message(d, base, seat, nops, now):
        """One seat message's operations from offset base: what a game's server would do with it."""
        o, datas, anims, mid, ops, bitvals, ops_src = base, [], [], None, [], [], []
        for _ in range(nops):
            op, n, arg = d[o], d[o + 1], struct.unpack_from('>H', d, o + 2)[0]
            ops.append(op)
            if op in (1,):
                bitvals.append(struct.unpack_from('>I', d, o + 4)[0])
                if mid is None:
                    mid = bitvals[0]
                o += 8
            elif op in (6, 7):
                if op == 6:
                    ops_src.append(arg)
                o += 4
            elif op == 9:  # set: bytes into the seat's own client data (seat+.. only)
                nb = struct.unpack_from('>H', d, o + 4)[0]
                if arg & 0x8000:
                    for p in players:
                        if p['client'] == seat:
                            p.setdefault('gcd', {})[arg & 0x7fff] = bytes(d[o + 8:o + 8 + nb])
                else:
                    print('set into the host\'s client data: refused', flush=True)
                o += 8 + ((nb + 3) & ~3)
            elif op == 8:
                o += 4 + ((arg + 3) & ~3)
            elif op == 2:
                nb = (arg + 7) // 8
                datas.append(d[o + 4:o + 4 + nb])
                o += 4 + ((nb + 3) & ~3)
            elif op == 3:
                o += 20
            elif op == 4:
                name = d[o + 4:].split(b'\0')[0]
                anims.append(name.decode())
                o += 4 + ((len(name) + 1 + 3) & ~3)
            elif op == 5:
                o += 4
            else:
                print('bad op', op, flush=True)
                break
        if mid == 103:
            for p in players:
                if p['client'] == seat:
                    p['info'] = p.get('info', 0) + 1
                    p.setdefault('weapon', REC(DEFAULT))
                    p['info_ops'] = ops
                    own = bool(ops_src) and ops_src[0] & 0x8000 and 0x368 in p.get('gcd', {})
                    grid = p['gcd'][0x368] if own else bytes.fromhex(a.grid)
                    prim = primary_of(grid)
                    sec = secondary_of(grid)
                    p['owned'] = {DEFAULT} | {w for w in (prim, sec) if w is not None}
                    if own:
                        p['own_primary'] = wnames[prim] if prim is not None else '?'
        elif mid == 129:
            for p in players:
                if p['client'] == seat:
                    slot = bitvals[1]  # u8 129, u16 weapon index, u16 ammo
                    if slot in p.get('owned', {DEFAULT}):  # what its loadout gives, and Unarmed
                        p['weapon'] = REC(slot)
                    p['equips'] = p.get('equips', 0) + 1
                    p.setdefault('equipped', collections.Counter())[slot] += 1
        elif mid == 152:
            for p in players:
                if p['client'] == seat:
                    p['reloads'] = p.get('reloads', 0) + 1
                    p['cached'] = p.get('weapon', 0)
                    p.setdefault('reload_slots', collections.Counter())[bitvals[2] if len(bitvals) > 2 else -1] += 1
                    p['last_reload'] = now
        elif mid == 133 and len(datas) == 2:
            eye, aim = struct.unpack('>3f', datas[0]), struct.unpack('>3f', datas[1])
            for p in players:
                if p['client'] == seat:
                    if now - p.get('last_reload', -99) < 0.5:
                        p['shot_in_reload'] = p.get('shot_in_reload', 0) + 1
                    p['shots'] = p.get('shots', 0) + 1
                    p['cached'] = p.get('weapon', 0)
                    # As CWeapon::Fire: nothing is fired once the weapon's ammo total (spawn amount) is spent.
                    slot = (p.get('weapon', 0) - 0x30a30000) // 0x88 if p.get('weapon') else None
                    if slot is not None and 0 <= slot < len(ammo_of) and ammo_of[slot]:
                        left = p.setdefault('ammo_left', {}).get((p['id'], slot), ammo_of[slot][0])
                        if left <= 0:
                            p['shots_dry'] = p.get('shots_dry', 0) + 1
                        p['ammo_left'][(p['id'], slot)] = left - 1
                    if p.get('weapon') == REC(DEFAULT):
                        p['shots_unarmed'] = p.get('shots_unarmed', 0) + 1
                    p['aim_len'] = math.hypot(*aim)
                    if len(bitvals) > 4:
                        p.setdefault('perturbs', []).append(bitvals[4])
                    p['eye_dy'] = eye[1] - p['pos'][1]
        elif mid == 100 and datas:
            x, y, z = struct.unpack('>3f', datas[0])
            for p in players:
                if p['client'] == seat and p['state'] == 1:
                    walked[seat] = walked.get(seat, 0) + math.dist(p['pos'], (x, y, z))
                    p['pos'] = [x, y, z]
                    p.setdefault('anims', set()).update(anims)

    def receive(d, base, req, seat, nops, flags, now):
        """As the agent: a reliable message is acked, and a repeat of one seen lately is not run again."""
        stats['messages'] += 1
        if flags & 1:
            acks.append(req)
            if req in seen:
                stats['repeats'] += 1
                return
            seen.append(req)
            stats['reliable'] += 1
            if req < last_reliable.get(seat, 0):
                stats['out_of_order'] += 1
            last_reliable[seat] = req
        seat_message(d, base, seat, nops, now)

    t0 = time.monotonic()
    next_death, respawns, deaths, ids = (a.deaths or 1e9), [], 0, 0
    while time.monotonic() - t0 < a.seconds:
        now = time.monotonic()
        try:
            while True:
                d, _ = s.recvfrom(4096)
                typ = struct.unpack_from('>H', d, 6)[0]
                if len(d) > 1024:
                    print(f'packet of {len(d)} bytes: over the agent buffer', flush=True)
                if a.loss and random.random() < a.loss:
                    stats['dropped'] += 1
                    continue
                if typ == 3 and gate:  # peek: only the game state answers
                    addr, n = struct.unpack_from('>IH', d, 12)
                    ended = a.end_after and now - t0 >= a.end_after
                    if addr == int(gate['pointer'], 16):
                        val = struct.pack('>I', MISSION)
                    elif addr == MISSION + int(gate['offset'], 16):
                        val = struct.pack('>I', 9 if ended else 6)
                    else:
                        val = peekmem.get(addr)
                    if val is not None:
                        s.sendto(struct.pack('>IHHIIHH', MAGIC, VERSION, 4, seq, addr, len(val), 0) + val, bridge)
                        seq += 1
                    continue
                if a.end_after and now - t0 >= a.end_after + 1 and typ in (9, 11):
                    stats['after_end'] = stats.get('after_end', 0) + 1
                if typ == 5:  # seat open
                    req, team = struct.unpack_from('>IB', d, 12)
                    name = d[20:52].split(b'\0')[0].decode()
                    seat = 0x31000000 + (len(players) + len(pending)) * 0x100
                    if team > 1:
                        team = int(sum(p['team'] == 1 for p in players) < sum(p['team'] == 0 for p in players))
                    pending.append((now + 1.0, seat, team, name))
                    s.sendto(struct.pack('>IHHIIIHBBI', MAGIC, VERSION, 7, seq, req, seat, 0, 5, 11, 0), bridge)
                    seq += 1
                elif typ == 9:  # one seat message
                    req, seat, nops, flags = struct.unpack_from('>IIHH', d, 12)
                    receive(d, 24, req, seat, nops, flags, now)
                elif typ == 11:  # a batch of seat messages
                    stats['batches'] += 1
                    count, o = struct.unpack_from('>H', d, 12)[0], 16
                    for _ in range(count):
                        n = struct.unpack_from('>H', d, o)[0]
                        req, seat, nops, flags = struct.unpack_from('>IIHH', d, o + 4)
                        receive(d, o + 16, req, seat, nops, flags, now)
                        o += 4 + ((n + 3) & ~3)
                elif typ == 8:  # seat moves
                    n = struct.unpack_from('>H', d, 12)[0]
                    for i in range(n):
                        seat, x, y, z, qx, qy, qz, qw = struct.unpack_from('>I7f', d, 16 + 32 * i)
                        for p in players:
                            if p['client'] == seat and p['state'] == 1:
                                walked[seat] = walked.get(seat, 0) + math.dist(p['pos'], (x, y, z))
                                p['pos'], p['rot'] = [x, y, z], [qx, qy, qz, qw]
        except BlockingIOError:
            pass
        if acks:
            if a.loss and random.random() < a.loss:
                stats['acks_dropped'] += 1
            else:
                s.sendto(struct.pack(f'>IHHIHH{len(acks)}I', MAGIC, VERSION, 12, seq, len(acks), 0, *acks), bridge)
                seq += 1
            acks.clear()
        if now - t0 >= next_death:
            next_death += a.deaths
            alive_seats = [p for p in players if p['client'] != 0x30001000 and p['state'] == 1]
            if alive_seats:
                victim = alive_seats[deaths % len(alive_seats)]
                victim['state'] = 2
                deaths += 1
                respawns.append((now + 2.0, victim))
        for when, dead in [r for r in respawns if r[0] <= now]:
            respawns.remove((when, dead))
            ids += 1
            sp = spawns[dead['team']][ids % len(spawns[dead['team']])]
            players.append(dict({k: v for k, v in dead.items() if k != 'hist'}, id=dead['client'] + 0x10 + ids * 0x1000, state=1, pos=game(sp),
                                weapon=REC(DEFAULT), cached=0))
            p_new = players[-1]
            p_new['respawned_at'] = list(p_new['pos'])
        for item in [x for x in pending if x[0] <= now]:
            pending.remove(item)
            _, seat, team, name = item
            sp = spawns[team][sum(p['team'] == team for p in players) % len(spawns[team])]
            players.append(dict(id=seat + 0x10, state=1, team=team, pos=game(sp), rot=[0, 0, 0, 1], client=seat, net=0,
                                name=name))
            start[seat] = list(players[-1]['pos'])
        if stations and now >= next_care:
            # As the level's care stations: every update_ms, anyone within radius_cm gets its held weapon's refill.
            next_care = now + care['update_ms'] / 1000
            for p in players:
                slot = (p.get('weapon', 0) - 0x30a30000) // 0x88 if p.get('weapon') else None
                if p['state'] != 1 or slot is None or not (0 <= slot < len(ammo_of)) or not ammo_of[slot] or not refill_of[slot]:
                    continue
                if not any(math.dist(p['pos'], st['pos']) <= care['radius_cm'] for st in stations):
                    continue
                key = (p['id'], slot)
                left = p.setdefault('ammo_left', {}).get(key, ammo_of[slot][0])
                if left < ammo_of[slot][1]:
                    p['ammo_left'][key] = min(ammo_of[slot][1], left + refill_of[slot])
                    p['refills'] = p.get('refills', 0) + 1
        frame += 1
        if frame % 30 == 0:
            s.sendto(struct.pack('>IHHIIII', MAGIC, VERSION, 1, seq, frame, 0x01990de8, 0), bridge)
            seq += 1
        for p in players:
            hist = p.setdefault('hist', [])
            hist.append(list(p['pos']))
            del hist[:-(a.lag + 1)]
        body = b''.join(struct.pack('>IB3xB3x3f4fffIIIIH2xB3x', p['id'], p['state'], p['team'], *p['hist'][0], *p['rot'], 100.0,
                                    100.0, p['client'], p['net'], p.get('weapon', 0), p.get('cached', 0), (p['cached'] - 0x30a30000) // 0x88 if p.get('cached') else 0,
                                    p.get('crouched', 0)) for p in players)
        s.sendto(struct.pack('>IHHIIHH', MAGIC, VERSION, 2, seq, frame, len(players), 72) + body, bridge)
        seq += 1
        time.sleep(max(0, 1 / 30 - (time.monotonic() - now)))
    print(f"relay v2: {stats['batches']} batches, {stats['messages']} seat messages, {stats['reliable']} reliable run once, "
          f"{stats['repeats']} repeats skipped, {stats['out_of_order']} out of order, {stats['dropped']} packets and {stats['acks_dropped']} ack packets dropped", flush=True)
    if a.end_after:
        print(f"match ended at {a.end_after:.0f} s: {stats.get('after_end', 0)} seat message packets from 1 s after", flush=True)
    if deaths:
        moved = [math.dist(p['respawned_at'], p['pos']) / 100 for p in players if 'respawned_at' in p and p['state'] == 1]
        print(f"{deaths} deaths; {len(moved)} respawned bodies, moved from their respawn point: "
              + ', '.join(f'{m:.1f}' for m in moved) + ' m')
    latest = {}
    for p in players[1:]:
        if p['state'] == 1 or p['client'] not in latest:
            latest[p['client']] = p
    for p in latest.values():
        d = math.dist(start[p['client']], p['pos']) / 100
        print(f"{p['name']:>12} team {p['team']}: walked {walked.get(p['client'], 0) / 100:6.1f} m, "
              f"ends {d:5.1f} m from its spawn, animations {sorted(p.get('anims', []))}, info x{p.get('info', 0)} "
              f"ops {p.get('info_ops')}, equips {p.get('equips', 0)}, shots {p.get('shots', 0)} (unarmed {p.get('shots_unarmed', 0)}), reloads {p.get('reloads', 0)} by slot {dict(p.get('reload_slots', {}))}, equipped {dict(p.get('equipped', {}))} "
              f"(shots under 0.5 s after one {p.get('shot_in_reload', 0)}) (aim length {p.get('aim_len', 0):.3f}, "
              f"eye +{p.get('eye_dy', 0):.0f}); own primary {p.get('own_primary', '-')}, perturb "
              + (f"mean {sum(p['perturbs']) / len(p['perturbs']):.0f} max {max(p['perturbs'])}" if p.get('perturbs') else '-'))
    held = collections.Counter(wnames[s] for p in latest.values() for s, n in p.get('equipped', {}).items() for _ in range(n))
    owned = collections.Counter(p.get('own_primary', '(host copy)') for p in latest.values())
    print(f"own primaries: {dict(owned)}; equips by weapon: {dict(held)}; shots with Unarmed: "
          f"{sum(p.get('shots_unarmed', 0) for p in latest.values())}; shots with no ammo left (fire nothing): "
          f"{sum(p.get('shots_dry', 0) for p in players)}; care station refill updates: "
          f"{sum(p.get('refills', 0) for p in players)} ({len(stations)} stations)", flush=True)


if __name__ == '__main__':
    main()

#!/usr/bin/env python3
"""Stand-in bridge: listens for relay-protocol packets from an in-game agent, prints them, and forwards peeks.

    probe.py [--port 31400] [--game games/gci] [--control 31401] [--world-every 1.0]

- Heartbeats: printed with the agent's frame rate.
- World messages: decoded with the record layout from the game's game.json "world" (same rules as tools/build.py).
  A summary of the latest snapshot is printed every --world-every seconds, and the latest snapshot is kept in
  out/world.json.
- Seats: tools/seat.py sends "seat open <name> [team]" or "seat close <seat>" to the control port; the probe sends
  a relay seat open/close to the agent and returns the agent's seat reply (request, seat, status, op, state,
  detail as text) to seat.py.
- Auto-join (--bots N): during a match, keeps N bot seats in it. A seat is a player whose world record has
  net == 0 and a client (game.json's "net" field: no network connection). After --bot-delay seconds of world
  messages, if fewer than N seats are in the world (or opened in the last 15 s and still joining), it opens one,
  at most one every --bot-retry seconds. So bots come back in every new match, and after a kick.
- Moves: tools/walk.py sends "moves <seat> x y z qx qy qz qw [<seat> ...]" (no reply); the probe sends one relay
  seat moves message with every record.
- Peeks: tools/peek.py sends "peek <addr> <len>" to the control port on 127.0.0.1. The probe sends a relay peek to
  the agent (the agent only accepts requests from the bridge's address and replies to its port, so peeks have to
  go through here) and returns the reply bytes to peek.py.

This stands in until the bridge (in BotBrain) speaks the relay protocol.
"""
import argparse
import json
import pathlib
import select
import socket
import struct
import sys
import time

ROOT = pathlib.Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / 'tools'))
from build import world_layout  # noqa: E402  (same layout rules as the build)

MAGIC = 0x42414754  # 'BAGT'
VERSION = 1
HEARTBEAT, WORLD, PEEK, PEEK_REPLY, SEAT_OPEN, SEAT_CLOSE, SEAT_REPLY, SEAT_MOVES = 1, 2, 3, 4, 5, 6, 7, 8
TYPES = {HEARTBEAT: 'heartbeat', WORLD: 'world', PEEK: 'peek', PEEK_REPLY: 'peek reply', SEAT_OPEN: 'seat open',
         SEAT_CLOSE: 'seat close', SEAT_REPLY: 'seat reply', SEAT_MOVES: 'seat moves'}
SEAT_NAME_MAX = 32
FMT = {'u8': 'B', 's8': 'b', 'u16': 'H', 's16': 'h', 'u32': 'I', 's32': 'i', 'f32': 'f', 'f64': 'd'}


def decode_records(data, count, size, layout):
    out = []
    for i in range(count):
        o = 20 + i * size
        rec = {'id': f'{struct.unpack_from(">I", data, o)[0]:#010x}'}
        for f, off, n in layout:
            c = f.get('count', 1)
            vals = struct.unpack_from('>' + FMT[f['type']] * c, data, o + off)
            if f['type'] == 'f32':
                vals = tuple(round(v, 2) for v in vals)
            rec[f['name']] = vals[0] if c == 1 else list(vals)
        out.append(rec)
    return out


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('--port', type=int, default=31400)
    ap.add_argument('--game', type=pathlib.Path, help='game dir with game.json, to decode world records')
    ap.add_argument('--control', type=int, default=31401, help='local UDP port for tools/peek.py')
    ap.add_argument('--world-every', type=float, default=1.0, help='seconds between world summaries')
    ap.add_argument('--bots', type=int, default=0, help='bot seats to keep in every match (auto-join)')
    ap.add_argument('--bot-name', default='Bot', help='bot names are this plus a number')
    ap.add_argument('--bot-team', type=int, default=255, help='team for auto-joined bots; 255 = the smaller team')
    ap.add_argument('--bot-delay', type=float, default=5.0, help='seconds of match before the first bot joins')
    ap.add_argument('--bot-retry', type=float, default=5.0, help='seconds between seat opens')
    a = ap.parse_args()
    layout, rec_size = None, None
    if a.game:
        world = json.loads((a.game / 'game.json').read_text()).get('world')
        if world:
            layout, rec_size = world_layout(world)
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.bind(('0.0.0.0', a.port))
    ctl = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    ctl.bind(('127.0.0.1', a.control))
    print(f'listening on UDP {a.port}; peek control on 127.0.0.1:{a.control}', flush=True)
    last_hb = {}
    agent = None
    seq = 0
    pending = {}  # (addr, len) -> control client
    seat_pending = {}  # request id -> control client
    world_count, last_world_print, last_records = 0, 0.0, None
    last_world_at, match_since = 0.0, 0.0
    auto_opened = {}  # seat -> (name, time opened)
    auto_requests = {}  # request id -> (name, time sent)
    last_auto_open = 0.0
    world_bots = set()

    def send_open(name, team, client):
        nonlocal seq
        req_id = seq
        msg = struct.pack('>IHHIIBBH', MAGIC, VERSION, SEAT_OPEN, seq, req_id, team, 0, 0) + \
            name.encode('latin-1', 'replace')[:SEAT_NAME_MAX - 1].ljust(SEAT_NAME_MAX, b'\0')
        s.sendto(msg, agent)
        seq += 1
        seat_pending[req_id] = client
        print(f'{time.strftime("%H:%M:%S")} sent seat open request {req_id}: {name} {team}', flush=True)
        return req_id
    snap = ROOT / 'out' / 'world.json'
    while True:
        r, _, _ = select.select([s, ctl], [], [], 0.5)
        now = time.monotonic()
        if a.bots and agent and now - last_world_at < 2.0 and now - match_since >= a.bot_delay:
            joining = {seat for seat, (_, t0) in auto_opened.items() if now - t0 < 15.0 and seat not in world_bots}
            inflight = {k for k, (_, t0) in auto_requests.items() if now - t0 < 5.0}
            if len(world_bots) + len(joining) + len(inflight) < a.bots and now - last_auto_open >= a.bot_retry:
                name = f'{a.bot_name}{len(world_bots) + len(joining) + len(inflight) + 1}'
                auto_requests[send_open(name, a.bot_team, None)] = (name, now)
                last_auto_open = now
        if ctl in r:
            req, client = ctl.recvfrom(256)
            parts = req.decode(errors='replace').split()
            if parts and parts[0] == 'moves' and agent and len(parts) > 1 and (len(parts) - 1) % 8 == 0:
                recs = [parts[1 + i:9 + i] for i in range(0, len(parts) - 1, 8)]
                msg = struct.pack('>IHHIHH', MAGIC, VERSION, SEAT_MOVES, seq, len(recs), 0)
                for rec in recs:
                    msg += struct.pack('>I7f', int(rec[0], 0), *(float(x) for x in rec[1:]))
                s.sendto(msg, agent)
                seq += 1
            elif len(parts) >= 3 and parts[0] == 'seat' and parts[1] == 'open' and agent:
                send_open(parts[2], int(parts[3], 0) if len(parts) > 3 else 255, client)
            elif len(parts) >= 3 and parts[0] == 'seat' and agent:
                req_id = seq
                s.sendto(struct.pack('>IHHIII', MAGIC, VERSION, SEAT_CLOSE, seq, req_id, int(parts[2], 0)), agent)
                seq += 1
                seat_pending[req_id] = client
                print(f'{time.strftime("%H:%M:%S")} sent seat close request {req_id}: {parts[2]}', flush=True)
            elif len(parts) == 3 and parts[0] == 'peek' and agent:
                addr, n = int(parts[1], 0), int(parts[2], 0)
                s.sendto(struct.pack('>IHHIIHH', MAGIC, VERSION, PEEK, seq, addr, n, 0), agent)
                seq += 1
                pending[(addr, n)] = client
            else:
                ctl.sendto(b'ERR ' + (b'no agent seen yet' if not agent else
                                      b'usage: peek <addr> <len> | seat open <name> [team] | seat close <seat>'), client)
        if s not in r:
            continue
        data, peer = s.recvfrom(65536)
        if len(data) < 12:
            print(f'{peer}: short packet {data.hex()}', flush=True)
            continue
        magic, version, typ, mseq = struct.unpack_from('>IHHI', data)
        if magic != MAGIC:
            print(f'{peer}: not a relay packet: {data[:16].hex()}', flush=True)
            continue
        agent = peer
        stamp = time.strftime('%H:%M:%S')
        if typ == HEARTBEAT and len(data) >= 24:
            frame, context, err = struct.unpack_from('>III', data, 12)
            prev = last_hb.get(peer)
            rate = ''
            if prev and now > prev[0]:
                rate = f' ({(frame - prev[1]) / (now - prev[0]):.1f} frames/s)'
            last_hb[peer] = (now, frame)
            print(f'{stamp} {peer[0]}:{peer[1]} heartbeat seq {mseq} frame {frame}{rate} context {context:#010x}' +
                  (f' socket error {err:#x}' if err else '') + f' world msgs {world_count}', flush=True)
        elif typ == WORLD and len(data) >= 20:
            frame, count, size = struct.unpack_from('>IHH', data, 12)
            world_count += 1
            if layout and size != rec_size:
                print(f'{stamp} world: record size {size}, game.json says {rec_size}; not decoding', flush=True)
                continue
            if not layout:
                continue
            last_records = decode_records(data, count, size, layout)
            if now - last_world_at > 10.0:
                match_since = now
                print(f'{stamp} world messages started: a match is running', flush=True)
            last_world_at = now
            bots = {rec['client'] for rec in last_records if rec.get('net') == 0 and rec.get('client')}
            for seat in sorted(bots - world_bots):
                print(f'{stamp} bot seat {seat:#010x} is in the world', flush=True)
            for seat in sorted(world_bots - bots):
                print(f'{stamp} bot seat {seat:#010x} left the world', flush=True)
            world_bots = bots
            if now - last_world_print >= a.world_every:
                last_world_print = now
                snap.write_text(json.dumps({'frame': frame, 'time': stamp, 'players': last_records}, indent=1))
                print(f'{stamp} world frame {frame}: {count} player(s)', flush=True)
                for rec in last_records:
                    print('   ', ' '.join(f'{k}={v}' for k, v in rec.items()), flush=True)
        elif typ == PEEK_REPLY and len(data) >= 20:
            addr, n, status = struct.unpack_from('>IHH', data, 12)
            body = data[20:20 + n]
            key = next((k for k in pending if k[0] == addr), None)
            client = pending.pop(key, None) if key else None
            print(f'{stamp} peek reply {addr:#010x} len {n} status {status}', flush=True)
            if client:
                ctl.sendto(struct.pack('>IHH', addr, n, status) + body, client)
        elif typ == SEAT_REPLY and len(data) >= 28:
            req_id, seat, status, op, state, detail = struct.unpack_from('>IIHBBI', data, 12)
            text = (f'request {req_id} {TYPES.get(op, op)} seat {seat:#010x} status {status} state {state} '
                    f'detail {detail}')
            print(f'{stamp} seat reply {text}', flush=True)
            client = seat_pending.pop(req_id, None)
            if client:
                ctl.sendto(text.encode(), client)
            auto = auto_requests.pop(req_id, None)
            if auto and op == SEAT_OPEN and status == 0:
                auto_opened[seat] = (auto[0], now)
                print(f'{stamp} auto-join: {auto[0]} opened as seat {seat:#010x}', flush=True)
            elif auto:
                print(f'{stamp} auto-join: {auto[0]} failed, status {status}', flush=True)
        else:
            print(f'{stamp} {peer[0]}:{peer[1]} {TYPES.get(typ, typ)} seq {mseq} {len(data)} bytes', flush=True)


if __name__ == '__main__':
    main()

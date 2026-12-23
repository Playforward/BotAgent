# Relay protocol (version 2)

Between an in-game agent (inside the host console's game) and the bridge on the PC. UDP, one datagram per message,
big-endian (the PPU's byte order). Design: `BotBrain/docs/PROPOSAL-IN-HOST-BODY.md`.

## Header (12 bytes)

| Field | Type | Value |
|---|---|---|
| magic | u32 | `0x42414754` ('BAGT') |
| version | u16 | 2 (since 2026-12-10; the agent ignores packets of another version, and the bridge says so once when the agent's differ) |
| type | u16 | message type |
| seq | u32 | sender's message counter |

## Messages built so far

### 1 heartbeat (agent → bridge), 24 bytes

Sent every 30 hooked frames, for as long as the hooked function keeps running. In GCI that is while this console
hosts a match.

| Field | Type | Meaning |
|---|---|---|
| frame | u32 | hooked frames since the agent started |
| context | u32 | the hooked function's first argument (GCI: the server shell object) |
| socket_err | u32 | last socket call's error, 0 if none |

### 2 world (agent → bridge), 20 bytes + records

Sent every `world.every` hooked frames (GCI: every frame, 30 Hz).

| Field | Type | Meaning |
|---|---|---|
| frame | u32 | hooked frame number |
| count | u16 | records that follow |
| record_size | u16 | bytes per record |

Each record is `u32 id` (the player object's address), then the fields that `games/<game>/game.json` "world"
declares, in order, each padded to 4 bytes. A field is either:
- a memory path: `path: [o1, ..., on]` starts at the player object, follows a u32 pointer at each offset but the
  last, and copies `count` × `type` from the last offset. A null or misaligned pointer gives zeros.
- a virtual call: `vcall: slot` calls the object's virtual function at that vtable slot with the object as its only
  argument, in the game's own code, and stores the result as `type`.

`tools/build.py` generates the C that reads them, and `tools/probe.py` decodes records with the same layout rules
(`world_layout` in build.py). At most (2560 − 20) / record_size records go in one message (1400 until 2026-12-22;
IP splits the larger ones over two frames), living players first.

### 3 peek (bridge → agent) and 4 peek reply (agent → bridge), 20 bytes (+ data)

For building game adapters: read guest memory from the running game.

| Field | Type | Meaning |
|---|---|---|
| addr | u32 | first byte |
| len | u16 | bytes (at most 1024) |
| status | u16 | reply: 0 ok, 1 refused |

The agent reads requests once per frame (up to 4 packets), only from the bridge's IP address, and sends the reply to
the bridge's address and port. It refuses addresses outside [0x10000, 0x80000000). An unmapped address inside
that range still crashes the game, so read only addresses taken from the game's pointers or its EBOOT.
`tools/peek.py` sends peeks through a running `tools/probe.py`.

### 5 seat open, 6 seat close (bridge → agent) and 7 seat reply (agent → bridge)

Add or remove a bot seat: a player in the host's match with no console behind it. The game's adapter does the work
(GCI: `games/gci/seat.c`, values in game.json "seats"); an agent without seat support replies with status 0xffff.

Seat open, 52 bytes:

| Field | Type | Meaning |
|---|---|---|
| request | u32 | echoed in the reply |
| team | u8 | 255 = let the game choose [GCI: not used yet] |
| flags | u8 | 0 |
| reserved | u16 | 0 |
| name | u8[32] | Latin-1, NUL-padded |

Seat close, 20 bytes: request u32, seat u32 (from the open's reply).

Seat reply, 28 bytes:

| Field | Type | Meaning |
|---|---|---|
| request | u32 | the request's |
| seat | u32 | game-specific seat id (GCI: the engine Client address), 0 if none was made |
| status | u16 | 0 ok; else the game's failed step (GCI: 1 no server, 2 no host player, 3 allocation, 4 new client, 5 no game client data, 6 the game rejected the hello, 7 not a seat); 0xffff no seat support |
| op | u8 | 5 or 6 |
| state | u8 | game-specific connection state after the call (GCI: FEAR's EClientConnectionState, 12 = in world) |
| detail | u32 | game-specific (GCI: the engine client id) |

The agent handles these in the server frame, like peeks. `tools/seat.py open <name>` / `seat.py close <seat>`
send them through a running `tools/probe.py`. A seat's player shows up in the world messages once the game has spawned
it.

### 8 seat moves (bridge → agent), 16 bytes + 32 per seat

Places seats' players. Sent once per tick with a record for every seat that moves; no reply (the world messages show
where each player is). The agent reads up to 1024 bytes per packet, so at most 31 records.

| Field | Type | Meaning |
|---|---|---|
| count | u16 | records that follow |
| reserved | u16 | 0 |

Each record:

| Field | Type | Meaning |
|---|---|---|
| seat | u32 | from the seat open's reply |
| pos | f32[3] | x, y, z in game units (GCI: y is up) |
| rot | f32[4] | quaternion x, y, z, w (GCI: a yaw is (0, sin(a/2), 0, cos(a/2))) |

The agent copies the floats without doing float math. GCI: what the server does with a client's position update
(last client position, velocity, the player's rigid body), then the object's position and rotation; only while the
seat's player is alive; anything else is ignored. The agent counts moves by the game's status in its state page
(`move_status[8]` at AGENT_STATE + 0x44: GCI 0 applied, 1 not a seat, 2 no player, 3 not alive), readable with
peek. A seat that only
teleports has no walk animation. `tools/walk.py <seat>` walks a seat in a circle through a running probe.py.

## Planned (not built)

- **More world fields**: health, aim (the camera pitch is not in the object rotation) [GCI: not found yet].
- **Commands** (bridge → agent): per bot, aim, fire and buttons; movement through the game's own client
  movement messages (animation) instead of Teleport.
- **Events** (agent → bridge): deaths, spawns, score.
- **Discovery**: the bridge address is built into the patch for now (`build.py --bridge`). Later the agent should
  find the bridge on the LAN by broadcast.

## 9: seat message (bridge → agent), approved 2026-12-08

One game message for a seat, as write operations the agent runs against the engine's own message writer; the agent
then hands the message to the game's server as if the seat's client had sent it (games/<game>: `seat_deliver`).
Design: `docs/PROPOSAL-SEAT-MESSAGES.md`.

`header, u32 request, u32 seat, u16 op count, u16 flags`, then the operations, each starting on a 4-byte boundary.
Flags (version 2): bit 0 reliable: the agent acks the request (type 12) and runs a request it has seen lately (the
last 64) only once. The bridge sends seat messages in batches (type 11); the same body is a batch entry.

| op | layout | does |
|---|---|---|
| 1 bits | `u8 1, u8 n (1-32), u16 0, u32 value` | WriteBits(value, n) |
| 2 data | `u8 2, u8 0, u16 bits, bytes (padded to 4)` | WriteData(bytes, bits) |
| 3 write | `u8 3, u8 method, u16 0, 16 bytes` | the writer method game.json `messages.writer_methods[method]` names (compressed vector, rotation) on the 16 bytes |
| 4 anim | `u8 4, u8 n, u16 0, NUL-ended name (padded to 4)` | WriteBits(index of that animation on the seat's own model, n) |
| 5 value | `u8 5, u8 n, u16 index` | WriteBits(game value `index` of the seat, n) (GCI: 0 = movement code, 1 = server clock ms) |
| 6 struct | `u8 6, u8 serializer, u16 source` | the game's own serializer (game.json `messages.serializers[serializer]`: a game function called (data, writer), or a writer method called (writer, data)) on game data at `source` |
| 7 field | `u8 7, u8 n (1-32), u16 source` | WriteBits(the field at `source`: u8 if n <= 8, u16 if <= 16, else u32, n) |
| 8 text | `u8 8, u8 method, u16 bytes (1-256), the text (padded to 4)` | a writer string method (`writer_methods[method]`, e.g. 8- or 16-bit text) on the text; the agent ends it with zeros |
| 9 set | `u8 9, u8 0, u16 source, u16 bytes (1-64), u16 0, the bytes (padded to 4)` | copies the bytes into the seat's own client data at `source` (bit 15 must be set: the agent never writes the host player's data; `seat_source` checks it fits); writes nothing to the message |
| 10 move | `u8 10, u8 flags, u16 0, 7 × f32 (raw bits): fallback position x, y, z, velocity x, y, z (game units/s), dt (s)` | writes position and velocity (raw, 96 bits each): with the game's `"mover"` (runtime/mover.c), moved from where the host has the seat's body by velocity × dt against the host's own physics world (walls, steps, gravity, landings, ceilings); without one, the fallback and the velocity as sent. Flags: 1 airborne (a flight the bridge runs: its vertical speed stands), 2 then write one bit, on the ground, 4 crouched (the crouched body's height), 8 place (put the body at the fallback, standing: a put-back; added 2026-12-17) |

Ops 6-8 added 2026-12-08 (approved with "build it": bots' loadouts). A `source` is game data already in the host:
bit 15 clear = the host player's client data, set = the seat's own; the low 15 bits are the offset (games/<game>:
`seat_source` checks it fits; GCI: GameClientData, up to `MSG_GCD_SIZE`). They let the bridge send a message whose
parts it does not know the format of, e.g. a copy of the host's loadout.

Op 9 added 2026-12-15 (owner-approved wire change, WO-2026-12-14 GCI part C: bots' own loadouts). It lets a later
struct op serialize the seat's own data after the bridge changed a few bytes of it: GCI's "player_info_own" sets the
bot's 15-byte loadout grid at GameClientData +0x368, then serializes the seat's loadout (+0xa8) with the game's writer,
so the parts the bridge does not know (the costume) go out as the game names them. An older agent answers op 9 with
status 3 (bad operation) and the message is not delivered.

Op 10 added 2026-12-17 (owner: "start the playbook, then move on to actually building out the mover code"): the host-physics mover, docs/P2P-BOT-PLAYBOOK.md step 7. The bridge sends what the bot wants (a velocity), the host's physics decides where it goes; the game message is the same as before, so consoles see nothing new. The bridge sends it only with game.json bridge "mover" "enabled". An older agent answers op 10 with status 3.

No answer on success. On failure: a seat reply (type 7) with op 9, `status` (1 not a seat, 2 no message, 3 bad
operation, 4 no such animation, 5 no such value, 6 no such source) and `detail` = index of the failing operation. The whole packet must
fit the agent's 1024-byte receive buffer. The agent reads up to 24 packets a frame.

## 10: log (agent → bridge), approved 2026-12-08

The game's own error reports, caught by the agent's log hooks (game.json `log.hooks`; runtime/log.c). Sent from the
server frame when there are any.

`header, u16 count, u16 dropped` (reports lost because the agent's 32-slot ring was full), then per report
`u8 source (hook index), u8 0, u16 text length, u32 caller (return address of the hooked call), u32 frame`, then the
text, padded to 4. The text is formatted in the hook (printf-style; `%s` read only from the EBOOT or the user heap).

## 11: seat message batch (bridge → agent), version 2, approved 2026-12-10

A tick's seat messages in as few packets as fit the agent's 1024-byte buffer (it reads 24 packets a frame; one
packet per message stopped at about 11 bots). `header, u16 count, u16 0`, then `count` entries, each
`u16 length, u16 0` and a type-9 body of that length (`u32 request, u32 seat, u16 op count, u16 flags`, the
operations), padded to 4. The agent runs them in order, as separate type-9 messages; a failed one answers with a
seat reply as before. A GCI player update is about 136 op bytes (about 340 when its animation changes), so 32 bots'
tick is about 6 packets (11 when every animation changes) [counted from the op layout].

## 12: ack (agent → bridge), version 2, approved 2026-12-10

`header, u16 count, u16 0`, then `count` u32 requests: the reliable seat messages the agent handled this frame, or
had already handled (a resend whose ack was lost). Sent once per frame when there are any.

The bridge (bridge/Relay.cs) keeps reliable messages per seat and sends only the oldest unacked one of each seat,
again every 100 ms until acked, up to 10 times (then it is dropped and logged): they arrive once and in order, and
movement in the same packets never waits for them. A seat close is resent the same way until its seat reply comes.
Offline with tools/fakeagent.py --loss 0.15 (16 bots, 90 s): 697 reliable messages all run once, none out of order,
none given up, 148 repeats skipped.

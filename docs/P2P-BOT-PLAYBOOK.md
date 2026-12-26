# Bots for peer-to-peer console games: the playbook

How BotAgent puts bots into a game that has no bots and no dedicated server, written so the next game goes faster.
Each step says what to look for, how it was found in Gotham City Impostors (GCI, PS3 NPUB30252, LithTech Jupiter EX +
Havok), and whether that was **[measured]** live or only **[static]** (read from the code). The GCI evidence is in
`RE-Work/gci/NOTES.md` and `MESSAGES.md`; this file only keeps the method.

The goals every step serves (owner's requirements): the whole lobby runs on one PC with no emulator per bot; the host can
be a real jailbroken PS3 with minimal changes; the brain knows no game (game facts live in a manifest, the bridge's
adapter, or map tools); nothing hard-coded that can be read from the game or measured.

## 0. The shape of the system

```
 BotBrain (PC, knows no game)  <-- attach protocol -->  bridge (PC: one adapter per game)
                                                         |  relay protocol v2 (UDP, docs/RELAY-PROTOCOL.md)
                                                         v
                                   in-game agent (PPC code patched into the HOST only: runtime/ + games/<game>/)
```

- The **agent** runs inside the host's own server frame (one hook). It opens bot *seats* (fake clients the host's server
  treats as real), hands the server the messages a real console would send for them, reads the world out, and peeks
  memory for adapter work.
- The **bridge** turns brain controls into those messages, and the host's world into brain observations.
- Consoles of human players are untouched: they see the bots as ordinary players because the host replicates them.

## 1. Who hosts, and can our host always win?

Find the hosting model first: in a P2P game one console runs the server. Bots only make sense if that console is ours.
- Find how a match picks its host (matchmaking search, session attributes, ping) and steer it so the patched console
  always wins. GCI: GameSpy QR2/SB lists; the search needs a ping reply (ICMP unless the host is marked "unsolicited
  UDP"); join needs NP signaling. **[measured]** 2026-12-07.
- Find the lobby's start threshold (GCI `MinRankedMatchPlayers`, checked at 0xcd07b8) so a lone human with bots starts.

## 2. Who simulates a player? (the question everything else hangs on)

Most console shooters of this era let **each console simulate its own player** and send position, velocity and stance;
the host places the player where it is told, on a leash, and checks only weapon fire. Look for:
- the host's handler of the client's player-update message (in LithTech lineage, `CPlayerObj::HandlePlayerPositionMessage`);
- tuning strings like `PlayerLeash*`, `PhysicsClientUpdateRate`, `ClientUpdateThrottle`.

GCI: message 100, host reader 0x87adf0 stores pos +0x1078 and vel +0x1084 and keyframes the player's server rigid body
(+0x1880) **[static, then measured: bots move by it since 2026-12-08]**. If the host does simulate players instead,
bots only need input commands and step 7 is free.

## 3. A bot is a client the server can't tell from a real one

- Find how a client enters the server: the engine's connect path and the game's `OnClientEnterWorld` equivalent.
  GCI: shell vtable slot 0x34 (0x7cda38) builds the player; a seat = an engine client plus `GameClientData`.
- Prefer the engine's own **local driver** (an in-process connection pair) over faking network packets: the server
  then runs its normal code for the seat. Clear the "local = host" flag the handshake would otherwise give it.
- Walk the game's handshake state machine and set the seat's state directly past the steps a bot can't answer
  (key challenges, content CRCs).
- Checked live: the seat shows on the scoreboard, spawns, has a team, respawns. GCI **[measured]** 2026-12-07.

## 4. Bots speak the client protocol

Never write the host's memory to move or arm a bot when a client message does it: the host's own code then does
everything a real client triggers (replication, animation, scoring, anti-cheat-ish checks).
- Find the server's message dispatch (GCI: shell vtable +0x4c, 0x7dca78, ids 100-254 by jump table).
- Find the engine's message writer and reader objects; the agent builds messages with the game's own writer (relay
  type 9 operations: bits, raw data, writer methods, game serializers, fields of game data) and delivers the reader to
  the server as if the seat sent it.
- For each message, read the **console's writer** and the **host's reader** side by side; name every field; mark
  unknown bits **[unknown]** and send what a console sends when idle. GCI: `RE-Work/gci/MESSAGES.md` (133 fields named).
- Important messages for a shooter: player update (position, rotation, animation), equip, reload, fire, player info
  (loadout), respawn request.

## 5. Read the world

- Find the player list (GCI: a vector of CPlayerObj pointers; destructors show it) and each player's state, team,
  position, rotation, health, weapon. Write paths in the manifest (`game.json` "world"), not in code; the build
  generates the reader.
- Find the game's state machine (pre-match, play, end) and gate the bots on it (GCI: ServerMissionMgr +0x50, play =
  5..7 **[measured]**).
- Hook the engine's error log (often compiled out: raise its level) and send reports to the bridge: it is the fastest
  way to see what the host dislikes about a bot.

## 6. Weapons and shots

- Find how the host picks what a player may hold (GCI: only weapons the player owns, from its loadout grid; the grid's
  entries come from the game database). Generate tables from the database with a tool, never by hand.
- Find a per-player trace the host's fire path leaves for *people's* shots, so bots can hear them: a counter or a
  timer restarted per shot at a fixed offset of the player (GCI: 0x932a24 → 0x6fbab0 restarts a stopwatch at player
  +0x9a0; world field fired_at **[static]**). Clip and ammo counts usually sit behind an index the world readout's
  fixed paths can't follow. Radar "revealed when firing" code is a good place to look.
- Find whether the host perturbs shots itself before the bridge adds any spread (GCI: yes, seeded from the shot's own
  seed byte; the bridge sends perturb 0 **[static]**).

## 7. Movement against the real map: host physics

The brain plans on a nav mesh exported from the map files; the body that moves the bot can be, from cheapest to most
faithful:
1. **Bridge-side body on the exported mesh** (what GCI started with): no collision with movers or anything the export
   missed; needs corrections when the game disagrees.
2. **Agent-side kinematic mover on the host's own physics world** (runtime/mover.c): the bridge sends intent (desired
   velocity) and the agent resolves it with the engine's ray casts against the live, loaded world. Same message to the
   host as before, so consoles see nothing new.
3. **The engine's character controller per bot** (Havok `hkpCharacterProxy` or the engine's own): the game's own
   stepping, slopes and pushing; more reverse engineering and more agent code.

How to find what route 2 needs, in any Havok game (most PS3-era engines ship Havok):
- Havok classes have RTTI even when game classes don't: search the strings for `hkpWorld`, `hkpWorldRayCaster`,
  `hkpCharacterProxy`, `hkpShapePhantom`, `hkpCapsuleShape`.
- Havok's profiler labels start with `Tt` (`TtworldCastRay`, `TtCharacter Proxy`, `TtCollQueryWorldLinearCast`); the
  function holding the label is the one named.
- Engines keep client and server physics apart: look for paired interface names (GCI `ILTPhysicsSim.Client` /
  `ILTPhysicsSim.Server`) and the server one's vtable; one of its slots will call `hkpWorld::castRay` and show where
  the `hkpWorld*` lives, the unit scale (GCI 0.01, cm to m) and the collision filter the engine uses (GCI layer 6).
- `hkpWorld::castRay(world, const hkpWorldRayCastInput&, hkpWorldRayCastOutput&)`: input from (vec4), to (vec4),
  byte enableShapeCollectionFilter at +0x20, u32 filterInfo at +0x24; output normal (vec4), hitFraction +0x10 (start at
  1.0), extraInfo +0x14, shape keys, rootCollidable +0x44 (non-zero = hit) **[GCI static, from the engine's own call]**.
- A ray that starts inside a convex shape doesn't report that shape, so rays cast from inside the bot's own capsule
  don't hit the bot itself [Havok behaviour; to confirm per game].
- Floats in the agent: the block has no data section, so constants come from the state page (written at start-up from
  the manifest as raw bits), the mover file is built with the hardware FPU, and the hook saves the FPU registers.

GCI: `RE-Work/gci/NOTES.md` "In-engine host physics for bots" (2026-12-17). World: `*(0x19579b0)`, virtual call +0x2c,
then +0x1c; ray cast `hkpWorld::castRay` OPD 0x1899360 **[static]**.

## 8. Things that will bite

- **Online services the end of a match waits for.** GCI's end-of-match screen waits for an Agora stats upload; with no
  server it never ends (state 8 forever, memory grows). Find every "wait for upload" before long sessions.
- **32-bit code in a 64-bit PPU**: zero-extend every pointer passed to game code; avoid 32-bit rotate masks with holes;
  save all 64 bits of r14-r31 in the hook (runtime/thunks.s explains each).
- **Peek safety**: only read EBOOT addresses or pointers just read live; never stale ids.
- **The game's copy trails what was sent**: tell lag from a move by the game (the bridge keeps a history of positions
  sent) before "correcting" a bot.
- **Tests passing is not working**: every step above has a live check; write which one passed in the game's notes.

## Getting the agent into a real console

RPCS3 finds room for the agent while the game runs. In a console's program that room has to be in the file.
`tools/patch_eboot.py` makes it:

- Sony's linker leaves three empty segments in a program's headers. Two of them become the agent's code (readable and
  executable, 64 KB aligned, right behind the program's data) and its state page (writable, at the address the code
  was built with). Nothing of the game moves, and the number of segments stays the same.
- The code has to be within 32 MB of every hook, which is how far a branch reaches. For GCI it is 20 MB from the frame
  hook and 28 MB from the first log hook. A larger program needs a hook in between.
- The program is checked by the hash RPCS3 files patches under, and by the instruction at every hook.

What only a console can show: whether it maps the state page at 0x0f000000 (RPCS3 does), whether the game notices its
changed program, and how long the agent takes there each frame. Begin with an agent that only sends heartbeats.
Steps for hosts are in the README, "On a real PS3".

## 9. Per-game checklist

| Step | GCI | Next game |
|---|---|---|
| Host steering | GameSpy QR2/SB + ping + NP signaling [measured] | |
| Player authority | client (message 100) [measured] | |
| Seat creation | local driver + GameClientData [measured] | |
| Message dispatch / writer | 0x7dca78 / CLTMessage_Write_Server [measured] | |
| World list and fields | game.json "world" [measured] | |
| Game state gate | ServerMissionMgr +0x50 [measured] | |
| Weapons owned / loadout | grid at loadout +0x270 +0x50 [measured] | |
| Host shot spread | perturb from seed [static] | |
| Physics world + ray cast | server hkpWorld, castRay 0x1899360 [static] | |
| End-of-match waits | Agora upload [measured] | |

### Lessons from GCI, 2026-12-22

- **Record a real player first.** People's positions against the level's own collision mesh give the body's height,
  radius and step in a minute, and the target: how often a real body goes through a surface (never).
- **Move on from the client's position, not the object's.** A host that smooths other players keeps both; the object
  trails. Read what the host does with an update that is too far off: it may refuse it.
- **Everything unreliable goes more than once.** Poses, jumps and put-backs sent once are lost at some point; repeat
  them until seen, or refresh them.
- **Test against the real level offline.** The mover compiled natively on the exported collision, with the host's
  smoothing modelled and packets lost, showed in minutes what live matches had only hinted at.
- **The animation tree is data.** Node ids can be read from the game's files; a handful measured live confirm the table.
- **Test the machine code, not a native build of it.** 32-bit code in a 64-bit PPU keeps overflows in the upper half of
  a register; a pointer difference was enough to crash the host on the second bot. Interpret the built patch offline
  (GCI: `PPC=<patch.yml> tools/movertest.sh`), with as many bots as a match has.

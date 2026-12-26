# BotAgent

The in-game half of BotBrain's **in-host body** (how it fits in: section 5.8 of
BotBrain's `docs/ADDING-A-GAME.md`). In a peer-to-peer game, our console hosts the match. A small agent patched into that host's game adds
bot players to its own server and relays the world and the bots' commands to the PC over UDP.

The agent's code is the same in RPCS3 (as an RPCS3 patch) and on a real PS3 (patched into the owner's own EBOOT with
`tools/patch_eboot.py`; **not run on a console yet**). We ship code, patches and tools, never game files.

## Layout

- `runtime/`: shared by every game.
  - `agent.h`: the code rules and the relay structs.
  - `runtime.c`: socket setup, heartbeat, tick.
  - `thunks.s`: the hook entry, and the thunks that call the game's own functions in its 64-bit ABI.
- `games/<game>/`:
  - `game.json`: the hook address and its original instruction, the agent's state page, and the game's
    socket-import stubs;
  - later, the game's C hooks.
  - GCI: `weapons.json` (weapon order and loadout slot lists, made by `RE-Work/gci/tools/weapontable.py` from
    your Siren.gamedb: names and indexes only) and `pads/` (launch pads, from `launchlinks.py`).
- `tools/build.py`: compiles, links (position-independent, no data sections), checks the hook against your EBOOT and
  writes an RPCS3 patch, and with `--elf-out` the patched program for a real PS3.
- `tools/patch_eboot.py`: puts an RPCS3 patch into a decrypted EBOOT.elf, checks that it is the right game version,
  shows where everything goes (`--verify`, `--diff`) and undoes it (`--revert`). Tests, on made-up programs:
  `python3 -m unittest discover -s tools -p "test_*.py"`.
- `bridge/`: the PC bridge (C#): relay protocol to the agent, BotBrain in the same process, map picked from where
  players spawn, bots walked on the nav mesh and moved by the game's own player update (relay type 9), the game's
  error reports printed and kept in `out/game-log.txt`. Run:
  `dotnet run --project bridge -c Release -- --game games/gci --maps <map packages> --bots 11` (`--game` is required; the
  game's adapter, `bridge/Adapters/`, is picked by `--adapter`, game.json bridge "adapter", or the folder's name).
  `--track FILE` writes every frame's people to a CSV (off by default); a health line is logged every 30 s
  (`--health-every S`, 0 off). The bridge speaks relay version 2 (batches and acks): the agent patch must be
  rebuilt from this tree (`tools/build.py`) to match.
- `tools/probe.py`: the earlier stand-in bridge (no brain). It prints heartbeats, decodes world records (`--game games/<game>`), keeps
  the latest snapshot in `out/world.json`, and carries peeks.
- `tools/peek.py`: reads guest memory from the running game through the agent (via probe.py), for adapter work.
- `tools/seat.py`: adds (`open <name>`) or removes (`close <seat>`) a bot seat in the running match (via probe.py).
- `tools/probe.py --bots N`: auto-join, keeps N bot seats in every match the host runs (see the probe's help).
- `tools/walk.py`: walks a seat in a circle around where it stands (via probe.py), to test seat moves.
- `docs/RELAY-PROTOCOL.md`: the agent ↔ bridge protocol.
- `docs/P2P-BOT-PLAYBOOK.md`: how to put bots into a peer-to-peer game, step by step, with GCI as the worked example.
- `runtime/mover.c`: the host-physics mover (seat message op 10): moves a bot from where the host has it against the
  host's own physics world with the engine's ray cast (game.json "mover"; the bridge uses it with bridge "mover"
  "enabled"). `tools/movertest.sh` runs it natively against a made-up world (walls, steps, falls, jumps, a roof).
  Its counters are on the state page: `mover_world` +0x22f0, `mover_moves` +0x22fc, `mover_fallbacks` +0x2300,
  `mover_rays` +0x2304, `mover_hits` +0x2308 (read with tools/moverwatch.py or peek.py; 0x20 lower in agents built
  before 2026-12-22). `tools/offline-match.sh <level>` plays a match without the game: bridge, brain and this mover on
  the level's own collision (tools/worldsim.c), counting bodies that leave the level or go through something.
- Before installing a patch: `PPC=<patch.yml> tools/movertest.sh` runs the mover's PowerPC code out of that patch
  (tools/ppcmover.c, 64-bit registers, every address checked). build.py also refuses code that may use a register's
  upper half as an address (tools/upperhalf.py).
  `tools/seattest.sh <patch.yml>` does the same for its seat_tick (tools/ppcseat.c): run both.
- `games/gci/body.json`: what a bot's body plays (animation and tree node by posture, direction and weapon) and each
  weapon's bloom, made from the game's files by `RE-Work/gci/tools/bodytables.py`; `bridge/Adapters/GciBody.cs` picks
  from it.
- `JOURNAL.md`: what was tried and what happened.

## Build

Needs clang and llvm-mc.

```
python3 tools/build.py games/gci --bridge <PC LAN ip>:31400 --eboot <decrypted EBOOT.elf> --out out/gci-agent.yml
```

Then put the entry from `out/gci-agent.yml` under the game's hash in RPCS3's `patches/imported_patch.yml` and
enable it. Run `python3 tools/probe.py --game games/gci` on the PC to see heartbeats and players, and
`python3 tools/peek.py <addr> <len>` to read game memory during a match.

## On a real PS3

You need a console that runs programs you signed yourself (custom firmware or HEN), and your own copy of the game. The
steps for signing depend on your tools and firmware; this repository has no keys and cannot do them.

1. Copy `EBOOT.BIN` of the installed game (with its update) to the PC and keep it safe. Decrypt it to `EBOOT.elf`,
   for example with RPCS3: *Utilities > Decrypt PS3 Binaries*.
2. Build the agent into it, with your PC's address:

   ```
   python3 tools/build.py games/gci --bridge <PC LAN ip>:31400 --eboot EBOOT.elf --elf-out patched.elf
   ```

   It stops when the program is not the version in `game.json`. With a finished patch file, without a compiler:
   `python3 tools/patch_eboot.py EBOOT.elf --patch gci-agent.yml --game games/gci --out patched.elf`.
3. Sign `patched.elf` as `EBOOT.BIN` with your usual tool (`make_fself`, `scetool`), with the settings of the original
   (content id, versions, program type), and put it in the place of the game's own.
4. Start the bridge on the PC, then the game, and host a match. Console and PC have to be on one network, and the PC's
   firewall has to let UDP 31400 in. `python3 tools/probe.py --game games/gci` shows whether heartbeats arrive.

To go back, put the `EBOOT.BIN` you kept in its place again. `patched.elf.json` lists every changed byte
(`--diff`), and `--revert` makes the original `EBOOT.elf` from it. Both files have parts of the game in them: keep them to
yourself.

## Games

- **Gotham City Impostors** (NPUB30252 1.06): milestone 1 passed live on 2026-12-07 (heartbeats from the host's
  server frame at 30 Hz). Milestone 1b passed live: every player's state, team, position, rotation and hit points
  each frame, plus peek. A match starts with one real player (`../RE-Work/gci/patches/bot-host-solo-launch.yml`).
  Milestone 2 (bot seats: `games/gci/seat.c`, relay messages 5-8): a seat joins and stays (live); team, spawn and
  moves are built and waiting for a live test. Reverse-engineering notes are in `../RE-Work/gci/NOTES.md`.

## A game's own pace

`games/<game>/brain.json` is that game's tuning for the brain (GCI: quick, see `BotBrain/docs/CHANGING-BEHAVIOUR.md`). A separate
BotBrain.Host needs it as `--tuning <file>`; the bridge's own brain takes the same option, and `tools/offline-match.sh` passes it.

## License

BotAgent is under the [Source First License 1.1](LICENSE.txt): free for personal, hobby and research use. Studios and other
companies need a commercial license. [LICENSING.md](LICENSING.md) says it in plain words, and
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) lists what it uses of others.

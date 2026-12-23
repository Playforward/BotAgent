using System.Net;
using System.Numerics;
using System.Text.Json;
using BotAgent.Bridge;
using BotAgent.Bridge.Adapters;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Maps;

// The PC half of the in-host body: speaks the relay protocol to the agent in the host's game and the attach
// protocol to BotBrain. It replaces tools/probe.py (and serves the same control port for peek.py, seat.py and
// walk.py, and keeps out/world.json).
//   --game DIR        the game's folder (games/<game>): world layout and the "bridge" section of game.json (required)
//   --adapter NAME    the game's adapter (default: game.json bridge "adapter", else the game folder's name)
//   --maps DIR        map packages (*.bbmap); this game's are picked by the game.json map prefix
//   --bots N          bots to seat in each match (default 11)
//   --port N          relay UDP port (default 31400); --control N  local tool port (default 31401)
//   --brain HOST:PORT use a running BotBrain.Host instead of one in this process
//   --record DIR      (in-process brain) record each match for BotBrain's viewer
//   --profile FILE    the game's BotBrain profile (default: game.json bridge "profile")
//   --out DIR         where world.json and game-log.txt go (default BotAgent/out; give offline runs their
//                     own, so they do not overwrite the live bridge's files that the peek tools read ids from)
//   --track FILE      also write every frame's people to FILE (CSV: ms, frame, id, state, position); off by default,
//                     as it grows by about 1 MB a minute
//   --health-every S  seconds between health lines (bots, relay batching, resends, stale controls; default 30, 0 off)

string? outDir = null;
string? gameDir = null, adapterName = null;
string mapsDir = "../medius-testserver/maps";
string? brainAt = null, recordDir = null, tuningPath = null, profilePath = null, trackPath = null;
int healthEvery = 30;
int bots = 11, port = 31400, controlPort = 31401;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--game": gameDir = args[++i]; break;
        case "--adapter": adapterName = args[++i]; break;
        case "--maps": mapsDir = args[++i]; break;
        case "--bots": bots = int.Parse(args[++i]); break;
        case "--port": port = int.Parse(args[++i]); break;
        case "--control": controlPort = int.Parse(args[++i]); break;
        case "--brain": brainAt = args[++i]; break;
        case "--record": recordDir = args[++i]; break;
        case "--tuning": tuningPath = args[++i]; break;
        case "--profile": profilePath = args[++i]; break;
        case "--out": outDir = args[++i]; break;
        case "--track": trackPath = args[++i]; break;
        case "--health-every": healthEvery = int.Parse(args[++i]); break;
        default:
            Console.Error.WriteLine($"unknown option {args[i]}");
            return 2;
    }
}

void Log(string text) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {text}");

if (gameDir is null)
{
    Console.Error.WriteLine("--game DIR is required (the game's folder under games/)");
    return 2;
}
GameSpace space = new(gameDir);
adapterName ??= space.AdapterName ?? Path.GetFileName(Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar));
if (GameAdapters.Create(adapterName) is null)
{
    Console.Error.WriteLine($"no game adapter \"{adapterName}\" (known: {string.Join(", ", GameAdapters.Names)})");
    return 2;
}
profilePath ??= space.ProfilePath ?? throw new InvalidDataException("no profile: pass --profile or set game.json bridge \"profile\"");
Profile profile = Profile.Load(profilePath);
List<GridMap> maps = MapPackageResolver.LoadAllFromDirectory(mapsDir, space.MapPrefix + "*.bbmap",
    m => m.Id.EndsWith(space.MapSuffix, StringComparison.Ordinal));
Log($"{maps.Count} map packages ({string.Join(", ", maps.Select(m => m.Id))}); profile {profile.Game}: walk {profile.Move.WalkMS} m/s, sprint {profile.Move.SprintMS} m/s");
if (maps.Count == 0)
    return 1;

string brainHost = "127.0.0.1";
int brainPort;
BrainServer? brain = null;
if (brainAt is null)
{
    brain = new BrainServer(new DirectoryMapStore(mapsDir), new BrainOptions { RecordDirectory = recordDir, TuningPath = tuningPath });
    brain.Log += text => Log($"brain: {text}");
    brainPort = brain.Start(IPAddress.Loopback, 0);
}
else
{
    brainHost = brainAt[..brainAt.LastIndexOf(':')];
    brainPort = int.Parse(brainAt[(brainAt.LastIndexOf(':') + 1)..]);
}

using Relay relay = new(port, controlPort);
relay.Log += Log;
object gate = new();
int shortRecordLogged = 0; // logged once: world records shorter than game.json's (an older agent build)
DateTime lastSnapshot = DateTime.MinValue;
MatchLifecycle lifecycle = new(space, maps, (map, players) =>
{
    Match m = new(space, profile, map, relay, bots, GameAdapters.Create(adapterName)!);
    m.Log += Log;
    if (!m.Start(brainHost, brainPort, players, reconnect: brain is null)) // a separate BotBrain.Host can restart mid-match
    {
        m.Dispose();
        return null;
    }
    return m;
}, Log);
string snapshot = Path.GetFullPath(Path.Combine(outDir ?? Path.Combine(gameDir, "..", "..", "out"), "world.json")); // as probe.py: BotAgent/out
Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(snapshot))!);
// --track: every frame's people (not seats), for measuring the game's own movement (a trampoline bounce, a fall):
// time ms, frame, id, state, position in game units. Rewritten each run; none without --track.
using StreamWriter? track = trackPath is null ? null : new(trackPath, append: false) { AutoFlush = false };
track?.WriteLine("ms,frame,id,state,x,y,z");
System.Diagnostics.Stopwatch trackClock = System.Diagnostics.Stopwatch.StartNew();
long trackFlushed = 0;

relay.Heartbeat += (frame, context, err) =>
{
    if (frame % 300 == 0 || err != 0)
        Log($"heartbeat frame {frame}" + (err != 0 ? $" socket error {err:#x}" : ""));
};
relay.SeatReplied += r =>
{
    Log($"seat reply request {r.Request} {r.Op} seat 0x{r.Seat:x8} status {r.Status} state {r.State} detail {r.Detail}");
    lock (gate)
        lifecycle.OnSeatReply(r);
};
relay.World += (frame, data, count, size) =>
{
    if (size > space.RecordSize || size < space.MinRecordSize)
    {
        Log($"world record size {size}, game.json says {space.RecordSize}; not decoding");
        return;
    }
    if (size < space.RecordSize && Interlocked.Exchange(ref shortRecordLogged, 1) == 0)
        Log($"world record size {size}, game.json says {space.RecordSize}: an agent built before the last fields; those read as absent (rebuild with tools/build.py)");
    PlayerRecord[] players = new PlayerRecord[count];
    for (int i = 0; i < count; i++)
        players[i] = space.Decode(data.Span.Slice(i * size, size));
    DateTime now = DateTime.UtcNow;
    lock (gate)
    {
        lifecycle.OnWorld(frame, players, now);
        long ms = trackClock.ElapsedMilliseconds;
        if (track is not null)
        {
            foreach (PlayerRecord p in players)
                if (!p.IsSeat)
                    track.WriteLine($"{ms},{frame},{p.Id:x8},{p.State},{p.Pos.X:F1},{p.Pos.Y:F1},{p.Pos.Z:F1}");
            if (ms - trackFlushed >= 1000)
            {
                trackFlushed = ms;
                track.Flush();
            }
        }
        if ((now - lastSnapshot).TotalSeconds >= 1)
        {
            lastSnapshot = now;
            WriteSnapshot(snapshot, frame, players);
        }
    }
};
// The game's own error reports (agent log hooks): each new text is printed once, then how often it came again.
Dictionary<string, int> seenLogs = [];
DateTime lastLogSummary = DateTime.UtcNow;
string gameLogPath = Path.GetFullPath(Path.Combine(outDir ?? Path.Combine(gameDir, "..", "..", "out"), "game-log.txt"));
relay.GameLogs += (logs, dropped) =>
{
    lock (seenLogs)
    {
        using StreamWriter file = File.AppendText(gameLogPath);
        foreach (GameLog l in logs)
        {
            string source = l.Source < space.LogHooks.Count ? space.LogHooks[l.Source] : $"hook {l.Source}";
            string key = $"{source} 0x{l.Caller:x8} {l.Text}";
            file.WriteLine($"{DateTime.Now:HH:mm:ss} frame {l.Frame} {key}");
            if (seenLogs.TryGetValue(key, out int n))
                seenLogs[key] = n + 1;
            else
            {
                seenLogs[key] = 1;
                Log($"game log [{source}] from 0x{l.Caller:x8}: {l.Text}");
            }
        }
        if (dropped > 0)
            Log($"game log: the agent dropped {dropped} reports (its ring was full)");
        if ((DateTime.UtcNow - lastLogSummary).TotalSeconds >= 30)
        {
            lastLogSummary = DateTime.UtcNow;
            foreach ((string key, int n) in seenLogs.Where(kv => kv.Value > 1))
                Log($"game log x{n}: {key}");
        }
    }
};
relay.Start();
// Health: bots, the relay's packing and resends, controls held neutral, the world's age; every --health-every s.
using Timer? health = healthEvery <= 0 ? null : new Timer(_ =>
{
    RelayStats r = relay.Stats;
    string bots;
    lock (gate)
        bots = lifecycle.CurrentMatch?.Health() is { } h
            ? $"{h.Seated} seated, {h.Alive} alive, {h.StaleControls} ticks held neutral (no fresh control), world {h.WorldAgeMs} ms old"
            : "no match";
    Log($"health: {bots}; relay {r.Packets} packets, {r.Messages} seat messages in {r.Batches} batches ({(r.Batches > 0 ? (double)r.Messages / r.Batches : 0):0.0} a batch), "
        + $"{r.Reliable} reliable, {r.Acks} acked, {r.Retries} resent, {r.GaveUp} given up, {relay.Unacked} waiting, {r.CloseRetries} close resends");
}, null, healthEvery * 1000, healthEvery * 1000);
using Timer silence = new(_ =>
{
    lock (gate)
        lifecycle.Tick(DateTime.UtcNow);
}, null, 1000, 1000);
Log($"relay on UDP {port}, tools on 127.0.0.1:{controlPort}, brain at {brainHost}:{brainPort}, {bots} bots a match, adapter {adapterName}, " +
    (space.MoveByMessages ? "bots move by player updates" : "bots move by memory writes"));
Thread.Sleep(Timeout.Infinite);
return 0;

// Snapshot helper.

static void WriteSnapshot(string path, uint frame, PlayerRecord[] players)
{
    var list = players.Select(p => new Dictionary<string, object>
    {
        ["id"] = $"0x{p.Id:x8}",
        ["state"] = p.State,
        ["team"] = p.Team,
        ["pos"] = new[] { Math.Round(p.Pos.X, 2), Math.Round(p.Pos.Y, 2), Math.Round(p.Pos.Z, 2) },
        ["rot"] = new[] { Math.Round(p.Rot.X, 2), Math.Round(p.Rot.Y, 2), Math.Round(p.Rot.Z, 2), Math.Round(p.Rot.W, 2) },
        ["hp"] = p.Hp,
        ["hp_max"] = p.HpMax,
        ["client"] = p.Client,
        ["net"] = p.Net,
        ["weapon"] = $"0x{p.Weapon:x8}",
        ["weapon_cached"] = $"0x{p.WeaponCached:x8}",
        ["weapon_slot"] = p.WeaponSlot,
    });
    try
    {
        File.WriteAllText(path, JsonSerializer.Serialize(new { frame, time = DateTime.Now.ToString("HH:mm:ss"), players = list },
            new JsonSerializerOptions { WriteIndented = true }));
    }
    catch (IOException)
    {
    }
}

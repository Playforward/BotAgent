using BotBrain.BodyKit;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using BotAgent.Bridge;
using BotAgent.Bridge.Adapters;
using BotBrain.MapTool;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotAgent.Bridge.Tests;

public sealed class BridgePhase1Tests
{
    private const string GciDir = "/home/euler/Documents/projects/BotAgent/games/gci";

    private static GameSpace GciSpace() => new(GciDir);

    private static Profile TestProfile() => new()
    {
        Game = "gci",
        Look = new LookSpec(),
        Move = new MoveSpec { WalkMS = 5f, SprintMS = 7.5f },
        Guns =
        [
            new Profile.GunSpec
            {
                Label = "rifle",
                Item = new ItemSheet
                {
                    Id = 1,
                    Class = "rifle",
                    Fire = "auto",
                    Mag = 30,
                    ReloadS = 2f,
                    RoundsPerS = 10,
                    RangeM = [2, 80],
                },
            },
        ],
    };

    private static GridMap BuildMap(string id, Vector2 spawnBrain)
    {
        float x0 = spawnBrain.X - 50, x1 = spawnBrain.X + 50;
        float y0 = spawnBrain.Y - 50, y1 = spawnBrain.Y + 50;
        TriangleMesh mesh = new(
            [new(x0, y0, 0), new(x1, y0, 0), new(x1, y1, 0), new(x0, y1, 0)],
            [0, 1, 2, 0, 2, 3]);
        return MeshMapBuilder.Build(id, mesh, [new MapSeed(new(spawnBrain.X, spawnBrain.Y, 0.5f), 0, 1)],
            new MeshMapOptions { CellSize = 2f }, out _);
    }

    private static List<ObserveFrame> DecodeObserves(List<(MessageType Type, byte[] Payload)> frames)
    {
        List<ObserveFrame> list = [];
        foreach ((MessageType t, byte[] p) in frames)
        {
            if (t != MessageType.Observe)
                continue;
            ObserveFrame f = new();
            f.Decode(p);
            list.Add(f);
        }
        return list;
    }

    private static List<(int Index, EventBatch Batch)> DecodeEvents(List<(MessageType Type, byte[] Payload)> frames)
    {
        List<(int, EventBatch)> list = [];
        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i].Type != MessageType.Event)
                continue;
            EventBatch b = new();
            b.Decode(frames[i].Payload);
            list.Add((i, b));
        }
        return list;
    }

    /// <summary>
    /// WO-2026-12-14 A.4: attached to a separate BotBrain.Host that restarts
    /// mid-match, the bridge gets the link back by itself, asks the new world
    /// for the same slots, and the new world's bot takes over the seat already
    /// in the game: no second seat opened, none closed.
    /// </summary>
    [Fact]
    public void A_bridge_on_an_external_brain_keeps_its_seats_through_a_brain_restart()
    {
        GameSpace space = GciSpace();
        GridMap map = BuildMap("mp_bridge_relink", new Vector2(0, 0));
        Fakes.FakeRelay relay = new(0x100u);
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using ManualResetEventSlim drop = new(false);
        List<int> reoffered = [];
        bool stop = false;
        Thread brain = new(() =>
        {
            try
            {
                using (TcpClient first = listener.AcceptTcpClient())
                {
                    FrameStream frames = new(first.GetStream());
                    while (frames.Read(out MessageType type, out ReadOnlyMemory<byte> _))
                    {
                        if (type == MessageType.Hello)
                            frames.WriteJson(MessageType.Welcome, new Welcome { WorldId = 1, MapLoaded = true });
                        else if (type == MessageType.Seats)
                        {
                            frames.WriteJson(MessageType.SeatTake, new SeatTake { Slot = 0, Name = "Before", AccountId = "acct-before" });
                            break;
                        }
                    }
                    drop.Wait(5000);
                    first.Client.Close(); // the Host process is gone
                }
                using TcpClient second = listener.AcceptTcpClient();
                using FrameStream again = new(second.GetStream());
                while (!Volatile.Read(ref stop) && again.Read(out MessageType type, out ReadOnlyMemory<byte> payload))
                {
                    if (type == MessageType.Hello)
                        again.WriteJson(MessageType.Welcome, new Welcome { WorldId = 2, MapLoaded = true });
                    else if (type == MessageType.Seats)
                    {
                        SeatsMessage seats = Json.Decode<SeatsMessage>(payload.ToArray());
                        lock (reoffered)
                            reoffered.AddRange(seats.Slots.Select(x => x.Slot));
                        again.WriteJson(MessageType.SeatTake, new SeatTake { Slot = 0, Name = "After", AccountId = "acct-after" });
                    }
                    else if (type == MessageType.Bye)
                        break;
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException)
            {
            }
        }) { IsBackground = true };
        brain.Start();

        List<string> log = [];
        using Match match = new(space, TestProfile(), map, relay, bots: 1, new GciAdapter());
        match.Log += line => { lock (log) log.Add(line); };
        relay.TargetMatch = match;
        try
        {
            Assert.True(match.Start("127.0.0.1", port, [], reconnect: true));
            Assert.True(SpinWait.SpinUntil(() => relay.OpenedSeats.Count == 1, 8000), "the bot's seat never opened");
            Thread.Sleep(300); // the seat reply lands on the bot

            drop.Set();
            Assert.True(SpinWait.SpinUntil(() => { lock (log) return log.Any(l => l.Contains("After takes over seat 0x00000100")); }, 10000),
                "the new world's bot did not take over the seat: " + string.Join(" | ", log));
            lock (reoffered)
                Assert.Equal([0], reoffered);
            Thread.Sleep(300);
            Assert.Single(relay.OpenedSeats);
            Assert.Empty(relay.ClosedSeats);
        }
        finally
        {
            Volatile.Write(ref stop, true);
            drop.Set();
        }
    }

    [Fact]
    public void PartD_synthesizes_shot_damage_and_death_events_after_observe()
    {
        GameSpace space = GciSpace();
        GridMap map = BuildMap("mp_bridge_test", new Vector2(0, 0));
        Fakes.FakeRelay relay = new(0x100u);
        using Fakes.FakeBrainServer brain = new();
        brain.Start(1);

        using Match match = new(space, TestProfile(), map, relay, bots: 1, new GciAdapter());
        relay.TargetMatch = match;

        byte alive = (byte)space.AliveState;
        byte dead = 0;
        Vector3 shooterGamePos = space.ToGame(new Vector2(0, 0), 0);
        Vector3 victimGamePos = space.ToGame(new Vector2(10, 0), 0);
        Quaternion faceEast = GameSpace.GameRotation(0f); // brain +X toward (10, 0)

        PlayerRecord Shooter(byte firing, uint ammo) => new(1001, alive, Team: 1, shooterGamePos, faceEast, 100, 100, Client: 0, Net: 1, Weapon: 55, Ammo: ammo, Firing: firing);
        PlayerRecord Victim(byte state, float hp) => new(1002, state, Team: 0, victimGamePos, faceEast, hp, 100, Client: 0, Net: 2);
        PlayerRecord BotSeat() => new(1003, alive, Team: 0, space.ToGame(new Vector2(2, 2), 0), faceEast, 100, 100, Client: 0x100u, Net: 0, Weapon: 55);

        PlayerRecord[] initial = [Shooter(0, 30), Victim(alive, 100), BotSeat()];
        Assert.True(match.Start("127.0.0.1", brain.Port, initial));
        match.OnWorld(initial);

        // Wait until the first Observe arrives so _prevEntities is seeded and the bot seat is active.
        Assert.True(SpinWait.SpinUntil(() => DecodeObserves(brain.Snapshot()).Count >= 2, 3000));

        // 1. Hold fire on the bot + have shooter fire (Firing = 1) + drop victim HP 100 -> 60.
        brain.SendAct(new ActRecord { Slot = 0, Held = 1 });
        match.OnWorld([Shooter(1, 29), Victim(alive, 60), BotSeat()]);
        Thread.Sleep(150);

        // 2. Kill the victim (alive -> dead).
        match.OnWorld([Shooter(0, 29), Victim(dead, 0), BotSeat()]);
        Thread.Sleep(150);

        List<(MessageType Type, byte[] Payload)> frames = brain.Snapshot();
        List<(int Index, EventBatch Batch)> events = DecodeEvents(frames);
        List<EventRecord> all = [.. events.SelectMany(e => e.Batch.Events.Take(e.Batch.Count))];

        // Every Event frame must immediately follow an Observe frame in the stream.
        Assert.NotEmpty(events);
        Assert.All(events, e =>
        {
            Assert.True(e.Index > 0);
            Assert.Equal(MessageType.Observe, frames[e.Index - 1].Type);
        });

        Assert.Contains(all, e => e.Kind == EventKind.Shot && e.A == 1001); // human shot
        Assert.Contains(all, e => e.Kind == EventKind.Shot && e.A == 1003); // bot shot
        EventRecord[] damages = [.. all.Where(e => e.Kind == EventKind.Damage && e.A == 1002)];
        Assert.Equal(2, damages.Length);
        EventRecord dmg = damages[0];
        Assert.Equal(1001u, dmg.B);
        Assert.InRange(dmg.Value, 39.9f, 40.1f);
        Assert.InRange(dmg.X, -1.01f, -0.99f); // unit vector from victim (10,0) toward shooter (0,0) = (-1, 0, 0)
        Assert.InRange(MathF.Abs(dmg.Y), 0f, 0.01f);
        Assert.InRange(damages[1].Value, 59.9f, 60.1f);

        EventRecord death = Assert.Single(all, e => e.Kind == EventKind.Death && e.A == 1002);
        Assert.Equal(1001u, death.B);
    }

    [Fact]
    public void PartE_human_velocity_clamped_on_teleport_or_respawn_and_pitch_extracted()
    {
        // Pitch extraction check
        Assert.Equal(0f, GameSpace.BrainPitch(GameSpace.GameRotation(0.8f)), 3);
        Quaternion pitchedUp = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.35f);
        Assert.InRange(GameSpace.BrainPitch(pitchedUp), 0.34f, 0.36f);

        GameSpace space = GciSpace();
        GridMap map = BuildMap("mp_vel_test", new Vector2(0, 0));
        Fakes.FakeRelay relay = new(0x200u);
        using Fakes.FakeBrainServer brain = new();
        brain.Start(1);
        using Match match = new(space, TestProfile(), map, relay, bots: 1, new GciAdapter());
        relay.TargetMatch = match;

        byte alive = (byte)space.AliveState;
        PlayerRecord HumanAt(byte state, float brainX, Quaternion rot) =>
            new(5001, state, 0, space.ToGame(new Vector2(brainX, 0), 0), rot, 100, 100, Client: 0, Net: 10);

        PlayerRecord[] start = [HumanAt(alive, 0f, pitchedUp)];
        Assert.True(match.Start("127.0.0.1", brain.Port, start));
        match.OnWorld(start);
        Assert.True(SpinWait.SpinUntil(() => DecodeObserves(brain.Snapshot()).Count >= 1, 3000));

        // Normal walking move: ~0.3 m over ~100 ms -> non-zero human velocity under MaxHumanSpeedMs.
        Thread.Sleep(100);
        match.OnWorld([HumanAt(alive, 0.3f, pitchedUp)]);
        Thread.Sleep(80);
        ObserveFrame afterMove = DecodeObserves(brain.Snapshot())[^1];
        EntityRecord humanMoved = afterMove.Entities.Take(afterMove.EntityCount).Single(e => e.Id == 5001);
        Assert.InRange(humanMoved.Vx, 0.5f, Match.MaxHumanSpeedMs);
        Assert.InRange(humanMoved.Pitch, 0.34f, 0.36f);

        // Teleport > 12 m in a single tick -> clamped to zero velocity.
        Thread.Sleep(80);
        match.OnWorld([HumanAt(alive, 30f, pitchedUp)]);
        Thread.Sleep(80);
        ObserveFrame afterTeleport = DecodeObserves(brain.Snapshot())[^1];
        EntityRecord humanTeleport = afterTeleport.Entities.Take(afterTeleport.EntityCount).Single(e => e.Id == 5001);
        Assert.Equal(0f, humanTeleport.Vx, 3);
        Assert.Equal(0f, humanTeleport.Vy, 3);

        // Death then respawn elsewhere -> zero velocity.
        match.OnWorld([HumanAt(0, 30f, pitchedUp)]);
        Thread.Sleep(80);
        match.OnWorld([HumanAt(alive, 33f, pitchedUp)]);
        Thread.Sleep(80);
        ObserveFrame afterRespawn = DecodeObserves(brain.Snapshot())[^1];
        EntityRecord humanRespawn = afterRespawn.Entities.Take(afterRespawn.EntityCount).Single(e => e.Id == 5001);
        Assert.Equal(0f, humanRespawn.Vx, 3);
        Assert.Equal(0f, humanRespawn.Vy, 3);
    }

    [Fact]
    public void PartE_match_dispose_closes_open_seats_sends_empty_bye_and_joins_threads()
    {
        GameSpace space = GciSpace();
        GridMap map = BuildMap("mp_dispose_test", new Vector2(0, 0));
        Fakes.FakeRelay relay = new(0x301u, 0x302u);
        using Fakes.FakeBrainServer brain = new();
        brain.Start(2);

        Match match = new(space, TestProfile(), map, relay, bots: 2, new GciAdapter());
        relay.TargetMatch = match;
        Assert.True(match.Start("127.0.0.1", brain.Port, []));

        // Wait until both seats have been requested and granted via FakeRelay.
        Assert.True(SpinWait.SpinUntil(() => relay.OpenedSeats.Count == 2, 3000));
        Thread.Sleep(80);

        match.Dispose();
        match.Dispose(); // verify idempotency

        Assert.True(brain.ByeReceived.Wait(2000, TestContext.Current.CancellationToken), "expected empty Bye frame on Dispose");
        (MessageType Type, byte[] Payload) bye = brain.Snapshot().Single(f => f.Type == MessageType.Bye);
        Assert.Empty(bye.Payload);
        Assert.Equal([0x301u, 0x302u], relay.ClosedSeats.Order());
    }

    [Fact]
    public void PartE_fast_map_switch_detection_resets_immediately_without_waiting_10s()
    {
        GameSpace space = GciSpace();
        GridMap mapA = BuildMap("mp_map_a", new Vector2(0, 0));
        GridMap mapB = BuildMap("mp_map_b", new Vector2(500, 500));
        Fakes.FakeRelay relay = new();
        List<GridMap> startedMaps = [];

        DateTime t0 = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        MatchLifecycle lifecycle = new(space, [mapA, mapB], (m, _) =>
        {
            startedMaps.Add(m);
            return new Match(space, TestProfile(), m, relay, bots: 0, new GciAdapter());
        });

        byte alive = (byte)space.AliveState;
        byte dead = 0;

        // Spawn a human on Map A -> opens Match on Map A immediately.
        PlayerRecord hA_dead = new(1, dead, 0, space.ToGame(new Vector2(0, 0), 0), Quaternion.Identity, 0, 100, 0, 1);
        PlayerRecord hA_alive = new(1, alive, 0, space.ToGame(new Vector2(0, 0), 0), Quaternion.Identity, 100, 100, 0, 1);
        lifecycle.OnWorld(1, [hA_dead], t0);
        lifecycle.OnWorld(2, [hA_alive], t0.AddMilliseconds(50));

        Assert.NotNull(lifecycle.CurrentMatch);
        Assert.Same(mapA, lifecycle.CurrentMatch!.Map);
        Assert.Equal(0, lifecycle.ResetCount);

        // Just 200 ms later (well under 10 s), switch to Map B with fresh entity IDs at (500, 500).
        PlayerRecord hB_dead = new(201, dead, 0, space.ToGame(new Vector2(500, 500), 0), Quaternion.Identity, 0, 100, 0, 2);
        PlayerRecord hB_alive = new(201, alive, 0, space.ToGame(new Vector2(500, 500), 0), Quaternion.Identity, 100, 100, 0, 2);
        lifecycle.OnWorld(3, [hB_dead], t0.AddMilliseconds(250));
        Assert.Equal(1, lifecycle.ResetCount); // complete entity-ID turnover reset immediately

        lifecycle.OnWorld(4, [hB_alive], t0.AddMilliseconds(300));
        Assert.NotNull(lifecycle.CurrentMatch);
        Assert.Same(mapB, lifecycle.CurrentMatch!.Map);

        // Agent frame regression (4 -> 1) within 100 ms also triggers immediate reset.
        lifecycle.OnWorld(1, [hB_dead], t0.AddMilliseconds(400));
        Assert.Equal(2, lifecycle.ResetCount);

        lifecycle.CurrentMatch?.Dispose();
    }
}

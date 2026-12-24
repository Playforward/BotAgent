using BotBrain.BodyKit;
using System.Buffers.Binary;
using System.Numerics;
using BotAgent.Bridge;
using BotAgent.Bridge.Adapters;
using BotBrain.MapTool;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotAgent.Bridge.Tests;

/// <summary>
/// Bots hear people shoot (2026-12-17): GCI's world field "fired_at" (the game's time of a player's last loud shot,
/// player +0x9a0) becomes Shot events for the brain, whose hearing (World.Perception.cs OnShot) does the rest.
/// </summary>
public sealed class HearingTests
{
    private const string GciDir = "/home/euler/Documents/projects/BotAgent/games/gci";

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
                Item = new ItemSheet { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2f, RoundsPerS = 10, RangeM = [2, 80] },
            },
        ],
    };

    private static GridMap BuildMap(string id)
    {
        TriangleMesh mesh = new([new(-50, -50, 0), new(50, -50, 0), new(50, 50, 0), new(-50, 50, 0)], [0, 1, 2, 0, 2, 3]);
        return MeshMapBuilder.Build(id, mesh, [new MapSeed(new(0, 0, 0.5f), 0, 1)], new MeshMapOptions { CellSize = 2f }, out _);
    }

    private static List<EventRecord> Events(List<(MessageType Type, byte[] Payload)> frames)
    {
        List<EventRecord> all = [];
        foreach ((MessageType t, byte[] p) in frames)
        {
            if (t != MessageType.Event)
                continue;
            EventBatch b = new();
            b.Decode(p);
            all.AddRange(b.Events.Take(b.Count));
        }
        return all;
    }

    [Fact]
    public void Gci_world_has_fired_at_last_as_f64_and_older_shorter_records_still_decode()
    {
        GameSpace space = new(GciDir);
        // fired_at comes before the last two fields (client_pos and view_rot, 12 + 16 bytes): new fields are only added at
        // the end, so an older agent's records decode.
        const int After = 28;
        byte[] rec = new byte[space.RecordSize];
        BinaryPrimitives.WriteUInt32BigEndian(rec, 0x1234);
        BinaryPrimitives.WriteDoubleBigEndian(rec.AsSpan(space.RecordSize - 8 - After), 812.25);
        Assert.Equal(812.25, space.Decode(rec).FiredAt);

        // An agent built before those two still tells it.
        Assert.Equal(812.25, space.Decode(rec.AsSpan(0, space.RecordSize - After)).FiredAt);
        Assert.Equal(default, space.Decode(rec.AsSpan(0, space.RecordSize - After)).ClientPos);
        // An agent built before fired_at sends 8 bytes fewer: everything else decodes, fired_at reads absent.
        Assert.True(space.MinRecordSize <= space.RecordSize - 8 - After);
        PlayerRecord older = space.Decode(rec.AsSpan(0, space.RecordSize - 8 - After));
        Assert.Equal(0x1234u, older.Id);
        Assert.Equal(0.0, older.FiredAt);
    }

    [Fact]
    public void A_person_whose_fired_at_moves_on_makes_shot_events_and_only_then()
    {
        GameSpace space = new(GciDir);
        Fakes.FakeRelay relay = new(0x100u);
        using Fakes.FakeBrainServer brain = new();
        brain.Start(1);
        using Match match = new(space, TestProfile(), BuildMap("mp_hearing_test"), relay, bots: 1, new GciAdapter());
        relay.TargetMatch = match;
        List<string> log = [];
        match.Log += t => { lock (log) log.Add(t); };

        byte alive = (byte)space.AliveState;
        Quaternion rot = GameSpace.GameRotation(0f);
        PlayerRecord Person(double firedAt) =>
            new(1001, alive, Team: 1, space.ToGame(new Vector2(0, 0), 1f), rot, 100, 100, Client: 0, Net: 1, Weapon: 55, FiredAt: firedAt) /* a standing body's middle */;
        PlayerRecord Seat() =>
            new(1003, alive, Team: 0, space.ToGame(new Vector2(20, 0), 0), rot, 100, 100, Client: 0x100u, Net: 0, Weapon: 55);

        // The first frame only seeds what the bridge knew before: a person seen with a shot time from before is not a shot.
        PlayerRecord[] first = [Person(400.0), Seat()];
        Assert.True(match.Start("127.0.0.1", brain.Port, first));
        match.OnWorld(first);
        Assert.True(SpinWait.SpinUntil(() => brain.Snapshot().Count(f => f.Type == MessageType.Observe) >= 2, 3000));

        foreach (double t in new[] { 400.0, 412.5, 412.5, 412.8, 3.0 })
        {
            // the same; a shot; the same again; a shot; going back (a reset, not a shot)
            match.OnWorld([Person(t), Seat()]);
            Thread.Sleep(150);
        }

        List<EventRecord> shots = [.. Events(brain.Snapshot()).Where(e => e.Kind == EventKind.Shot && e.A == 1001)];
        Assert.Equal(2, shots.Count);
        // From the person's eye (the game's eye height over its feet), where the brain hears it.
        Assert.All(shots, s => Assert.InRange(s.X, -0.01f, 0.01f));
        Assert.All(shots, s => Assert.True(s.Z > 0.5f));
        lock (log)
            Assert.Contains(log, l => l.Contains("person 0x000003e9") && l.Contains("shot event 1") && l.Contains("game time 412.50"));
    }
}

using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using BotAgent.Bridge.Adapters;
using BotBrain.Core;
using BotBrain.Core.Loadouts;
using BotBrain.MapTool;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotAgent.Bridge.Tests;

/// <summary>
/// WO-2026-12-14 GCI (2026-12-15): the player update's on-ground and crouch bits, the shot's bloom from a bot's
/// state, and bots' own loadouts built by the brain's planner from the catalog GCI declares (no longer the host's gun).
/// </summary>
public sealed class GciGameplayTests
{
    private const string GciDir = "/home/euler/Documents/projects/BotAgent/games/gci";

    /// <summary>A bridge host with no match behind it: messages, choices and loadout states are collected; peeks are
    /// answered at once from <see cref="Memory"/>.</summary>
    private sealed class FakeHost(GameSpace space, Profile profile, GridMap map) : IBridgeHost
    {
        public readonly List<(BridgeBot Bot, SeatMessage Message, bool Reliable)> Sent = [];
        public readonly List<ChoiceMessage> Choices = [];
        public readonly List<LoadoutStateMessage> States = [];
        public readonly List<string> Logs = [];
        public readonly Dictionary<uint, byte[]> Memory = [];
        public List<PlayerRecord> Players = [];
        public long Now = 10_000;

        public GameSpace Space => space;
        public Profile Profile => profile;
        public GridMap Map => map;
        public IReadOnlyList<PlayerRecord> World => Players;
        public long NowMs => Now;
        public Random Random { get; } = new(1);
        public uint BitOf(string action) => 0;
        public void Send(BridgeBot bot, SeatMessage message, bool reliable = false)
        {
            Sent.Add((bot, message, reliable));
        }
        public void SendChoice(ChoiceMessage choice) => Choices.Add(choice);
        public void SendLoadoutState(LoadoutStateMessage state) => States.Add(state);
        public void Shot(BridgeBot bot, PlayerRecord player, Vector3 eye, Vector3 aim) { }
        public void Log(string text) => Logs.Add(text);
        public void Peek(uint addr, ushort len, Action<byte[]> reply)
        {
            if (Memory.TryGetValue(addr, out byte[]? d))
                reply(d);
        }
    }

    private static GridMap BuildMap(string id)
    {
        TriangleMesh mesh = new([new(-50, -50, 0), new(50, -50, 0), new(50, 50, 0), new(-50, 50, 0)], [0, 1, 2, 0, 2, 3]);
        return MeshMapBuilder.Build(id, mesh, [new MapSeed(new(0, 0, 0.5f), 0, 1)], new MeshMapOptions { CellSize = 2f }, out _);
    }

    /// <summary>The ops of a seat message as (op, n, arg, payload offset) with the raw bytes.</summary>
    private static List<(byte Op, byte N, ushort Arg, int At)> Ops(SeatMessage m)
    {
        ReadOnlySpan<byte> d = m.Ops;
        List<(byte, byte, ushort, int)> ops = [];
        int o = 0;
        while (o < d.Length)
        {
            byte op = d[o], n = d[o + 1];
            ushort arg = BinaryPrimitives.ReadUInt16BigEndian(d[(o + 2)..]);
            ops.Add((op, n, arg, o));
            o += op switch
            {
                1 => 8,
                2 => 4 + ((((arg + 7) / 8) + 3) & ~3),
                3 => 20,
                4 => 4 + ((d[(o + 4)..].IndexOf((byte)0) + 1 + 3) & ~3),
                5 or 6 or 7 => 4,
                8 => 4 + ((arg + 3) & ~3),
                9 => 8 + ((BinaryPrimitives.ReadUInt16BigEndian(d[(o + 4)..]) + 3) & ~3),
                10 => 32,
                _ => throw new InvalidDataException($"op {op}"),
            };
        }
        return ops;
    }

    private static uint BitsValue(SeatMessage m, (byte Op, byte N, ushort Arg, int At) op) => BinaryPrimitives.ReadUInt32BigEndian(m.Ops[(op.At + 4)..]);

    [Fact]
    public void A_bot_falling_with_no_floor_under_it_is_put_back_where_it_last_stood_not_left_under_the_map()
    {
        // Live 2026-12-15: bots fell out of the map and through walls (flights with no landing on the mesh, falls
        // past the level's bottom). A fall with no floor met goes back to the last spot on the mesh.
        GameSpace space = new(GciDir);
        GridMap map = BotBrain.BodyKit.MapPackageResolver.LoadAllFromDirectory("/home/euler/Documents/projects/medius-testserver/maps", "gci_crimealley_tdm*.bbmap").Single();
        FakeHost host = new(space, Profile.Load(space.ProfilePath!), map);
        GciAdapter gci = new();
        gci.Attach(host);
        BridgeBot bot = new(0, "Faller", 0) { Alive = true };
        // Where it last stood: by Crime Alley's CareStation00 (game units, cm, y up).
        Assert.True(map.Nav!.Floor(space.ToBrain(new Vector3(-1200f, -1965f, 1100f)), out long polygon, out Vector3 floor));
        bot.LastGood = floor;
        bot.LastGoodPolygon = polygon;
        // Pushed far under the level: it falls, meets no floor, and is put back.
        bot.Position = new Vector2(floor.X, floor.Y);
        bot.Height = floor.Z - 30f;
        gci.OnCorrected(bot, onFloor: false);
        Assert.True(bot.InAir);
        for (int i = 0; i < 300 && bot.InAir; i++)
            gci.Traverse(bot, Vector2.Zero, bot.Position);
        Assert.False(bot.InAir);
        Assert.Equal(1, bot.PutBack);
        Assert.Equal(polygon, bot.Polygon);
        Assert.True(Vector3.Distance(new Vector3(bot.Position, bot.Height), floor) < 1e-3f);
        Assert.Contains(host.Logs, l => l.Contains("put back where it last stood"));
    }

    [Fact]
    public void The_player_update_sets_on_ground_when_not_in_a_flight_and_crouched_only_when_asked()
    {
        GameSpace space = new(GciDir);
        SeatMessage m = new();
        (uint A, uint B, uint C) Tail(bool airborne, bool crouched)
        {
            GciPlayerUpdate.Build(m, space, new Vector3(100, 50, 200), Vector3.Zero, Quaternion.Identity, null, airborne, crouched);
            var ops = Ops(m);
            // The last four: A, B, C (1 bit each), then the u8.
            var tail = ops[^4..];
            Assert.All(tail, o => Assert.Equal(1, o.Op));
            Assert.Equal([1, 1, 1, 8], tail.Select(o => (int)o.N));
            return (BitsValue(m, tail[0]), BitsValue(m, tail[1]), BitsValue(m, tail[2]));
        }

        Assert.Equal((1u, 0u, 0u), Tail(airborne: false, crouched: false));
        Assert.Equal((0u, 0u, 0u), Tail(airborne: true, crouched: false));
        Assert.Equal((1u, 1u, 0u), Tail(airborne: false, crouched: true));
        Assert.Equal((0u, 0u, 0u), Tail(airborne: true, crouched: true)); // no crouching in the air
    }

    [Fact]
    public void With_the_mover_the_player_update_sends_velocity_and_the_tick_and_lets_the_host_write_position_and_on_ground()
    {
        GameSpace space = new(GciDir) { Mover = true };
        SeatMessage m = new();
        Vector3 pos = new(100, 50, 200), vel = new(300, 900, -150);
        GciPlayerUpdate.Build(m, space, pos, vel, Quaternion.Identity, null, dt: 0.05f, inFlight: true);
        var ops = Ops(m);
        int at = ops.FindIndex(o => o.Op == 10);
        Assert.True(at > 0);
        Assert.Equal(5, ops[at - 1].Op); // the movement code value comes first
        var move = ops[at];
        // In a flight the bridge runs: airborne (its vertical speed stands), and the agent writes the on-ground bit.
        Assert.Equal(SeatMessage.MoveAirborne | SeatMessage.MoveGroundBit, move.N);
        float F(int i) => BinaryPrimitives.ReadSingleBigEndian(m.Ops[(move.At + 4 + 4 * i)..]);
        Assert.Equal([100f, 50f, 200f, 300f, 900f, -150f, 0.05f], Enumerable.Range(0, 7).Select(F));
        // Then B, C (1 bit each) and the u8: A is the agent's.
        var tail = ops[(at + 1)..];
        Assert.Equal([1, 1, 8], tail.Select(o => (int)o.N));
        Assert.All(tail, o => Assert.Equal(1, o.Op));

        // Crouched on the ground: the crouched body's height, and bit B.
        GciPlayerUpdate.Build(m, space, pos, vel, Quaternion.Identity, null, crouched: true, dt: 0.05f, inFlight: false);
        ops = Ops(m);
        move = ops.Single(o => o.Op == 10);
        Assert.Equal(SeatMessage.MoveGroundBit | SeatMessage.MoveCrouched, move.N);
        Assert.Equal(1u, BitsValue(m, ops[ops.IndexOf(move) + 1]));

        // Without the mover (or no tick given) the update is as before: raw position and velocity, then A.
        GciPlayerUpdate.Build(m, new GameSpace(GciDir) { Mover = false }, pos, vel, Quaternion.Identity, null, dt: 0.05f);
        Assert.DoesNotContain(Ops(m), o => o.Op == 10);
    }

    private static readonly GciBodyTable Body = new(Path.Combine(GciDir, "body.json"));

    private static BodyState Doing(float speed = 0, float heading = 0, bool sprint = false, bool aim = false, bool rising = false, bool falling = false,
        bool reload = false, bool fire = false, float every = 90, uint? weapon = null) => new(speed, heading, sprint, false, aim, rising, falling, reload, fire, every, weapon);

    [Fact]
    public void A_bots_legs_follow_the_way_it_moves_and_its_arms_the_gun_it_holds()
    {
        string[] weapons = [.. System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(GciDir, "weapons.json"))).RootElement
            .GetProperty("weapons").EnumerateArray().Select(w => w.GetString()!)];
        uint smg = (uint)Array.IndexOf(weapons, "SMG"), rifle = (uint)Array.IndexOf(weapons, "AssaultRifle");
        IReadOnlyList<AnimLayer> trackers = new GameSpace(GciDir).AnimLayers;
        (string Lower, string Upper) Plays(BodyState b)
        {
            GciAnimator a = new(Body, trackers, 0);
            IReadOnlyList<AnimPlay> p = a.Next(b, 1000)!;
            Assert.Equal([0x16, 0x1a], p.Select(x => (int)x.Tracker));
            return (p[0].State.Name, p[1].State.Name);
        }
        const float Left = MathF.PI / 2;
        Assert.Equal(("mpIdle", "mpAim_SMG"), Plays(Doing(weapon: smg)));
        Assert.Equal(("mpRun_F_Fast", "mpAimRun_SMG"), Plays(Doing(3.9f, weapon: smg)));
        Assert.Equal("mpRun_L", Plays(Doing(3.9f, Left)).Lower);
        Assert.Equal("mpRun_R", Plays(Doing(3.9f, -Left)).Lower);
        Assert.Equal("mpRun_B", Plays(Doing(3.9f, MathF.PI)).Lower);
        Assert.Equal("mpRun_FL", Plays(Doing(3.9f, Left / 2)).Lower);
        Assert.Equal("mpWalk_BR", Plays(Doing(1.5f, -1.5f * Left)).Lower);
        Assert.Equal(("mpSprint_Full", "mpSprint_AssaultRifle"), Plays(Doing(5.8f, sprint: true, weapon: rifle)));
        Assert.Equal("mpAimSite_SMG", Plays(Doing(aim: true, weapon: smg)).Upper);
        Assert.Equal("mpFire_SMG", Plays(Doing(fire: true, weapon: smg)).Upper);
        Assert.Equal("mpFireSite_SMG", Plays(Doing(fire: true, aim: true, weapon: smg)).Upper);
        Assert.Equal("mpReload_SMG", Plays(Doing(reload: true, weapon: smg)).Upper);
        Assert.Equal("mpJump", Plays(Doing(3.9f, rising: true)).Lower);
        Assert.Equal("mpFall", Plays(Doing(3.9f, falling: true)).Lower);
        // Bare hands have no set of their own: some pose every body has, never none.
        Assert.StartsWith("mpAim_", Plays(Doing(weapon: (uint)Array.IndexOf(weapons, "Unarmed"))).Upper);
    }

    [Fact]
    public void Animations_go_on_change_and_again_now_and_then_and_do_not_flicker()
    {
        GciAnimator a = new(Body, new GameSpace(GciDir).AnimLayers, 0);
        Assert.NotNull(a.Next(Doing(3.9f), 1000));
        Assert.Null(a.Next(Doing(3.9f), 1033));
        Assert.NotNull(a.Next(Doing(3.9f), 1130)); // once more soon after a change: the first may have been lost
        int sent = 0;
        for (long t = 1163; t < 11163; t += 33)
            sent += a.Next(Doing(3.9f), t) is null ? 0 : 1;
        Assert.InRange(sent, 10, 15); // then about every 0.7 s, not every tick
        // Between two eighths of a turn (22.5 degrees), a little to and fro does not change the legs every tick.
        int changes = 0;
        string legs = "";
        for (int i = 0; i < 90; i++)
            if (a.Next(Doing(3.9f, 0.39f + (i % 2 == 0 ? 0.08f : -0.08f)), 20000 + 33 * i) is { } p && p[0].State.Name != legs)
                (legs, changes) = (p[0].State.Name, changes + 1);
        Assert.InRange(changes, 0, 2);
        // A slow gun's fire animation starts over with each shot; an automatic's just goes on.
        a.Next(Doing(fire: true, every: 700), 30000);
        Assert.Contains(a.Next(Doing(fire: true, every: 700), 30700)!, p => p.Restart && !p.Loop);
        a.Next(Doing(fire: true, every: 90), 40000);
        Assert.DoesNotContain(a.Next(Doing(fire: true, every: 90), 40130) ?? [], p => p.Restart);
    }

    [Fact]
    public void A_shot_down_the_sights_sets_the_aiming_bit_and_the_weapons_bloom_follows_how_it_moves()
    {
        GameSpace space = new(GciDir) { Mover = false };
        FakeHost host = new(space, Profile.Load(space.ProfilePath!), BuildMap("gci_test_tdm"));
        GciAdapter gci = new();
        gci.Attach(host);
        uint smg = gci.Catalog.Values.First(c => c.Gun.Label == "SMG").Weapon;
        PlayerRecord p = new(1, (byte)space.AliveState, 0, default, Quaternion.Identity, 100, 100, 0x4000, 0, 0x5000, 0x5000, smg);
        (uint Sights, uint Perturb) Shoot(bool aim, float speed)
        {
            BridgeBot bot = new(0, "Shooter", 0) { Alive = true, Aiming = aim, Velocity = new Vector2(speed, 0), Held = 1 };
            (uint, uint) last = default;
            for (int i = 0; i < 3; i++)
            {
                host.Now += 700;
                gci.OnRecord(bot, p);
                host.Sent.Clear();
                gci.EncodeActions(bot, p, Vector3.Zero);
                var ops = Ops(host.Sent.Single(x => BitsValue(x.Message, Ops(x.Message)[0]) == 133).Message);
                uint sights = BitsValue(host.Sent[^1].Message, ops[1]);
                last = (sights, BitsValue(host.Sent[^1].Message, ops[sights == 1 ? 5 : 4]));
            }
            return last;
        }
        Assert.Equal(0u, Shoot(false, 0).Sights);
        Assert.Equal(1u, Shoot(true, 0).Sights);
        Assert.InRange(Shoot(false, 0).Perturb, 0u, 60u);
        Assert.InRange(Shoot(true, 1.5f).Perturb, 100u, 190u);
        Assert.InRange(Shoot(false, 3.9f).Perturb, 240u, 255u);
    }

    [Fact]
    public void Crouch_stays_off_until_the_game_data_turns_it_on()
    {
        GameSpace space = new(GciDir);
        GciAdapter gci = new();
        FakeHost host = new(space, Profile.Load(space.ProfilePath!), BuildMap("gci_test_tdm"));
        gci.Attach(host);
        // game.json bridge "crouch" "enabled" is false until movebits.py confirms bit B live (Rule 8).
        Assert.DoesNotContain("crouch", gci.Actions);
        Assert.Equal(["fire", "sprint", "reload", "aim", "jump"], gci.Actions);
    }

    [Fact]
    public void Bloom_grows_with_movement_air_and_a_firing_streak_and_shrinks_crouched()
    {
        GciAdapter.BloomSpec b = new();
        float still = b.Perturb(false, false, false, false, 0), moving = b.Perturb(true, false, false, false, 0);
        float sprint = b.Perturb(true, true, false, false, 0), air = b.Perturb(true, false, true, false, 0);
        float crouchMoving = b.Perturb(true, false, false, true, 0);
        Assert.True(still < moving && moving < sprint && sprint < air, $"{still} {moving} {sprint} {air}");
        Assert.True(crouchMoving < moving);
        Assert.True(b.Perturb(false, false, false, false, 0.3f) > still);
        Assert.Equal(1f, b.Perturb(true, false, true, false, 5f)); // clamped
        Assert.Equal(0f, b.Perturb(false, false, false, true, 0)); // never below 0
        Assert.Equal(0u, GciAdapter.BloomSpec.Byte(0));
        Assert.Equal(255u, GciAdapter.BloomSpec.Byte(1));
        Assert.Equal(128u, GciAdapter.BloomSpec.Byte(0.5f));
    }

    [Fact]
    public void The_shot_carries_its_perturb_and_a_held_burst_blooms()
    {
        GameSpace space = new(GciDir);
        Profile profile = Profile.Load(space.ProfilePath!);
        FakeHost host = new(space, profile, BuildMap("gci_test_tdm"));
        GciAdapter gci = new();
        gci.Attach(host);
        BridgeBot bot = new(0, "Bloomer", 0) { Alive = true, Held = 1u };
        gci.OnSeatTaken(bot, new SeatTake { Slot = 0, Name = "Bloomer" });
        PlayerRecord p = new(0x100, (byte)space.AliveState, 0, Vector3.Zero, Quaternion.Identity, 100, 100, 0x501, 0, Weapon: 0x30a30000);
        gci.OnRecord(bot, p); // the weapon it holds
        List<uint> perturbs = [];
        for (int i = 0; i < 6; i++)
        {
            host.Now += 125; // the default gun's rate (8 a second), so each tick fires
            host.Sent.Clear();
            gci.EncodeActions(bot, p, Vector3.Zero);
            foreach ((_, SeatMessage m, _) in host.Sent)
            {
                var ops = Ops(m);
                if (BitsValue(m, ops[0]) != 133)
                    continue;
                // id, aiming bit, seed, count, perturb.
                perturbs.Add(BitsValue(m, ops[4]));
            }
        }
        Assert.True(perturbs.Count >= 4, $"{perturbs.Count} shots");
        Assert.Equal(0u, perturbs[0]); // standing still, first shot: the steadiest
        Assert.True(perturbs[^1] > perturbs[0], string.Join(",", perturbs)); // a held burst blooms
        Assert.True(perturbs.Zip(perturbs.Skip(1)).All(x => x.Second >= x.First), string.Join(",", perturbs));
    }

    [Fact]
    public void A_bot_spends_the_ammo_it_spawned_with_then_stops_firing_until_its_next_life()
    {
        // Live 2026-12-15: the host fires nothing once a player's ammo total is spent (CWeapon::Fire 0x932a24);
        // bots that lived for minutes sent thousands of shots that did nothing. The bridge now counts it.
        GameSpace space = new(GciDir);
        FakeHost host = new(space, Profile.Load(space.ProfilePath!), BuildMap("gci_test_tdm"));
        GciAdapter gci = new();
        gci.Attach(host);
        string[] weapons = [.. System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(GciDir, "weapons.json"))).RootElement
            .GetProperty("weapons").EnumerateArray().Select(w => w.GetString()!)];
        uint smg = (uint)Array.IndexOf(weapons, "SMGReflex");
        BridgeBot bot = new(0, "Sprayer", 0) { Alive = true, Held = 1u };
        gci.OnSeatTaken(bot, new SeatTake { Slot = 0, Name = "Sprayer" });
        PlayerRecord Life(uint id) => new(id, (byte)space.AliveState, 0, Vector3.Zero, Quaternion.Identity, 100, 100, 0x501, 0,
            Weapon: 0x30a31b38, WeaponCached: 0x30a31b38, WeaponSlot: smg);
        int Fire(PlayerRecord p, int ticks)
        {
            int shots = 0;
            for (int i = 0; i < ticks; i++)
            {
                host.Now += 100;
                host.Sent.Clear();
                gci.OnRecord(bot, p);
                gci.EncodeActions(bot, p, Vector3.Zero);
                shots += host.Sent.Count(s => BitsValue(s.Message, Ops(s.Message)[0]) == 133);
            }
            return shots;
        }
        PlayerRecord first = Life(0x3000);
        Assert.Equal(125, Fire(first, 3000)); // SMG: PickupInitialAmount 125, then nothing (reloads included)
        Assert.Equal(0, bot.InMag);
        Assert.Equal(0, bot.Reserve);
        Assert.Contains(host.Logs, l => l.Contains("out of ammo for SMGReflex"));
        bot.InMag = -1; // a respawn (Match.Place), then the adapter's OnPlaced
        bot.Reserve = -1;
        gci.OnPlaced(bot);
        Assert.Equal(0, bot.Reserve); // never "unknown" (999) at a spawn: the brain would take 999 as a full reserve
        uint unarmed = (uint)Array.IndexOf(weapons, "Unarmed");
        PlayerRecord bare = new(0x3001, (byte)space.AliveState, 0, Vector3.Zero, Quaternion.Identity, 100, 100, 0x501, 0,
            Weapon: 0x30a31000, WeaponCached: 0x30a31000, WeaponSlot: unarmed);
        gci.OnRecord(bot, bare);
        gci.EncodeActions(bot, bare, Vector3.Zero);
        Assert.Equal(0, bot.Reserve); // the default weapon a respawn gives carries nothing either
        Assert.True(Fire(Life(0x3001), 40) > 0); // a new life carries a full load again
        Assert.True(bot.Reserve is > 0 and < 125);
    }

    [Fact]
    public void Care_stations_go_to_the_brain_as_resupply_points_and_refill_a_dry_bot_standing_in_one()
    {
        // Live 2026-12-15 21:28: bots still ran dry by minute 3 and kills stopped. Every GCI map has care stations
        // (Arsenal/RefillStations "CareStation": every 400 ms within 3 m, SMG +30 up to 250).
        GameSpace space = new(GciDir);
        FakeHost host = new(space, Profile.Load(space.ProfilePath!), BuildMap("gci_asylum_tdm"));
        GciAdapter gci = new();
        gci.Attach(host);
        Manifest manifest = new();
        gci.BuildManifest(manifest);
        KitEntrySpec supply = Assert.Single(manifest.KitCatalog, i => i.Id == GciAdapter.SupplyItem);
        Assert.NotNull(supply.Effect(EffectKinds.Resupply));
        Assert.True(supply.Delivery.AreaM is > 0 and < 3f);
        ObserveFrame frame = new();
        gci.FillEntities(frame);
        Assert.Equal(4, frame.EntityCount); // Asylum: CareStation00-03
        Assert.All(frame.Entities[..frame.EntityCount], e =>
        {
            Assert.Equal(EntityKind.Pickup, e.Kind);
            Assert.Equal(GciAdapter.SupplyItem, e.HeldItem);
            Assert.Equal(255, e.Team);
        });
        // CareStation02.Refill in game units (cm, y up); the brain's point is the same place in metres, z up.
        Vector3 station = new(2720f, -2415f, 1180f);
        Vector3 brain = space.ToBrain(station);
        Assert.Contains(frame.Entities[..frame.EntityCount], e => Vector3.Distance(new(e.X, e.Y, e.Z), brain) < 0.01f);

        string[] weapons = [.. System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(GciDir, "weapons.json"))).RootElement
            .GetProperty("weapons").EnumerateArray().Select(w => w.GetString()!)];
        uint smg = (uint)Array.IndexOf(weapons, "SMGReflex");
        BridgeBot bot = new(0, "Sprayer", 0) { Alive = true, Held = 1u };
        gci.OnSeatTaken(bot, new SeatTake { Slot = 0, Name = "Sprayer" });
        PlayerRecord life = new(0x3000, (byte)space.AliveState, 0, Vector3.Zero, Quaternion.Identity, 100, 100, 0x501, 0,
            Weapon: 0x30a31b38, WeaponCached: 0x30a31b38, WeaponSlot: smg);
        int Tick(Vector3 at, int ticks)
        {
            int shots = 0;
            for (int i = 0; i < ticks; i++)
            {
                host.Now += 100;
                host.Sent.Clear();
                gci.OnRecord(bot, life);
                gci.EncodeActions(bot, life, at);
                shots += host.Sent.Count(s => BitsValue(s.Message, Ops(s.Message)[0]) == 133);
            }
            return shots;
        }
        Assert.Equal(125, Tick(Vector3.Zero, 3000)); // dry, away from every station
        Assert.Equal(0, bot.Reserve);
        bot.Held = 0; // it walks to the station and stands in it, 70 cm above the station's floor point
        Tick(station + new Vector3(150f, 70f, 0f), 60); // 6 s: 400 ms updates of 30, up to 250
        Assert.Contains(host.Logs, l => l.Contains("at care station CareStation02"));
        Assert.Contains(host.Logs, l => l.Contains("refilled to 250 rounds"));
        Assert.True(bot.Reserve + bot.InMag == 250, $"{bot.Reserve} + {bot.InMag}");
        bot.Held = 1u;
        Assert.Equal(250, Tick(station + new Vector3(500f, 0, 0), 6000)); // out of reach: what it took, then dry again
    }

    [Fact]
    public void A_bot_carries_its_other_loadouts_gun_second_switches_to_it_when_dry_and_a_station_gives_the_primary_back()
    {
        GameSpace space = new(GciDir);
        FakeHost host = new(space, Profile.Load(space.ProfilePath!), BuildMap("gci_asylum_tdm"));
        host.Memory[0x01acb200] = [0x30, 0x20, 0, 0];
        host.Memory[0x30200000 + 0xf8] = [0x30, 0x21, 0, 0];
        host.Memory[0x30210000] = [0x30, 0x30, 0, 0];
        host.Memory[0x30300000 + 0x368] = Convert.FromHexString("000C00010000000000000000000000"); // live: secondary Bazooka
        GciAdapter gci = new();
        gci.Attach(host);
        string[] weapons = [.. System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(GciDir, "weapons.json"))).RootElement
            .GetProperty("weapons").EnumerateArray().Select(w => w.GetString()!)];
        uint smg = (uint)Array.IndexOf(weapons, "SMGReflex"), rifle = (uint)Array.IndexOf(weapons, "AssaultRifleReflex");
        BridgeBot bot = new(0, $"Switcher-{Guid.NewGuid():N}", 0) { Alive = true };
        gci.OnSeatTaken(bot, new SeatTake { Slot = 0, Name = bot.Name });
        gci.OnLoadoutUpdate(bot, new LoadoutUpdateMessage
        {
            Slot = 0, PreferredSlot = 0,
            Loadouts =
            [
                new CustomLoadoutSpec { Index = 0, Slots = new() { ["primary"] = ["primary:3:2"] } }, // SMGReflex
                new CustomLoadoutSpec { Index = 1, Slots = new() { ["primary"] = ["primary:0:2"] } }, // AssaultRifleReflex
            ],
        });
        uint alive = (uint)space.AliveState;
        PlayerRecord Holding(uint w) => new(0x3000, (byte)alive, 0, Vector3.Zero, Quaternion.Identity, 100, 100, 0x501, 0,
            Weapon: 0x30a30000 + w * 0x88, WeaponCached: 0x30a30000 + w * 0x88, WeaponSlot: w);
        List<uint> equips = [];
        int Tick(PlayerRecord p, Vector3 at, int ticks)
        {
            int shots = 0;
            for (int i = 0; i < ticks; i++)
            {
                host.Now += 100;
                host.Sent.Clear();
                host.Players = [p];
                gci.OnRecord(bot, p);
                gci.EncodeActions(bot, p, at);
                foreach (var (_, m, _) in host.Sent)
                {
                    var ops = Ops(m);
                    uint id = BitsValue(m, ops[0]);
                    if (id == 133)
                        shots++;
                    else if (id == 129)
                        equips.Add(BitsValue(m, ops[1]));
                }
            }
            return shots;
        }
        // The own grid goes out: primary SMG Reflex, secondary the other loadout's Assault Rifle Reflex (not the Bazooka).
        bot.Held = 0;
        Tick(Holding(smg), Vector3.Zero, 30);
        Assert.Contains(host.Logs, l => l.Contains("own loadout sent (grid 030000") && l.Contains("000202"));
        // Fire the SMG dry: the bot then equips its secondary, and fires that.
        bot.Held = 1u;
        Assert.Equal(125, Tick(Holding(smg), Vector3.Zero, 3000));
        Assert.Contains(rifle, equips);
        Assert.Contains(host.Logs, l => l.Contains("its secondary: the primary is out of ammo"));
        Assert.Equal(125, Tick(Holding(rifle), Vector3.Zero, 3000)); // AssaultRifle: 125 too, then both dry
        equips.Clear();
        Tick(Holding(rifle), Vector3.Zero, 50);
        Assert.Empty(equips); // both dry: nothing better to hold
        // A care station refills both; the primary comes back.
        bot.Held = 0;
        Tick(Holding(rifle), new Vector3(2720f, -2345f, 1180f), 80);
        Assert.Contains(smg, equips);
    }

    [Fact]
    public void Bots_build_their_own_loadouts_from_gcis_catalog_and_send_their_own_grid()
    {
        GameSpace space = new(GciDir);
        Profile profile = Profile.Load(space.ProfilePath!);
        FakeHost host = new(space, profile, BuildMap("gci_test_tdm"));
        // The host's requested loadout grid, through the game's pointers (game.json bridge "loadout").
        byte[] hostGrid = Convert.FromHexString("000C00010000020000000000000000");
        host.Memory[0x01acb200] = [0x30, 0x20, 0, 0];
        host.Memory[0x30200000 + 0xf8] = [0x30, 0x21, 0, 0];
        host.Memory[0x30210000] = [0x30, 0x30, 0, 0];
        host.Memory[0x30300000 + 0x368] = hostGrid;
        GciAdapter gci = new();
        gci.Attach(host);

        // The manifest declares the catalog: primaries only, each tied to a profile gun, every one a real grid choice.
        Manifest manifest = new();
        gci.BuildManifest(manifest);
        ProgressionSpec rules = manifest.Progression!;
        Assert.NotNull(rules);
        Assert.Equal(3, rules.SlotCount);
        Assert.Single(rules.Categories);
        Assert.Equal(LoadoutRoles.Primary, rules.Categories[0].Role);
        Assert.True(rules.Catalog.Count >= 40, $"{rules.Catalog.Count} items");
        HashSet<int> guns = [.. profile.Guns.Select(g => g.Item.Id)];
        Assert.All(rules.Catalog, c => Assert.Contains(c.ManifestItemId!.Value, guns));
        Assert.Contains(rules.Catalog, c => c.Tags.Contains("shotgun"));
        Assert.Contains(rules.Catalog, c => c.Tags.Contains("sniper"));

        // Eight bots sit down; each tells the brain its soldier; the brain's own planner answers.
        List<BridgeBot> bots = [.. Enumerable.Range(0, 8).Select(i => new BridgeBot(i, $"GciBot{i}-{Guid.NewGuid():N}", (byte)(i % 2)))];
        foreach (BridgeBot bot in bots)
            gci.OnSeatTaken(bot, new SeatTake { Slot = bot.Slot, Name = bot.Name });
        Assert.Equal(8, host.States.Count);
        Assert.All(host.States, s => Assert.Equal(rules.Catalog.Count, s.OwnedIds.Count));
        foreach (LoadoutStateMessage state in host.States)
            gci.OnLoadoutUpdate(bots[state.Slot], LoadoutMind.Plan(rules, state, Persona.Generate(1000 + (ulong)state.Slot * 7919), state.Slot % 2));

        // Their players exist: the first player info (the host's copy), then the bot's own grid.
        uint alive = (uint)space.AliveState;
        Dictionary<int, byte[]> grids = [];
        for (int tick = 0; tick < 3; tick++)
            foreach (BridgeBot bot in bots)
            {
                PlayerRecord p = new(0x1000u + (uint)bot.Slot, (byte)alive, bot.Team, Vector3.Zero, Quaternion.Identity, 100, 100, 0x501u + (uint)bot.Slot, 0);
                host.Players = [p];
                gci.OnRecord(bot, p);
            }
        foreach ((BridgeBot bot, SeatMessage m, bool reliable) in host.Sent)
        {
            var ops = Ops(m);
            if (ops[0].Op != 9)
                continue;
            Assert.True(reliable);
            // op 9: the seat's own client data at +0x368, 15 bytes, then the player info with the seat's loadout.
            Assert.Equal(0x8000 | 0x368, ops[0].Arg);
            Assert.Equal(15, BinaryPrimitives.ReadUInt16BigEndian(m.Ops[(ops[0].At + 4)..]));
            Assert.Equal(103u, BitsValue(m, ops[1]));
            Assert.Contains(ops, o => o.Op == 6 && o.Arg == (0x8000 | 0xa8));
            grids[bot.Slot] = m.Ops.Slice(ops[0].At + 8, 15).ToArray();
        }
        Assert.Equal(8, grids.Count);
        // Not the host's gun for everyone: several different primaries, each from the catalog, the rest of the grid the host's.
        Assert.True(grids.Values.Select(g => (g[0], g[5])).Distinct().Count() >= 3,
            string.Join(" ", grids.Values.Select(Convert.ToHexString)));
        foreach (byte[] g in grids.Values)
        {
            Assert.Contains(gci.Catalog.Values, c => c.Entry == g[0] && c.Config == g[5]);
            Assert.Equal(0, g[10]);
            // Its own movement gadget (skates, spring boots or double jump) in the second support slot; the rest the host's.
            Assert.InRange(g[3], 2, 4);
            Assert.Equal((0, 0), (g[8], g[13]));
            Assert.Equal((hostGrid[2], hostGrid[4], hostGrid[12], hostGrid[14]), (g[2], g[4], g[12], g[14]));
            Assert.NotEqual(g[0], g[1]); // never the same pack twice
        }
    }

    [Fact]
    public void At_a_death_the_brain_may_pick_another_loadout_which_goes_out_for_the_next_spawn()
    {
        GameSpace space = new(GciDir);
        FakeHost host = new(space, Profile.Load(space.ProfilePath!), BuildMap("gci_test_tdm"));
        host.Memory[0x01acb200] = [0x30, 0x20, 0, 0];
        host.Memory[0x30200000 + 0xf8] = [0x30, 0x21, 0, 0];
        host.Memory[0x30210000] = [0x30, 0x30, 0, 0];
        host.Memory[0x30300000 + 0x368] = Convert.FromHexString("000C00010000020000000000000000");
        GciAdapter gci = new();
        gci.Attach(host);
        BridgeBot bot = new(0, $"Switcher-{Guid.NewGuid():N}", 0);
        gci.OnSeatTaken(bot, new SeatTake { Slot = 0, Name = bot.Name });
        string Id(string label) => gci.Catalog.Values.First(c => c.Item.Label == label).Id;
        gci.OnLoadoutUpdate(bot, new LoadoutUpdateMessage
        {
            Slot = 0,
            PreferredSlot = 0,
            Loadouts =
            [
                new CustomLoadoutSpec { Index = 0, Slots = { [GciAdapter.PrimaryCategory] = [Id("SMGReflex")] } },
                new CustomLoadoutSpec { Index = 1, Slots = { [GciAdapter.PrimaryCategory] = [Id("ShotgunPump")] } },
            ],
        });
        PlayerRecord Rec(bool alive) => new(0x2000, (byte)(alive ? space.AliveState : 2), 0, Vector3.Zero, Quaternion.Identity, 100, 100, 0x501, 0);
        for (int i = 0; i < 3; i++)
            gci.OnRecord(bot, Rec(true));
        byte[] Last() => host.Sent.Where(s => Ops(s.Message)[0].Op == 9).Select(s => s.Message.Ops.Slice(Ops(s.Message)[0].At + 8, 15).ToArray()).Last();
        CatalogPrimaryCheck(gci, Last(), "SMGReflex");

        gci.OnRecord(bot, Rec(false)); // died
        ChoiceMessage choice = Assert.Single(host.Choices);
        Assert.Equal("loadout", choice.Kind);
        Assert.Equal(0, choice.Current);
        Assert.Equal(2, choice.Options.Count);
        gci.OnChoiceReply(bot, new ChoiceReply { Slot = 0, Kind = "loadout", Option = 1 });
        gci.OnRecord(bot, Rec(false));
        CatalogPrimaryCheck(gci, Last(), "ShotgunPump");

        // An answer that comes after the respawn waits for the next death.
        gci.OnRecord(bot, Rec(true));
        gci.OnChoiceReply(bot, new ChoiceReply { Slot = 0, Kind = "loadout", Option = 0 });
        gci.OnRecord(bot, Rec(true));
        CatalogPrimaryCheck(gci, Last(), "ShotgunPump");
        gci.OnRecord(bot, Rec(false));
        CatalogPrimaryCheck(gci, Last(), "SMGReflex");
    }

    /// <summary>The game keeps one player object for all of a client's lives (live 2026-12-23): the record's id is the same.</summary>
    [Fact]
    public void A_respawn_on_the_same_player_object_has_full_ammo_and_is_not_sent_a_loadout_again()
    {
        GameSpace space = new(GciDir);
        FakeHost host = new(space, Profile.Load(space.ProfilePath!), BuildMap("gci_test_tdm"));
        host.Memory[0x01acb200] = [0x30, 0x20, 0, 0];
        host.Memory[0x30200000 + 0xf8] = [0x30, 0x21, 0, 0];
        host.Memory[0x30210000] = [0x30, 0x30, 0, 0];
        host.Memory[0x30300000 + 0x368] = Convert.FromHexString("000C00010000020000000000000000");
        GciAdapter gci = new();
        gci.Attach(host);
        BridgeBot bot = new(0, $"Reborn-{Guid.NewGuid():N}", 0) { Alive = true, Held = 1u };
        gci.OnSeatTaken(bot, new SeatTake { Slot = 0, Name = bot.Name });
        gci.OnLoadoutUpdate(bot, new LoadoutUpdateMessage
        {
            Slot = 0,
            Loadouts = [new CustomLoadoutSpec { Index = 0, Slots = { [GciAdapter.PrimaryCategory] = [gci.Catalog.Values.First(c => c.Item.Label == "SMGReflex").Id] } }],
        });
        string[] weapons = [.. System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(GciDir, "weapons.json"))).RootElement
            .GetProperty("weapons").EnumerateArray().Select(w => w.GetString()!)];
        uint smg = (uint)Array.IndexOf(weapons, "SMGReflex");
        PlayerRecord Rec(byte state, bool armed) => new(0x3000, state, 0, Vector3.Zero, Quaternion.Identity, 100, 100, 0x501, 0,
            Weapon: armed ? 0x30a31b38u : 0, WeaponCached: armed ? 0x30a31b38u : 0, WeaponSlot: smg);
        (int Shots, int Loadouts) Tick(PlayerRecord p, int ticks)
        {
            int shots = 0, loadouts = 0;
            for (int i = 0; i < ticks; i++)
            {
                host.Now += 100;
                host.Sent.Clear();
                gci.OnRecord(bot, p);
                if (p.State == space.AliveState)
                    gci.EncodeActions(bot, p, Vector3.Zero);
                shots += host.Sent.Count(m => Ops(m.Message)[0].Op == 1 && BitsValue(m.Message, Ops(m.Message)[0]) == 133);
                loadouts += host.Sent.Count(m => Ops(m.Message).Any(o => o.Op == 1 && BitsValue(m.Message, o) == 103));
            }
            return (shots, loadouts);
        }
        byte alive = (byte)space.AliveState;
        Assert.Equal(2, Tick(Rec(alive, true), 3).Loadouts); // the first: the host's copy, then its own on it
        Tick(Rec(alive, true), 3000);
        Assert.Contains(host.Logs, l => l.Contains("out of ammo for SMGReflex after 125 shots"));
        Assert.Equal(0, bot.Reserve);

        Assert.Equal(0, Tick(Rec(3, true), 20).Loadouts); // dying, the same object
        (int moment, int none) = Tick(Rec(alive, false), 5); // alive again: half a second with no weapon, as in the game
        Assert.Equal((0, 0), (moment, none));
        gci.OnPlaced(bot);
        Assert.Equal((125, 0), Tick(Rec(alive, true), 3000)); // full ammo again, and nothing sent over the new life

        // Really left without one: its own loadout again after a while, a few times, never the host's.
        Tick(Rec(3, true), 20);
        Assert.InRange(Tick(Rec(alive, false), 600).Loadouts, 1, 3);
        Assert.DoesNotContain(host.Logs, l => l.Contains("player info (loadout) sent, try"));
    }

    private static void CatalogPrimaryCheck(GciAdapter gci, byte[] grid, string label)
    {
        GciAdapter.CatalogPrimary c = gci.Catalog.Values.First(x => x.Item.Label == label);
        Assert.Equal((c.Entry, c.Config), (grid[0], grid[5]));
    }

    [Fact]
    public void An_own_grid_never_repeats_its_primary_pack_as_the_secondary()
    {
        byte[] host = Convert.FromHexString("0003000000020100000000070000AA");
        byte[] g = GciAdapter.OwnGrid(host, entry: 3, config: 4);
        Assert.Equal((3, 4, 0), (g[0], g[5], g[10]));
        Assert.Equal((0, 2, 0), (g[1], g[6], g[11])); // the host's primary moved to the secondary
        Assert.Equal(host[14], g[14]);
        Assert.Equal(host, Convert.FromHexString("0003000000020100000000070000AA")); // the host's grid is untouched

        // The host carrying one pack in both slots, and the bot choosing that pack: the secondary still differs.
        byte[] same = Convert.FromHexString("000000000002000000000000000000");
        byte[] g2 = GciAdapter.OwnGrid(same, entry: 0, config: 2);
        Assert.Equal(0, g2[0]);
        Assert.NotEqual(g2[0], g2[1]);
    }

    [Fact]
    public void PickMap_fallback_and_floor_reject_wrong_height_and_overlapping_gci_maps()
    {
        List<GridMap> maps = BotBrain.BodyKit.MapPackageResolver.LoadAllFromDirectory(
            "/home/euler/Documents/projects/medius-testserver/maps", "gci_*.bbmap");
        Assert.Equal(8, maps.Count);

        GridMap crimeAlley = maps.Single(m => m.Id == "gci_crimealley_tdm");
        Assert.False(crimeAlley.Nav!.Floor(new Vector3(-47.57f, 4.265f, -69.30f), out _, out _, across: 1f, below: 3f, above: 0.5f));
        Assert.False(crimeAlley.Nav!.Floor(new Vector3(22.3f, 1.5f, -75.8f), out _, out _, across: 1f, below: 3f, above: 0.5f));

        // Mid-match attach on Gotham Power (human already alive, no spawn transition seen): must pick Gotham Power.
        GridMap? pickedGotham = MatchLifecycle.PickMap(maps, [(new Vector3(-47.57f, 4.265f, -69.30f), false)], seconds: 10);
        Assert.NotNull(pickedGotham);
        Assert.Equal("gci_gothampower_tdm", pickedGotham!.Id);

        // Mid-match attach on Amusement Mile (where East End's exterior also has a floor): must pick Amusement Mile.
        GridMap? pickedAmusement = MatchLifecycle.PickMap(maps, [(new Vector3(-18.3f, -184.7f, -84.0f), false)], seconds: 10);
        Assert.NotNull(pickedAmusement);
        Assert.Equal("gci_amusementmile_tdm", pickedAmusement!.Id);
    }

    [Fact]
    public void MatchLifecycle_self_corrects_on_same_frame_when_a_seat_spawns_on_a_different_3d_map()
    {
        static GridMap BuildAtHeight(string id, float z)
        {
            TriangleMesh mesh = new([new(-20, -20, z), new(20, -20, z), new(20, 20, z), new(-20, 20, z)], [0, 1, 2, 0, 2, 3]);
            return MeshMapBuilder.Build(id, mesh, [new MapSeed(new(0, 0, z + 0.5f), 0, 1)], new MeshMapOptions { CellSize = 2f }, out _);
        }

        GameSpace space = new(GciDir);
        GridMap mapHigh = BuildAtHeight("gci_high_tdm", -20f);
        GridMap mapLow = BuildAtHeight("gci_low_tdm", -75f);
        Fakes.FakeRelay relay = new();
        DateTime t0 = new(2026, 12, 16, 22, 0, 0, DateTimeKind.Utc);
        MatchLifecycle lifecycle = new(space, [mapHigh, mapLow], (m, _) =>
            new Match(space, Profile.Load(space.ProfilePath!), m, relay, bots: 0, new GciAdapter()));

        byte alive = (byte)space.AliveState;
        PlayerRecord humanHigh = new(1, alive, 0, space.ToGame(new Vector2(0, 0), -19.2f), Quaternion.Identity, 180, 180, 1, 1);
        lifecycle.OnWorld(1, [humanHigh], t0);
        lifecycle.OnWorld(2, [humanHigh], t0.AddSeconds(5));
        lifecycle.OnWorld(3, [humanHigh], t0.AddSeconds(11));
        Assert.NotNull(lifecycle.CurrentMatch);
        Assert.Same(mapHigh, lifecycle.CurrentMatch!.Map);

        // A bot seat spawns 55 m below at the same X/Y: triggers immediate reset and switches to mapLow on the same tick.
        PlayerRecord seatLow = new(2, alive, 1, space.ToGame(new Vector2(0, 0), -74.2f), Quaternion.Identity, 180, 180, 0x100, 0);
        lifecycle.OnWorld(4, [humanHigh, seatLow], t0.AddSeconds(12));
        Assert.Equal(1, lifecycle.ResetCount);
        Assert.NotNull(lifecycle.CurrentMatch);
        Assert.Same(mapLow, lifecycle.CurrentMatch!.Map);

        lifecycle.CurrentMatch?.Dispose();
    }

    [Fact]
    public void OnCorrected_without_floor_at_negative_z_falls_onto_lower_floor_instead_of_snapping_back()
    {
        GameSpace space = new(GciDir);
        GridMap map = BotBrain.BodyKit.MapPackageResolver.LoadAllFromDirectory(
            "/home/euler/Documents/projects/medius-testserver/maps", "gci_gothampower_tdm*.bbmap").Single();
        FakeHost host = new(space, Profile.Load(space.ProfilePath!), map);
        GciAdapter gci = new();
        gci.Attach(host);

        Assert.True(map.Nav!.Floor(new Vector3(-47.57f, 4.265f, -69.30f), out long polygon, out Vector3 floor));
        BridgeBot bot = new(0, "NegativeZFaller", 0)
        {
            Alive = true,
            Position = new Vector2(floor.X, floor.Y),
            Height = floor.Z + 3f, // 3 m above floor (-72 m), never jumped before (TakeOff would have been 0)
            LastGood = floor,
            LastGoodPolygon = polygon,
        };
        gci.OnCorrected(bot, onFloor: false);
        Assert.True(bot.InAir);
        for (int i = 0; i < 60 && bot.InAir; i++)
            gci.Traverse(bot, Vector2.Zero, bot.Position);

        Assert.False(bot.InAir);
        Assert.Equal(0, bot.PutBack);
        Assert.InRange(bot.Height, floor.Z - 0.1f, floor.Z + 0.1f);
    }

    [Fact]
    public void With_the_mover_a_flight_is_one_kick_and_a_put_back_is_a_placement()
    {
        // Live 2026-12-17: the bridge held a launch's vertical speed every tick and put bots back on the pad the game had
        // them far above; they launched again and again and climbed 36 m.
        GameSpace space = new(GciDir) { Mover = true };
        FakeHost host = new(space, Profile.Load(space.ProfilePath!), BuildMap("gci_test_tdm"));
        GciAdapter gci = new();
        gci.Attach(host);
        BridgeBot bot = new(0, "Flyer", 0) { Alive = true, InAir = true, VZ = 6f, Velocity = new Vector2(2f, 0f), FlightKick = true };
        (byte Flags, float Vy) Move()
        {
            host.Sent.Clear();
            Assert.True(gci.EncodeMovement(bot, Vector3.Zero, Quaternion.Identity));
            var (_, message, _) = Assert.Single(host.Sent);
            var move = Ops(message).Single(o => o.Op == 10);
            return (move.N, BinaryPrimitives.ReadSingleBigEndian(message.Ops[(move.At + 4 + 16)..]));
        }
        var first = Move();
        Assert.Equal(SeatMessage.MoveGroundBit, first.Flags); // never MoveAirborne with the mover
        Assert.True(first.Vy > 5f, $"the kick {first.Vy}");
        // Again in the next updates, as one can be lost (off the ground the host's mover ignores it), then its gravity.
        for (int i = 1; i < BridgeBot.KickRepeat; i++)
            Assert.Equal(first.Vy, Move().Vy);
        Assert.Equal(0f, Move().Vy);
        bot.LastGood = new Vector3(1, 2, 3);
        bot.LastGoodPolygon = 7;
        Assert.True(bot.ReturnToLastGood());
        Assert.Equal(SeatMessage.MoveGroundBit | SeatMessage.MovePlace, Move().Flags);
        Assert.Equal(SeatMessage.MoveGroundBit | SeatMessage.MovePlace, Move().Flags); // until the game shows it there
        bot.PlacePending = false;
        Assert.Equal(SeatMessage.MoveGroundBit, Move().Flags);
    }

    [Fact]
    public void EncodeMovement_marks_falling_bots_airborne_with_negative_vertical_velocity()
    {
        // The bridge's own fall (no host mover: with it the host's gravity does the falling).
        GameSpace space = new(GciDir) { Mover = false };
        FakeHost host = new(space, Profile.Load(space.ProfilePath!), BuildMap("gci_test_tdm"));
        GciAdapter gci = new();
        gci.Attach(host);
        BridgeBot bot = new(0, "Dropper", 0)
        {
            Alive = true,
            InAir = false,
            FallSpeed = 6.5f,
            Velocity = new Vector2(2f, 0f),
        };

        Assert.True(gci.EncodeMovement(bot, Vector3.Zero, Quaternion.Identity));
        var (_, message, _) = Assert.Single(host.Sent);
        var ops = Ops(message);
        // Animation ops precede position ops when airborne triggers an animation change.
        string text = Encoding.ASCII.GetString(message.Ops);
        Assert.Contains("mpFall", text);

        // Tail: u8 move_code (op 5), vec3 pos (op 2, 96 bits), vec3 vel (op 2, 96 bits), A, B, C (op 1, 1 bit), u8 (op 1, 8 bits).
        var velOp = ops[^5];
        Assert.Equal(2, velOp.Op);
        Assert.Equal(96, velOp.Arg);
        ReadOnlySpan<byte> velBytes = message.Ops.Slice(velOp.At + 4, 12);
        float vy = BinaryPrimitives.ReadSingleBigEndian(velBytes[4..8]);
        Assert.InRange(vy, -6.5f * space.UnitsPerMetre - 1f, -6.5f * space.UnitsPerMetre + 1f);
        Assert.Equal(0u, BitsValue(message, ops[^4])); // bit A (onGround) = 0 while falling
    }

    [Fact]
    public void StabilizeLift_clamps_voxel_quantized_spawn_outliers_toward_match_median()
    {
        List<float> samples = [];
        Assert.Equal(0.80f, Match.StabilizeLift(samples, 0.80f), 3);
        Assert.Equal(0.81f, Match.StabilizeLift(samples, 0.81f), 3);
        Assert.Equal(0.79f, Match.StabilizeLift(samples, 0.79f), 3);
        // Outliers (0.59 m sunk and 1.00 m floating) clamp within ±0.08 m of the ~0.80 m median.
        Assert.Equal(0.72f, Match.StabilizeLift(samples, 0.59f), 3);
        Assert.Equal(0.88f, Match.StabilizeLift(samples, 1.00f), 3);
    }

    [Fact]
    public void Gadgets_are_shared_out_by_name_and_stay_with_the_player()
    {
        GciAdapter.Gadget[] kinds = [new("Rollerskates", 2, 1.31f, 1.15f, 0, 0.35f), new("SpringBoots", 3, 1.08f, 1.08f, 13.5f, 0.3f), new("DoubleJump", 4, 1, 1, 11, 0.35f)];
        string[] names = [.. Enumerable.Range(0, 600).Select(i => $"Player{i * 7919}")];
        foreach (GciAdapter.Gadget k in kinds)
            Assert.InRange(names.Count(n => GciAdapter.GadgetOf(n, kinds) == k) / 600f, k.Share - 0.08f, k.Share + 0.08f);
        Assert.All(names, n => Assert.Same(GciAdapter.GadgetOf(n, kinds), GciAdapter.GadgetOf(n, kinds)));
        Assert.Null(GciAdapter.GadgetOf("anyone", []));
    }
}

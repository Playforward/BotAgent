using BotBrain.BodyKit;
using System.Numerics;
using BotAgent.Bridge.Adapters;
using BotBrain.MapTool;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotAgent.Bridge.Tests;

/// <summary>
/// The match knows no game: a made-up game with three teams and a verb of its own runs
/// through it, and no game's names are left in the match or the bridge's program.
/// </summary>
public sealed class BridgeAdapterTests
{
    private const string GciDir = "/home/euler/Documents/projects/BotAgent/games/gci";
    private const string BridgeDir = "/home/euler/Documents/projects/BotAgent/bridge";

    /// <summary>A game that is not GCI: three teams all against each other, a "wave" verb, and one message per tick.</summary>
    private sealed class FakeGameAdapter : IGameAdapter
    {
        public const uint Marker = 0xA5;
        private IBridgeHost? _host;
        public readonly List<int> Seated = [];
        public int Movements, Actions_, Waves, Placed;

        public string Name => "fake";
        public IReadOnlyList<string> Actions { get; } = ["fire", "sprint", "wave"];
        public TeamsSpec Teams(IReadOnlyList<PlayerRecord> world) => new() { Ids = [0, 1, 2], Hostile = [[0, 1], [0, 2], [1, 2]] };
        public ushort HeldItem(PlayerRecord player) => 7;
        public void BuildManifest(Manifest manifest) => manifest.Capabilities.Add("fake_game");
        public void Attach(IBridgeHost host) => _host = host;
        public void OnSeatTaken(BridgeBot bot, SeatTake take) => Seated.Add(bot.Team);
        public void OnChoiceReply(BridgeBot bot, ChoiceReply reply) { }
        public void OnRecord(BridgeBot bot, PlayerRecord player) { }
        public void OnPlaced(BridgeBot bot) => Placed++;
        public void OnCorrected(BridgeBot bot, bool onFloor) { }
        public bool Traverse(BridgeBot bot, Vector2 wanted, Vector2 target) => false;
        public void AfterWalk(BridgeBot bot) { }
        public void OnSeatClosed(BridgeBot bot) { }

        public bool EncodeMovement(BridgeBot bot, Vector3 game, Quaternion rotation)
        {
            Movements++;
            _host!.Send(bot, new SeatMessage().Bits(Marker, 8));
            return true;
        }

        public void EncodeActions(BridgeBot bot, PlayerRecord player, Vector3 game)
        {
            Actions_++;
            if ((bot.Held & _host!.BitOf("wave")) != 0)
                Waves++;
        }
    }

    private static Profile TestProfile() => new()
    {
        Game = "fake",
        Look = new LookSpec(),
        Move = new MoveSpec { WalkMS = 5f, SprintMS = 7.5f },
        Guns = [new Profile.GunSpec { Label = "rifle", Item = new ItemSheet { Id = 7, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2f, RoundsPerS = 10, RangeM = [2, 80] } }],
    };

    private static GridMap BuildMap(string id)
    {
        TriangleMesh mesh = new([new(-50, -50, 0), new(50, -50, 0), new(50, 50, 0), new(-50, 50, 0)], [0, 1, 2, 0, 2, 3]);
        return MeshMapBuilder.Build(id, mesh, [new MapSeed(new(0, 0, 0.5f), 0, 1)], new MeshMapOptions { CellSize = 2f }, out _);
    }

    [Fact]
    public void A_fake_three_team_game_runs_through_the_match_with_no_gci_in_it()
    {
        GameSpace space = new(GciDir); // only its world layout and coordinates; the game is the adapter's
        Fakes.FakeRelay relay = new(0x501u, 0x502u, 0x503u);
        using Fakes.FakeBrainServer brain = new();
        brain.Start(3);
        FakeGameAdapter fake = new();
        using Match match = new(space, TestProfile(), BuildMap("mp_fake_test"), relay, bots: 3, fake);
        relay.TargetMatch = match;

        byte alive = (byte)space.AliveState;
        PlayerRecord Seat(uint id, uint seat, byte team, float x) => new(id, alive, team, space.ToGame(new Vector2(x, 0), 0), GameSpace.GameRotation(0), 100, 100, Client: seat, Net: 0);
        PlayerRecord[] world = [Seat(11, 0x501u, 0, 0), Seat(12, 0x502u, 1, 3), Seat(13, 0x503u, 2, -3)];
        Assert.True(match.Start("127.0.0.1", brain.Port, []));
        match.OnWorld(world);

        // The manifest: the adapter's teams, all hostile, its verb, its capability.
        byte[] hello = brain.Snapshot().First(f => f.Type == MessageType.Hello).Payload;
        Manifest manifest = Json.Decode<Manifest>(hello);
        Assert.Equal([0, 1, 2], manifest.Teams.Ids);
        Assert.Equal(3, manifest.Teams.Hostile.Count);
        Assert.Equal(["fire", "sprint", "wave"], manifest.Controls.Single(c => c.Name == "foot_shooter").Actions);
        Assert.Contains("fake_game", manifest.Capabilities);

        // Seats: one bot on each of the three teams.
        Assert.True(SpinWait.SpinUntil(() => fake.Seated.Count == 3, 3000));
        Assert.Equal([0, 1, 2], fake.Seated.Order());

        // Ticks: the adapter's own movement message goes to the relay for each seat; its verb's bit reaches it.
        Assert.True(SpinWait.SpinUntil(() => { match.OnWorld(world); return fake.Placed == 3; }, 3000));
        brain.SendAct(new ActRecord { Slot = 0, Held = 1u << 2 });
        Assert.True(SpinWait.SpinUntil(() => { match.OnWorld(world); return fake.Waves > 0; }, 3000));
        Assert.True(fake.Movements > 0 && fake.Actions_ > 0);
        lock (relay.Messages)
        {
            Assert.NotEmpty(relay.Messages);
            Assert.All(relay.Messages, m => Assert.Contains(m.Seat, new[] { 0x501u, 0x502u, 0x503u }));
            Assert.All(relay.Messages, m => Assert.False(m.Reliable));
        }
    }

    [Fact]
    public void The_gci_adapter_keeps_gcis_actions_teams_and_messages()
    {
        GciAdapter gci = new();
        Assert.Equal(["fire", "sprint", "reload"], gci.Actions);
        TeamsSpec teams = gci.Teams([]);
        Assert.Equal([0, 1], teams.Ids);
        Assert.Single(teams.Hostile);
        Assert.Equal("gci", GameAdapters.Create("GCI")!.Name);
        Assert.Null(GameAdapters.Create("nothing"));
        GameSpace space = new(GciDir);
        Assert.Equal("gci", space.AdapterName ?? Path.GetFileName(GciDir));
    }

    [Fact]
    public void Match_and_program_name_no_game()
    {
        string[] gameWords = ["GciPlayerUpdate", "player_info", "LaunchPad", "\"shot\"", "\"equip\"", "\"reload\"", "Gci", "gci", "[0, 1]", "Fly("];
        foreach (string file in new[] { "Match.cs", "Program.cs" })
        {
            string text = File.ReadAllText(Path.Combine(BridgeDir, file));
            foreach (string word in gameWords)
                Assert.False(text.Contains(word, StringComparison.Ordinal), $"{file} still says {word}");
        }
    }
}

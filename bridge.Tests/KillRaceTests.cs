using System.Numerics;
using BotAgent.Bridge.Adapters;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotAgent.Bridge.Tests;

/// <summary>What the brain is told of the match itself: its target, clock and score (KillRace.cs), and its end (MatchLifecycle.cs).</summary>
public sealed class KillRaceTests
{
    private const string GciDir = "/home/euler/Documents/projects/BotAgent/games/gci";

    [Fact]
    public void The_objective_carries_the_target_and_what_is_left_of_the_clock()
    {
        KillRace race = new(new RaceSpec(75, 10), startedMs: 1000);
        ScoreRaceGoal o = Assert.IsType<ScoreRaceGoal>(Assert.Single(race.Goals(nowMs: 61_000).Goals));
        Assert.Equal((GoalKinds.ScoreRace, 75f, 540f), (o.WireKind, o.Target, o.TimeLeftS));
        Assert.True(Assert.IsType<ScoreRaceGoal>(Assert.Single(race.Goals(nowMs: 9_000_000).Goals)).TimeLeftS > 0, "a clock run out still says a time");
    }

    [Fact]
    public void A_death_is_a_point_for_the_other_side_and_a_new_brain_hears_the_whole_score()
    {
        KillRace race = new(new RaceSpec(75, 10), 0);
        Assert.Empty(race.All());
        EventRecord first = Assert.Single(race.Died(victimTeam: 1, [0, 1]));
        Assert.Equal((EventKind.Score, 0u, 1f), (first.Kind, first.A, first.Value));
        Assert.Equal(2f, Assert.Single(race.Died(1, [0, 1])).Value);
        Assert.Equal(1u, Assert.Single(race.Died(0, [0, 1])).A);
        Assert.Equal([(0u, 2f), (1u, 1f)], race.All().Select(e => (e.A, e.Value)));
    }

    [Fact]
    public void The_games_settings_name_the_race() => Assert.Equal(new RaceSpec(75, 10), new GameSpace(GciDir).Race);

    [Fact]
    public void The_brain_is_told_how_tall_the_games_people_are()
    {
        GameSpace space = new(GciDir);
        TriangleMesh mesh = new([new(-20, -20, 0), new(20, -20, 0), new(20, 20, 0), new(-20, 20, 0)], [0, 1, 2, 0, 2, 3]);
        GridMap map = MeshMapBuilder.Build("gci_tall_tdm", mesh, [new MapSeed(new(0, 0, 0.5f), 0, 1)], new MeshMapOptions { CellSize = 2f }, out _);
        Match match = new(space, Profile.Load(space.ProfilePath!), map, new Fakes.FakeRelay(), bots: 0, new GciAdapter());
        Assert.Equal(1.7f, match.Manifest().Controls.Single(c => c.Name == "foot_shooter").Body!.EyeM, 0.01f); // middle 1.00 m over the floor, eyes 0.70 m over that
    }

    [Fact]
    public void A_game_that_goes_silent_ends_its_match_by_the_clock_alone()
    {
        GameSpace space = new(GciDir);
        TriangleMesh mesh = new([new(-20, -20, 0), new(20, -20, 0), new(20, 20, 0), new(-20, 20, 0)], [0, 1, 2, 0, 2, 3]);
        GridMap map = MeshMapBuilder.Build("gci_silent_tdm", mesh, [new MapSeed(new(0, 0, 0.5f), 0, 1)], new MeshMapOptions { CellSize = 2f }, out _);
        Fakes.FakeRelay relay = new();
        MatchLifecycle lifecycle = new(space, [map], (m, _) => new Match(space, Profile.Load(space.ProfilePath!), m, relay, bots: 0, new GciAdapter()));
        PlayerRecord At(byte state) => new(1, state, 0, space.ToGame(new Vector2(0, 0), 0.8f), Quaternion.Identity, 100, 100, 1, 1);
        DateTime t0 = new(2026, 12, 23, 1, 33, 0, DateTimeKind.Utc);
        lifecycle.Tick(t0); // before anything was heard: nothing to end
        lifecycle.OnWorld(1, [At(0)], t0);
        lifecycle.OnWorld(2, [At((byte)space.AliveState)], t0.AddSeconds(1));
        Assert.NotNull(lifecycle.CurrentMatch);

        lifecycle.Tick(t0.AddSeconds(1 + MatchLifecycle.SilenceS));
        Assert.NotNull(lifecycle.CurrentMatch); // a hitch is not an end
        lifecycle.Tick(t0.AddSeconds(2 + MatchLifecycle.SilenceS));
        Assert.Null(lifecycle.CurrentMatch);
        lifecycle.Tick(t0.AddHours(8));
        Assert.Equal(1, lifecycle.ResetCount);

        // The game is back: a new match.
        lifecycle.OnWorld(1, [At(0)], t0.AddHours(8));
        lifecycle.OnWorld(2, [At((byte)space.AliveState)], t0.AddHours(8).AddSeconds(1));
        Assert.NotNull(lifecycle.CurrentMatch);
        lifecycle.CurrentMatch!.Dispose();
    }
}

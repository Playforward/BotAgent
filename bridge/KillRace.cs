using BotBrain.Protocol;

namespace BotAgent.Bridge;

/// <summary>What wins a match of kills (game.json bridge "race"): the score that ends it, and how long it may last.</summary>
public sealed record RaceSpec(float Target, float Minutes);

/// <summary>
/// The scoreboard the brain is told of. The game does not send its own, so it is kept here: a death is a point for the
/// other side. An estimate: a fall counts as a kill, and a bridge started mid-match begins at nought with a full clock.
/// The brain only asks who is in front and how late it is.
/// </summary>
public sealed class KillRace(RaceSpec spec, long startedMs)
{
    private const int ObjectiveId = 1;

    private readonly SortedDictionary<byte, int> _score = [];

    public ObjectivesMessage Objectives(long nowMs) => new()
    {
        Objectives =
        [
            new ObjectiveInfo
            {
                Id = ObjectiveId,
                Primitive = "score_race",
                Target = spec.Target,
                TimeLeftS = MathF.Max(1f, spec.Minutes * 60f - (nowMs - startedMs) / 1000f),
            },
        ],
    };

    /// <summary>A death: every other side's new score.</summary>
    public IEnumerable<EventRecord> Died(byte victimTeam, IEnumerable<int> teams)
    {
        foreach (byte team in teams.Select(t => (byte)t).Where(t => t != victimTeam))
        {
            _score[team] = _score.GetValueOrDefault(team) + 1;
            yield return ScoreOf(team);
        }
    }

    /// <summary>All of it again, for a brain that was not there to hear it.</summary>
    public IEnumerable<EventRecord> All() => _score.Keys.ToList().Select(ScoreOf);

    private EventRecord ScoreOf(byte team) => new() { Kind = EventKind.Score, A = team, Value = _score[team] };
}

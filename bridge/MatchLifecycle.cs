using System.Numerics;
using BotBrain.Maps;

namespace BotAgent.Bridge;

/// <summary>
/// Tracks world snapshots and manages immediate match teardown/re-opening on map switches,
/// world resets, entity-table turnover, or fallback world silence (&gt; 10 s).
/// </summary>
public sealed class MatchLifecycle
{
    private readonly GameSpace _space;
    private readonly IReadOnlyList<GridMap> _maps;
    private readonly Func<GridMap, PlayerRecord[], Match?> _startMatch;
    private readonly Action<string>? _log;

    private DateTime _lastWorld = DateTime.MinValue;
    private DateTime _matchSince = DateTime.MinValue;
    private uint _lastFrame;
    private bool _hasFrame;
    private bool _hadPlayers;
    private readonly HashSet<uint> _activePlayerIds = [];
    private readonly List<(Vector3 At, bool Spawn)> _sightings = [];
    private readonly Dictionary<uint, byte> _lastState = [];

    public Match? CurrentMatch { get; private set; }
    public int ResetCount { get; private set; }

    public MatchLifecycle(GameSpace space, IReadOnlyList<GridMap> maps, Func<GridMap, PlayerRecord[], Match?> startMatch, Action<string>? log = null)
    {
        _space = space;
        _maps = maps;
        _startMatch = startMatch;
        _log = log;
    }

    public void OnSeatReply(SeatReply reply) => CurrentMatch?.OnSeatReply(reply);

    public void OnWorld(uint frame, PlayerRecord[] players, DateTime now)
    {
        bool reset = false;
        string? resetReason = null;

        if (_lastWorld != DateTime.MinValue && (now - _lastWorld).TotalSeconds > 10)
        {
            reset = true;
            resetReason = "world messages resumed after >10 s silence";
        }
        else if (_hasFrame && frame < _lastFrame)
        {
            reset = true;
            resetReason = $"agent frame reset ({_lastFrame} -> {frame})";
        }
        else if (CurrentMatch is not null && _hadPlayers && players.Length == 0)
        {
            reset = true;
            resetReason = "world entity list cleared";
        }
        else if (CurrentMatch is not null && _activePlayerIds.Count > 0 && players.Length > 0
                 && !players.Any(p => _activePlayerIds.Contains(p.Id)))
        {
            reset = true;
            resetReason = "entity table reset (all player IDs replaced)";
        }
        else if (CurrentMatch is not null && _maps.Count > 1 && SpawnedOnDifferentMap(CurrentMatch.Map, players))
        {
            reset = true;
            resetReason = "player spawned on a different map";
        }

        if (_lastWorld == DateTime.MinValue || reset)
        {
            if (CurrentMatch is not null)
            {
                CurrentMatch.Dispose();
                CurrentMatch = null;
                ResetCount++;
            }
            _matchSince = now;
            _sightings.Clear();
            _lastState.Clear();
            _activePlayerIds.Clear();
            _hadPlayers = false;
            _log?.Invoke(resetReason is not null ? $"match reset ({resetReason})" : "world messages started: a match is running");
        }

        _lastWorld = now;
        _lastFrame = frame;
        _hasFrame = true;
        if (players.Length > 0)
            _hadPlayers = true;
        _activePlayerIds.Clear();
        foreach (PlayerRecord p in players)
        {
            _activePlayerIds.Add(p.Id);
            bool alive = p.State == _space.AliveState;
            if (alive && _lastState.TryGetValue(p.Id, out byte was) && was != _space.AliveState)
                _sightings.Add((_space.ToBrain(p.Pos), true));
            else if (alive && !_lastState.ContainsKey(p.Id) && _sightings.Count < 64)
                _sightings.Add((_space.ToBrain(p.Pos), false));
            _lastState[p.Id] = p.State;
        }

        if (CurrentMatch is null)
        {
            bool hasSpawn = _sightings.Any(s => s.Spawn);
            double elapsed = (now - _matchSince).TotalSeconds;
            if ((hasSpawn || elapsed >= 3) && PickMap(_maps, _sightings, elapsed) is { } map)
            {
                _log?.Invoke($"map: {map.Id}");
                CurrentMatch = _startMatch(map, players);
                if (CurrentMatch is null)
                    _matchSince = now.AddSeconds(30); // retry later if brain failed
            }
        }
        CurrentMatch?.OnWorld(players);
    }

    private bool SpawnedOnDifferentMap(GridMap current, PlayerRecord[] players)
    {
        List<Vector3> freshSpawns = [];
        foreach (PlayerRecord p in players)
        {
            if (p.IsSeat)
                continue;
            bool alive = p.State == _space.AliveState;
            if (alive && _lastState.TryGetValue(p.Id, out byte was) && was != _space.AliveState)
                freshSpawns.Add(_space.ToBrain(p.Pos));
        }
        if (freshSpawns.Count == 0)
            return false;
        float currentScore = SpawnScore(current, freshSpawns);
        if (currentScore < 3f)
            return false;
        GridMap? other = PickMap(_maps, freshSpawns.Select(s => (s, true)).ToList(), 0);
        return other is not null && !ReferenceEquals(other, current);
    }

    private static float SpawnScore(GridMap map, IReadOnlyList<Vector3> spawns)
    {
        Vector2[] points = [.. map.PointsOf(MapPointKind.Spawn).Select(p => p.Position)];
        return points.Length == 0 ? float.MaxValue
            : spawns.Average(s => points.Min(p => Vector2.Distance(p, new Vector2(s.X, s.Y))));
    }

    /// <summary>
    /// Picks the map whose spawn points are nearest where people came alive (mean ground distance &lt; 3 m).
    /// After 10 s with no spawn transition seen, falls back to a map whose navmesh has a floor under all sightings.
    /// </summary>
    public static GridMap? PickMap(IReadOnlyList<GridMap> maps, IReadOnlyList<(Vector3 At, bool Spawn)> seen, double seconds)
    {
        List<Vector3> spawns = [.. seen.Where(s => s.Spawn).Select(s => s.At)];
        if (spawns.Count > 0)
        {
            (GridMap Map, float Score) best = maps.Select(m => (m, SpawnScore(m, spawns))).MinBy(x => x.Item2);
            if (best.Score < 3f)
                return best.Map;
        }
        if (seconds < 10 || seen.Count == 0)
            return null;
        return maps.FirstOrDefault(m => m.Nav is { } nav && seen.All(s => nav.Floor(s.At, out _, out _, across: 1f, below: 3f, above: 0.5f)));
    }
}

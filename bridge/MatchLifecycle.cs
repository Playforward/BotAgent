using System.Numerics;
using BotBrain.Maps;

namespace BotAgent.Bridge;

/// <summary>
/// Tracks world snapshots and manages immediate match teardown/re-opening on map switches,
/// world resets, entity-table turnover, or world silence (&gt; <see cref="SilenceS"/>): a game that froze, crashed or
/// was closed sends nothing more, so its match is ended by the clock (<see cref="Tick"/>).
/// </summary>
public sealed class MatchLifecycle
{
    /// <summary>The world unheard for this long, seconds: the match is over [guess: longer than a level's hitches].</summary>
    public const double SilenceS = 10;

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
    private readonly Dictionary<uint, Vector3> _lastSighting = [];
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

    /// <summary>
    /// Once a second or so, whether or not the game says anything: ends the match of a game that has gone silent.
    /// Until 2026-12-23 only the next world message did, and a frozen game sends none: one match was played on by
    /// nobody, and recorded, for eight hours. The next world message starts a new one.
    /// </summary>
    public void Tick(DateTime now)
    {
        if (CurrentMatch is null || (now - _lastWorld).TotalSeconds <= SilenceS)
            return;
        _log?.Invoke($"match ended (nothing from the game for {SilenceS:0} s)");
        CurrentMatch.Dispose();
        CurrentMatch = null;
        ResetCount++;
    }

    public void OnWorld(uint frame, PlayerRecord[] players, DateTime now)
    {
        bool reset = false;
        string? resetReason = null;
        List<Vector3>? switchedSpawns = null;

        if (_lastWorld != DateTime.MinValue && (now - _lastWorld).TotalSeconds > SilenceS)
        {
            reset = true;
            resetReason = $"world messages resumed after >{SilenceS:0} s silence";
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
        else if (CurrentMatch is not null && _maps.Count > 1 && SpawnedOnDifferentMap(CurrentMatch.Map, players, out List<Vector3> freshSpawns))
        {
            reset = true;
            resetReason = "player spawned on a different map";
            switchedSpawns = freshSpawns;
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
            _lastSighting.Clear();
            _lastState.Clear();
            _activePlayerIds.Clear();
            _hadPlayers = false;
            if (switchedSpawns is not null)
                foreach (Vector3 s in switchedSpawns)
                    _sightings.Add((s, true));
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
            if (switchedSpawns is null && alive)
            {
                Vector3 pos = _space.ToBrain(p.Pos);
                if (_lastState.TryGetValue(p.Id, out byte was) && was != _space.AliveState)
                {
                    _sightings.Add((pos, true));
                    _lastSighting[p.Id] = pos;
                }
                else if (_sightings.Count < 64
                         && (!_lastSighting.TryGetValue(p.Id, out Vector3 prev) || Vector3.DistanceSquared(pos, prev) >= 4f))
                {
                    _sightings.Add((pos, false));
                    _lastSighting[p.Id] = pos;
                }
            }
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

    private bool SpawnedOnDifferentMap(GridMap current, PlayerRecord[] players, out List<Vector3> freshSpawns)
    {
        freshSpawns = [];
        foreach (PlayerRecord p in players)
        {
            bool alive = p.State == _space.AliveState;
            if (alive && ((_lastState.TryGetValue(p.Id, out byte was) && was != _space.AliveState)
                          || !_lastState.ContainsKey(p.Id)))
                freshSpawns.Add(_space.ToBrain(p.Pos));
        }
        if (freshSpawns.Count == 0)
            return false;
        float currentScore = SpawnScore(current, freshSpawns);
        if (currentScore < 3f)
            return false;
        GridMap? other = PickMap(_maps, [.. freshSpawns.Select(s => (s, true))], 0);
        return other is not null && !ReferenceEquals(other, current);
    }

    private static float SpawnScore(GridMap map, IReadOnlyList<Vector3> spawns)
    {
        Vector3[] points = [.. map.PointsOf(MapPointKind.Spawn).Select(p =>
            new Vector3(p.Position, float.IsNaN(p.Height) ? map.GroundAt(p.Position) : p.Height))];
        return points.Length == 0 ? float.MaxValue
            : spawns.Average(s => points.Min(p => Vector3.Distance(p, s)));
    }

    /// <summary>
    /// Picks the map whose spawn points are nearest where people came alive (mean 3D distance &lt; 3 m).
    /// After 10 s with no spawn transition seen, checks standing near a spawn (&lt; 2 m), else picks
    /// the map whose navmesh covers the most sightings (at least 80% of them), breaking ties by
    /// 3D proximity to that map's spawn points.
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
        List<Vector3> all = [.. seen.Select(s => s.At)];
        (GridMap Map, float Score) nearSpawn = maps.Select(m => (m, SpawnScore(m, all))).MinBy(x => x.Item2);
        if (nearSpawn.Score < 2f)
            return nearSpawn.Map;
        List<(GridMap Map, int Hits, float Score)> scored = [];
        int maxHits = 0;
        foreach (GridMap m in maps)
        {
            if (m.Nav is not { } nav)
                continue;
            int hits = all.Count(p => nav.Floor(p, out _, out _, across: 1f, below: 3f, above: 0.5f));
            if (hits <= 0)
                continue;
            if (hits > maxHits)
                maxHits = hits;
            scored.Add((m, hits, SpawnScore(m, all)));
        }
        int minRequired = all.Count < 5 ? all.Count : (all.Count * 4 + 4) / 5;
        if (maxHits < minRequired || maxHits == 0)
            return null;
        return scored.Where(x => x.Hits == maxHits).MinBy(x => x.Score).Map;
    }
}

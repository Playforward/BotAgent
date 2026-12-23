using System.Numerics;

namespace BotAgent.Bridge;

/// <summary>
/// One bot as the bridge runs it, whatever the game: its seat in the host's match, its body on the map (in the
/// brain's space) and the controls the brain last sent. What only one game needs lives in the game's adapter
/// (<see cref="IGameAdapter"/>), which keeps it in <see cref="GameState"/>.
/// </summary>
public sealed class BridgeBot(int slot, string name, byte team)
{
    public readonly int Slot = slot;
    public readonly string Name = name;
    public readonly byte Team = team;
    public uint Request = uint.MaxValue;
    public DateTime AskedAt;
    /// <summary>The agent's seat handle, 0 until the agent opened it.</summary>
    public uint Seat;
    /// <summary>The id of the seat's current (alive) player record, 0 while it has none.</summary>
    public uint Entity;
    public bool Alive;
    // In the brain's space: ground position, height of the feet, yaw; the object's height above its feet.
    public Vector2 Position, Velocity;
    public float Height, FallSpeed, Yaw, Pitch, Lift;
    public long Polygon;
    public Vector3 Sent;
    public bool Sprinting;
    /// <summary>In a flight the adapter runs (a jump, a launch), and its speed up, m/s.</summary>
    public bool InAir;
    /// <summary>How much faster than the profile's player it runs and sprints (the adapter's: a movement gadget).</summary>
    public float RunPace = 1f, SprintPace = 1f;
    public float VZ;
    /// <summary>Stance the adapter reports to the brain (when its game has the verbs).</summary>
    public bool Crouched, Prone, Aiming;
    /// <summary>Rounds in the magazine as the adapter counts them (-1 not known yet), for the brain's agent record.</summary>
    public int InMag = -1;
    /// <summary>Rounds carried outside the magazine as the adapter counts them (-1 not known: the brain is told 999).</summary>
    public int Reserve = -1;
    // Controls cached from the latest Act frame (neutralized if stale > 250 ms).
    public float MoveX, MoveY, LookX, LookY;
    public uint Held;
    public (ushort, uint) MessageFailure;
    public int Corrections;
    /// <summary>
    /// Where it last stood on the navigation mesh (feet, polygon; polygon 0: nowhere yet this life), and how often it
    /// was put back there because it had left the mesh (a fall with no floor under it, a correction into nowhere).
    /// </summary>
    public Vector3 LastGood;
    public long LastGoodPolygon;
    public int PutBack;
    /// <summary>
    /// With the host's mover (game.json bridge "mover"): the body follows where the game has it, so a put-back only
    /// happens if the player updates place it (seat message op 10, MOVE_PLACE). Set by <see cref="ReturnToLastGood"/>;
    /// every update carries it until the game shows the body there (an update can be lost).
    /// </summary>
    public bool PlacePending;
    /// <summary>With the mover: the game's height last tick (brain space), ticks it hasn't moved up or down, and how
    /// long the body has been off the mesh while standing (ms).</summary>
    public float GameZ;
    public int StillTicks, NearFloorTicks;
    public float OffMeshMs;
    /// <summary>With the mover: after a placement, the game's copy still shows the old spot for some frames; the body
    /// is not made to follow it before this time (host clock, ms).</summary>
    public long FollowFromMs;
    /// <summary>With the mover: a flight just started (the adapter's jump or launch); its upward speed goes to the host
    /// once, as a jump from the ground, and the host's gravity flies it from there.</summary>
    public bool FlightKick
    {
        get => KickTicks > 0;
        set => (KickTicks, KickSpeed) = value ? (KickRepeat, VZ) : (0, 0);
    }
    /// <summary>The kick goes in this many updates (one may be lost; the host takes only the first, on the ground).</summary>
    public const int KickRepeat = 4;
    public int KickTicks;
    public float KickSpeed;
    /// <summary>With the mover: the velocity the last update asked for (kept on the mesh), and the one the body really
    /// had over the last moments (m/s, brain space; what its animation shows).</summary>
    public Vector2 SentVelocity;
    public Vector3 Moved;
    /// <summary>With the mover: the way off an edge it is dropping along (the link's far end) and since when.</summary>
    public Vector3? DropTo;
    /// <summary>Where it stood when it took that link: the way over the edge, and the height it has to come down from.</summary>
    public Vector3 DropFrom;
    public long DropSinceMs;
    /// <summary>How long it has been in the air (a flight or a fall), ms.</summary>
    public float AirMs;
    /// <summary>A shot went this tick (its animation).</summary>
    public bool ShotNow;

    private readonly (Vector3 At, long Ms)[] _track = new (Vector3, long)[8];
    private int _trackNext;

    /// <summary>Notes where the body is now: <see cref="Moved"/> is its speed over the last 150 ms or so.</summary>
    public void Track(Vector3 at, long ms)
    {
        _track[_trackNext] = (at, ms);
        _trackNext = (_trackNext + 1) % _track.Length;
        (Vector3 At, long Ms) old = (at, ms);
        foreach ((Vector3 At, long Ms) t in _track)
            if (t.Ms != 0 && ms - t.Ms <= 170 && t.Ms < old.Ms)
                old = t;
        Moved = ms - old.Ms >= 60 ? (at - old.At) * (1000f / (ms - old.Ms)) : Moved;
    }

    /// <summary>Forgets it (a new body, a placement).</summary>
    public void ClearTrack()
    {
        Array.Clear(_track);
        Moved = default;
        AirMs = 0;
        DropTo = null;
    }

    /// <summary>Puts the body back where it last stood on the mesh; false when it has not stood on it yet.</summary>
    public bool ReturnToLastGood()
    {
        if (LastGoodPolygon == 0)
            return false;
        Position = new Vector2(LastGood.X, LastGood.Y);
        Height = LastGood.Z;
        Polygon = LastGoodPolygon;
        Velocity = default;
        InAir = false;
        VZ = 0;
        FallSpeed = 0;
        PutBack++;
        PlacePending = true;
        OffMeshMs = 0;
        ClearTrack();
        KickTicks = 0;
        return true;
    }
    /// <summary>The game adapter's own per-bot state.</summary>
    public object? GameState;

    /// <summary>Positions sent lately (brain space) and when, to tell the game's lag from a move by the game.</summary>
    private readonly (Vector3 At, long Ms)[] _sent = new (Vector3, long)[48];
    private int _sentNext;

    public void Remember(Vector3 at, long ms)
    {
        _sent[_sentNext] = (at, ms);
        _sentNext = (_sentNext + 1) % _sent.Length;
    }

    /// <summary>Whether the bot was sent within <paramref name="range"/> m of <paramref name="at"/> since <paramref name="sinceMs"/>.</summary>
    public bool WasSentNear(Vector3 at, float range, long sinceMs)
    {
        foreach ((Vector3 p, long ms) in _sent)
            if (ms >= sinceMs && ms != 0 && Vector3.DistanceSquared(p, at) <= range * range)
                return true;
        return false;
    }
}

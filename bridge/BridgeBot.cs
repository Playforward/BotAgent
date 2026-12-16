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
        return true;
    }
    /// <summary>The game adapter's own per-bot state.</summary>
    public object? GameState;

    /// <summary>Positions sent lately (brain space) and when, to tell the game's lag from a move by the game.</summary>
    private readonly (Vector3 At, long Ms)[] _sent = new (Vector3, long)[32];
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

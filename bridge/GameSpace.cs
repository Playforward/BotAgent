using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using BotBrain.BodyKit;

namespace BotAgent.Bridge;

/// <summary>An animation by name, its animation-tree node id and its length in ms (game.json anims layers: [name,
/// weight, node, length]; 0 = not known).</summary>
public readonly record struct AnimState(string Name, ushort Node, int LengthMs = 0);

/// <summary>A networked animation layer: tracker id, its weight set (body-part mask), and what it plays standing still,
/// moving and (optional) reloading, played once; in the air; and crouched, still and moving (game.json "crouch",
/// "crouch_moving"; a crouched layer with no crouch_moving plays its crouch animation moving too).</summary>
public readonly record struct AnimLayer(byte Tracker, uint WeightSet, AnimState Still, AnimState Moving, AnimState? Reload = null, AnimState? Air = null, AnimState? AirUp = null,
    AnimState? Crouch = null, AnimState? CrouchMoving = null);

/// <summary>How a launch pad kind flies a body (game.json bridge "launch" kinds): metres and seconds.</summary>
public sealed record LaunchKind(string Name, float SpeedUp, float Gravity, float KeepAcross, float AirAccel, float AirMax);

/// <summary>A launch pad on the current level (games/&lt;game&gt;/pads/&lt;map&gt;.json, brain space): centre, floor height,
/// half size across, and its kind.</summary>
public sealed record LaunchPad(string Name, Vector2 Centre, float Floor, Vector2 Half, float Height, LaunchKind Kind)
{
    /// <summary>Whether feet at <paramref name="feet"/> stand in the pad's volume (with a body's radius around them).</summary>
    public bool Holds(Vector3 feet, float radius) =>
        MathF.Abs(feet.X - Centre.X) <= Half.X + radius && MathF.Abs(feet.Y - Centre.Y) <= Half.Y + radius
        && feet.Z >= Floor - 0.3f && feet.Z <= Floor + Height;
}

/// <summary>One player as the agent reported it this frame, in game space.</summary>
/// <param name="Weapon">The player's current weapon (game.json world field "weapon", optional: 0 = none or not reported).</param>
/// <param name="WeaponCached">A weapon record whose arsenal slot is <paramref name="WeaponSlot"/> (world fields "weapon_cached", "weapon_slot", optional).</param>
/// <param name="Ammo">Optional current ammo count (world field "ammo", 0 when absent).</param>
/// <param name="Firing">Optional firing flag byte (world field "firing", 0 when absent).</param>
/// <param name="Crouched">Optional crouched flag byte (world field "crouched", 0 when absent).</param>
/// <param name="FiredAt">Optional game time of the player's last shot (world field "fired_at", f64; 0 when absent): a value
/// later than the one before means the player fired since.</param>
/// <param name="ClientPos">Optional position the player's own last update gave (world field "client_pos"; zero when absent):
/// for a seat, where the host's mover has its body; <paramref name="Pos"/>, the object, trails it.</param>
/// <param name="View">Optional view rotation, with pitch (world field "view_rot"; zero when absent).</param>
public readonly record struct PlayerRecord(uint Id, byte State, byte Team, Vector3 Pos, Quaternion Rot, float Hp, float HpMax, uint Client, uint Net, uint Weapon = 0, uint WeaponCached = 0, uint WeaponSlot = 0, uint Ammo = 0, byte Firing = 0, byte Crouched = 0, double FiredAt = 0, Vector3 ClientPos = default, Quaternion View = default)
{
    /// <summary>A bot seat: a client with no network connection (game.json world field "net").</summary>
    public bool IsSeat => Net == 0 && Client != 0;

    /// <summary>Where a seat's body is: its last update's position, unless that is far from the object (another life's, not
    /// set yet, or not reported); game units.</summary>
    public Vector3 BodyAt(float reach) => ClientPos != default && Vector3.DistanceSquared(ClientPos, Pos) <= reach * reach ? ClientPos : Pos;
}

/// <summary>
/// What the bridge knows about a game, all from its game.json: the world record layout (the same rules as
/// tools/build.py: u32 id, then each field padded to 4 bytes), which world state means alive, and how game space
/// maps to the brain's (the "bridge" section).
/// </summary>
public sealed class GameSpace
{
    private static readonly Dictionary<string, int> TypeSize = new()
    {
        ["u8"] = 1, ["s8"] = 1, ["u16"] = 2, ["s16"] = 2, ["u32"] = 4, ["s32"] = 4, ["f32"] = 4, ["f64"] = 8,
    };

    private readonly Dictionary<string, (int Offset, string Type, int Count)> _fields = [];

    public int RecordSize { get; }
    /// <summary>
    /// The smallest record decoded: up to the end of the last field the bridge needs. An agent built before optional
    /// fields were added to the end of game.json "world" sends shorter records; those fields then read as absent.
    /// </summary>
    public int MinRecordSize { get; }
    public float UnitsPerMetre { get; }
    public CoordSpace Space { get; }
    public string MapPrefix { get; }
    public string MapSuffix { get; }
    public string? ProfilePath { get; }
    /// <summary>The game's adapter by name (game.json bridge "adapter"; null: the bridge takes the game folder's name).</summary>
    public string? AdapterName { get; }

    /// <summary>The game's gravity for falling bodies, m/s2 (game.json bridge "gravity"; 0 = the motor's default).</summary>
    public float Gravity { get; }

    /// <summary>Launch pad kinds the body flies (game.json bridge "launch"), and where each level's pads are.</summary>
    public IReadOnlyList<LaunchKind> LaunchKinds { get; } = [];

    /// <summary>
    /// Where the host keeps whether a match is being played (game.json bridge "playing"; null = always taken as played):
    /// a u32 at <see cref="PlayingGate.Pointer"/> (in the game's own data) points at a block whose u32 at
    /// <see cref="PlayingGate.Offset"/> is the game state, played while it is one of <see cref="PlayingGate.States"/>.
    /// </summary>
    public PlayingGate? Playing { get; }

    /// <summary>What wins the match (game.json bridge "race"; null: the brain is not told).</summary>
    public RaceSpec? Race { get; }

    /// <summary>The agent's count of what it put right on bots' bodies (game.json bridge "body_check"; null: none kept).</summary>
    public BodyCheckSpec? BodyChecks { get; }

    /// <summary>The player's own jump (the launch kind named "jump"), flown on the map's jump links; null = bots don't jump.</summary>
    public LaunchKind? JumpKind => LaunchKinds.FirstOrDefault(k => k.Name == "jump");
    private readonly string _padsDir;

    private static uint Hex(JsonElement v) => v.ValueKind == JsonValueKind.Number ? v.GetUInt32()
        : Convert.ToUInt32(v.GetString()!, 16);

    /// <summary>The level's launch pads of a known kind (none when the level has no pads file).</summary>
    public List<LaunchPad> Pads(string mapId)
    {
        string path = Path.Combine(_padsDir, mapId + ".json");
        if (!File.Exists(path))
            return [];
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        List<LaunchPad> pads = [];
        foreach (JsonElement p in doc.RootElement.GetProperty("pads").EnumerateArray())
            if (LaunchKinds.FirstOrDefault(k => k.Name == p.GetProperty("kind").GetString()) is { } kind)
                pads.Add(new LaunchPad(p.GetProperty("name").GetString()!, new Vector2(p.GetProperty("x").GetSingle(), p.GetProperty("y").GetSingle()),
                    p.GetProperty("floor").GetSingle(), new Vector2(p.GetProperty("half")[0].GetSingle(), p.GetProperty("half")[1].GetSingle()),
                    p.GetProperty("height").GetSingle(), kind));
        return pads;
    }
    /// <summary>The world "state" value of a living player (game.json seats PLAYER_ALIVE).</summary>
    public int AliveState { get; }
    /// <summary>Game units from a player's position up to its view (game.json bridge eye_height).</summary>
    public float EyeHeight { get; }
    /// <summary>Move bots with the game's player update (seat messages) rather than memory writes (game.json bridge moves).</summary>
    public bool MoveByMessages { get; }
    /// <summary>
    /// game.json bridge "mover" "enabled": the player update's position goes through the agent's host-physics mover
    /// (seat message op 10, runtime/mover.c): the bridge sends the velocity it wants, the host's physics world decides
    /// where the bot ends up. Needs an agent built with game.json "mover".
    /// </summary>
    public bool Mover { get; init; }
    /// <summary>Where a standing body looks from, metres above its feet, given how far above them its position is.</summary>
    public float EyeAbove(float lift) => lift + EyeHeight / UnitsPerMetre;

    /// <summary>With the mover: how far above its feet a standing body's position is, m (game.json mover floats HALF).</summary>
    public float MoverHalf { get; }
    /// <summary>Animation layers (game.json anims layers): tracker id and the animation standing still and moving.</summary>
    public IReadOnlyList<AnimLayer> AnimLayers { get; }

    /// <summary>How long a reload takes, from the reload animation's length (game.json anims; 0 = not known).</summary>
    public int ReloadMs { get; }
    private readonly List<string> _writerMethods = [];
    private readonly Dictionary<string, int> _writerChars = [];
    private readonly List<string> _serializers = [];
    /// <summary>Client messages the bridge sends for bots (game.json bridge "messages"), by name.</summary>
    public IReadOnlyDictionary<string, MessageTemplate> Messages => _messages;
    private readonly Dictionary<string, MessageTemplate> _messages = [];
    /// <summary>Does the world report each player's current weapon (field "weapon")?</summary>
    public bool ReportsWeapon => _fields.ContainsKey("weapon");
    /// <summary>Names of the agent's log hooks by source index (game.json "log" hooks).</summary>
    public IReadOnlyList<string> LogHooks { get; }

    /// <summary>Index of a writer method in game.json "messages" writer_methods (the agent's MSG_OP_WRITE).</summary>
    public int WriterMethod(string name)
    {
        int i = _writerMethods.IndexOf(name);
        return i >= 0 ? i : throw new InvalidDataException($"game.json messages has no writer method \"{name}\"");
    }

    /// <summary>Character width (8 or 16) of a text writer method (game.json writer_methods "chars").</summary>
    public int WriterChars(string name) => _writerChars.TryGetValue(name, out int c) ? c
        : throw new InvalidDataException($"game.json writer method \"{name}\" has no \"chars\": not a text method");

    /// <summary>Index of a serializer in game.json "messages" serializers (the agent's MSG_OP_STRUCT).</summary>
    public int Serializer(string name)
    {
        int i = _serializers.IndexOf(name);
        return i >= 0 ? i : throw new InvalidDataException($"game.json messages has no serializer \"{name}\"");
    }

    /// <summary>The game's folder (games/&lt;game&gt;): game.json and the game's data files.</summary>
    public string GameDir { get; }

    public GameSpace(string gameDir)
    {
        GameDir = gameDir;
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(gameDir, "game.json")));
        JsonElement root = doc.RootElement;
        int offset = 4;
        foreach (JsonElement f in root.GetProperty("world").GetProperty("fields").EnumerateArray())
        {
            string type = f.GetProperty("type").GetString()!;
            int count = f.TryGetProperty("count", out JsonElement c) ? c.GetInt32() : 1;
            _fields[f.GetProperty("name").GetString()!] = (offset, type, count);
            offset += (TypeSize[type] * count + 3) & ~3;
        }
        RecordSize = offset;
        foreach (string need in new[] { "state", "team", "pos", "rot", "hp", "hp_max", "client", "net" })
            if (!_fields.ContainsKey(need))
                throw new InvalidDataException($"game.json world has no \"{need}\" field; the bridge needs it");
        MinRecordSize = new[] { "state", "team", "pos", "rot", "hp", "hp_max", "client", "net" }
            .Max(n => _fields[n].Offset + TypeSize[_fields[n].Type] * _fields[n].Count);
        JsonElement bridge = root.GetProperty("bridge");
        UnitsPerMetre = bridge.GetProperty("units_per_metre").GetSingle();
        string? upAxisRaw = bridge.GetProperty("up_axis").GetString();
        UpAxis upAxis = upAxisRaw switch
        {
            "y" => UpAxis.Y,
            "z" => UpAxis.Z,
            _ => throw new InvalidDataException($"unsupported up_axis \"{upAxisRaw}\"; expected \"y\" or \"z\""),
        };
        string? yawRaw = bridge.GetProperty("yaw").GetString();
        bool validYaw = upAxis == UpAxis.Y ? yawRaw == "quat_y" : yawRaw is "quat_z" or "quat";
        if (!validYaw)
            throw new InvalidDataException($"unsupported yaw \"{yawRaw}\" for {upAxisRaw}-up game");
        Handedness handedness = bridge.TryGetProperty("handedness", out JsonElement handEl) && handEl.GetString() == "left"
            ? Handedness.LeftHanded
            : Handedness.RightHanded;
        float forwardSign = bridge.TryGetProperty("forward_sign", out JsonElement fwdEl) ? fwdEl.GetSingle() : 1f;
        float pitchSign = bridge.TryGetProperty("pitch_sign", out JsonElement pitchEl) ? pitchEl.GetSingle() : 1f;
        Space = new CoordSpace(upAxis, handedness, UnitsPerMetre, forwardSign, pitchSign);
        MapPrefix = bridge.GetProperty("map_prefix").GetString()!;
        MapSuffix = bridge.TryGetProperty("map_suffix", out JsonElement s) ? s.GetString()! : "";
        if (bridge.TryGetProperty("profile", out JsonElement p))
            ProfilePath = Path.GetFullPath(Path.Combine(gameDir, "..", "..", p.GetString()!));
        AdapterName = bridge.TryGetProperty("adapter", out JsonElement adapter) ? adapter.GetString() : null;
        EyeHeight = bridge.TryGetProperty("eye_height", out JsonElement eye) ? eye.GetSingle() : 0;
        Gravity = bridge.TryGetProperty("gravity", out JsonElement grav) ? grav.GetSingle() : 0;
        _padsDir = Path.Combine(gameDir, "pads");
        if (bridge.TryGetProperty("launch", out JsonElement launch))
            LaunchKinds = [.. launch.GetProperty("kinds").EnumerateArray().Select(k => new LaunchKind(k.GetProperty("name").GetString()!,
                k.GetProperty("speed_up").GetSingle(), k.GetProperty("gravity").GetSingle(), k.GetProperty("keep_across").GetSingle(),
                k.GetProperty("air_accel").GetSingle(), k.GetProperty("air_max").GetSingle()))];
        MoveByMessages = bridge.TryGetProperty("moves", out JsonElement mv) && mv.GetString() == "messages";
        Mover = bridge.TryGetProperty("mover", out JsonElement mover) && mover.TryGetProperty("enabled", out JsonElement mon)
            && mon.GetBoolean();
        MoverHalf = root.TryGetProperty("mover", out JsonElement agentMover)
            ? agentMover.GetProperty("floats").GetProperty("HALF").GetProperty("value").GetSingle() / UnitsPerMetre : 1f;
        if (bridge.TryGetProperty("body_check", out JsonElement bc))
            BodyChecks = new BodyCheckSpec(Hex(bc.GetProperty("address")), Hex(bc.GetProperty("magic")),
                [.. bc.GetProperty("fields").EnumerateArray().Select(f => f.GetString()!)]);
        if (bridge.TryGetProperty("playing", out JsonElement pl))
            Playing = new PlayingGate(Hex(pl.GetProperty("pointer")), Hex(pl.GetProperty("offset")),
                [.. pl.GetProperty("states").EnumerateArray().Select(v => (uint)v.GetInt32())]);
        if (bridge.TryGetProperty("race", out JsonElement race))
            Race = new RaceSpec(race.GetProperty("target").GetSingle(), race.GetProperty("minutes").GetSingle());
        List<AnimLayer> layers = [];
        if (root.TryGetProperty("anims", out JsonElement anims))
            foreach (JsonElement l in anims.GetProperty("layers").EnumerateArray())
            {
                static AnimState State(JsonElement s) => new(s[0].GetString()!, s.GetArrayLength() > 2 ? (ushort)s[2].GetInt32() : (ushort)0,
                    s.GetArrayLength() > 3 ? s[3].GetInt32() : 0);
                layers.Add(new AnimLayer((byte)Convert.ToInt32(l.GetProperty("tracker").GetString()![2..], 16),
                    l.TryGetProperty("weight_set", out JsonElement ws) ? (uint)ws.GetInt32() : uint.MaxValue,
                    State(l.GetProperty("still")), State(l.GetProperty("moving")),
                    l.TryGetProperty("reload", out JsonElement rl) ? State(rl) : null,
                    l.TryGetProperty("air", out JsonElement air) ? State(air) : null,
                    l.TryGetProperty("air_up", out JsonElement up) ? State(up) : null,
                    l.TryGetProperty("crouch", out JsonElement cr) ? State(cr) : null,
                    l.TryGetProperty("crouch_moving", out JsonElement cm) ? State(cm) : null));
            }
        AnimLayers = layers;
        ReloadMs = layers.Select(l => l.Reload?.LengthMs ?? 0).DefaultIfEmpty(0).Max();
        if (root.TryGetProperty("messages", out JsonElement msgs))
        {
            foreach (JsonElement w in msgs.GetProperty("writer_methods").EnumerateArray())
            {
                _writerMethods.Add(w.GetProperty("name").GetString()!);
                if (w.TryGetProperty("chars", out JsonElement ch))
                    _writerChars[w.GetProperty("name").GetString()!] = ch.GetInt32();
            }
            if (msgs.TryGetProperty("serializers", out JsonElement sers))
                foreach (JsonElement z in sers.EnumerateArray())
                    _serializers.Add(z.GetProperty("name").GetString()!);
        }
        if (bridge.TryGetProperty("messages", out JsonElement templates))
            foreach (JsonProperty t in templates.EnumerateObject())
                if (t.Value.ValueKind == JsonValueKind.Object)
                    _messages[t.Name] = new MessageTemplate(t.Name, t.Value.GetProperty("ops"), this);
        List<string> hooks = [];
        if (root.TryGetProperty("log", out JsonElement log))
            foreach (JsonElement h in log.GetProperty("hooks").EnumerateArray())
                hooks.Add(h.GetProperty("name").GetString()!);
        LogHooks = hooks;
        AliveState = ParseInt(root.GetProperty("seats").GetProperty("values").GetProperty("PLAYER_ALIVE").GetProperty("value"));
    }

    private static int ParseInt(JsonElement e) => e.ValueKind == JsonValueKind.Number ? e.GetInt32()
        : e.GetString()! is var t && t.StartsWith("0x") ? Convert.ToInt32(t[2..], 16) : int.Parse(t);

    private float F(ReadOnlySpan<byte> r, string name, int i = 0) => BinaryPrimitives.ReadSingleBigEndian(r[(_fields[name].Offset + 4 * i)..]);

    private uint U(ReadOnlySpan<byte> r, string name)
    {
        (int o, string t, _) = _fields[name];
        return t switch
        {
            "u8" or "s8" => r[o],
            "u16" or "s16" => BinaryPrimitives.ReadUInt16BigEndian(r[o..]),
            _ => BinaryPrimitives.ReadUInt32BigEndian(r[o..]),
        };
    }

    public PlayerRecord Decode(ReadOnlySpan<byte> r) => new(
        BinaryPrimitives.ReadUInt32BigEndian(r), (byte)U(r, "state"), (byte)U(r, "team"),
        new Vector3(F(r, "pos"), F(r, "pos", 1), F(r, "pos", 2)),
        new Quaternion(F(r, "rot"), F(r, "rot", 1), F(r, "rot", 2), F(r, "rot", 3)),
        F(r, "hp"), F(r, "hp_max"), U(r, "client"), U(r, "net"), Opt(r, "weapon"), Opt(r, "weapon_cached"), Opt(r, "weapon_slot"),
        Opt(r, "ammo"), (byte)Opt(r, "firing"), (byte)Opt(r, "crouched"), OptF64(r, "fired_at"),
        Has(r, "client_pos") ? new Vector3(F(r, "client_pos"), F(r, "client_pos", 1), F(r, "client_pos", 2)) : default,
        Has(r, "view_rot") ? new Quaternion(F(r, "view_rot"), F(r, "view_rot", 1), F(r, "view_rot", 2), F(r, "view_rot", 3)) : default);

    /// <summary>How far up a player looks (radians): from its view rotation where the game reports a sound one that faces
    /// about where its body does, else its body's (yaw only in GCI: 0).</summary>
    public float PitchOf(in PlayerRecord p) =>
        MathF.Abs(p.View.Length() - 1f) < 0.02f && MathF.Abs(Wrap(Space.BrainYaw(p.View) - Space.BrainYaw(p.Rot))) < 1f
            ? Space.BrainPitch(p.View) : Space.BrainPitch(p.Rot);

    /// <summary>Whether optional field <paramref name="name"/> is in game.json and inside this record (an older agent's is shorter).</summary>
    private bool Has(ReadOnlySpan<byte> r, string name) =>
        _fields.TryGetValue(name, out var f) && f.Offset + TypeSize[f.Type] * f.Count <= r.Length;

    private uint Opt(ReadOnlySpan<byte> r, string name) => Has(r, name) ? U(r, name) : 0;

    private double OptF64(ReadOnlySpan<byte> r, string name) => !Has(r, name) ? 0
        : _fields[name].Type == "f64" ? BinaryPrimitives.ReadDoubleBigEndian(r[_fields[name].Offset..])
        : _fields[name].Type == "f32" ? BinaryPrimitives.ReadSingleBigEndian(r[_fields[name].Offset..]) : U(r, name);

    // Space adapter backed by BotBrain.BodyKit.CoordSpace.

    public Vector3 ToBrain(Vector3 game) => Space.ToBrain(game);

    public Vector3 DirectionToGame(Vector3 brain) => Space.DirectionToGame(brain);

    /// <summary>A direction in the brain's space (z up) as a game-space direction (y up).</summary>
    public static Vector3 GameDirection(Vector3 brain) => CoordSpace.YUpMetres.DirectionToGame(brain);

    public Vector3 ToGame(Vector2 ground, float height) => Space.ToGame(ground, height);

    /// <summary>
    /// The brain's yaw (radians, 0 along +x, counter-clockwise seen from above) for a game rotation about +y.
    /// Game yaw t = 2 atan2(qy, qw) turns +z toward +x, so the facing on the ground is (sin t, cos t) in the
    /// brain's (x, y), which is brain yaw pi/2 - t. [guess]: the LithTech convention, not measured yet.
    /// </summary>
    public static float BrainYaw(Quaternion q) => CoordSpace.YUpMetres.BrainYaw(q);

    /// <summary>
    /// Aim pitch (radians, positive up) from a LithTech object quaternion; returns 0 for yaw-only
    /// rotations or degenerate quaternions [guess].
    /// </summary>
    public static float BrainPitch(Quaternion q) => CoordSpace.YUpMetres.BrainPitch(q);

    public static Quaternion GameRotation(float brainYaw) => CoordSpace.YUpMetres.GameRotation(brainYaw);

    public static float Wrap(float angle) => FootBodyMotor.WrapAngle(angle);
}

/// <summary>Where the host keeps its game state, and the states in which a match is being played (game.json bridge "playing").</summary>
public sealed record PlayingGate(uint Pointer, uint Offset, IReadOnlyList<uint> States);

/// <summary>The agent's body check block: a magic number, then one u32 per field (runtime/agent.h struct body_check).</summary>
public sealed record BodyCheckSpec(uint Address, uint Magic, IReadOnlyList<string> Fields);

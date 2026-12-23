using System.Numerics;
using System.Text.Json;
using BotBrain.BodyKit;

namespace BotAgent.Bridge.Adapters;

/// <summary>One tracker of a player update's animation section: what it plays, looping or once, and whether it starts
/// over (needed to play the same animation again; otherwise the host leaves a running one alone).</summary>
public readonly record struct AnimPlay(byte Tracker, uint WeightSet, AnimState State, bool Loop, bool Restart = false);

/// <summary>How a weapon's shots spread (Siren.gamedb Arsenal/WeaponAccuracy): what each stance's bloom goes to (0..1 of
/// the way from the narrowest to the widest cone) and how fast it gets there a second, up and down.</summary>
public sealed record WeaponAccuracy(float Still, float Walk, float Run, float Air, float CrouchStill, float CrouchWalk, float UpPerS, float DownPerS);

/// <summary>What a bot does, as far as its animation shows it.</summary>
/// <param name="Speed">Speed over the ground, m/s.</param>
/// <param name="Heading">Which way it moves, from where it faces: radians, positive to its left.</param>
/// <param name="Firing">A shot went this tick.</param>
/// <param name="ShotEveryMs">The held gun's time between shots.</param>
public readonly record struct BodyState(float Speed, float Heading, bool Sprinting, bool Crouched, bool Aiming, bool Rising, bool Falling,
    bool Reloading, bool Firing, float ShotEveryMs, uint? Weapon);

/// <summary>
/// GCI's body tables (games/gci/body.json, made from the game's files by RE-Work/gci/tools/bodytables.py): the
/// animation and animation-tree node a console plays for each posture, direction and weapon, and each weapon's bloom.
/// </summary>
public sealed class GciBodyTable
{
    /// <summary>Directions in body.json, by eighths of a turn to the left of straight ahead.</summary>
    private static readonly string[] Eighths = ["F", "FL", "L", "BL", "B", "BR", "R", "FR"];

    private readonly Dictionary<string, AnimState> _lower = [], _upper = [];
    private readonly string?[] _weaponAnim;
    private readonly WeaponAccuracy?[] _accuracy;

    public GciBodyTable(string path)
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement root = doc.RootElement;
        static AnimState Anim(JsonElement a) => new(a[0].GetString()!, (ushort)a[1].GetInt32());
        foreach (JsonProperty posture in root.GetProperty("lower").EnumerateObject())
            foreach (JsonProperty move in posture.Value.EnumerateObject())
                if (move.Value.ValueKind == JsonValueKind.Array)
                    _lower[$"{posture.Name}/{move.Name}"] = Anim(move.Value);
                else if (move.Value.ValueKind == JsonValueKind.Object)
                    foreach (JsonProperty dir in move.Value.EnumerateObject())
                        _lower[$"{posture.Name}/{move.Name}/{dir.Name}"] = Anim(dir.Value);
        foreach (JsonProperty weapon in root.GetProperty("upper").EnumerateObject())
            foreach (JsonProperty posture in weapon.Value.EnumerateObject())
                foreach (JsonProperty state in posture.Value.EnumerateObject())
                    _upper[$"{weapon.Name}/{posture.Name}/{state.Name}"] = Anim(state.Value);
        _weaponAnim = [.. root.GetProperty("weapon_anim").EnumerateArray().Select(w => w.GetString())];
        _accuracy = [.. root.GetProperty("accuracy").EnumerateArray().Select(a =>
        {
            float F(string name) => a.GetProperty(name).GetSingle();
            return a.ValueKind != JsonValueKind.Object ? null
                : new WeaponAccuracy(F("still"), F("walk"), F("run"), F("air"), F("crouch_still"), F("crouch_walk"), F("up_per_s"), F("down_per_s"));
        })];
        foreach (string need in new[] { "stand/idle", "stand/jump", "stand/fall", "stand/run/F", "crouch/idle" })
            if (!_lower.ContainsKey(need))
                throw new InvalidDataException($"{path}: no lower animation {need}");
        if (!_upper.ContainsKey($"{DefaultWeapon}/stand/aim"))
            throw new InvalidDataException($"{path}: no upper animation for {DefaultWeapon}");
    }

    /// <summary>What a weapon with no set of its own (a gadget, bare hands) is held as: an animation every body has,
    /// rather than none (the bind pose).</summary>
    private const string DefaultWeapon = "WEAP_AssaultRifle";

    public WeaponAccuracy? Accuracy(uint? weapon) => weapon is { } w && w < _accuracy.Length ? _accuracy[w] : null;

    /// <summary>The lower body's animation going <paramref name="eighth"/> of a turn to the left of straight ahead; a
    /// pace with none that way (a sprint backward) takes the run's.</summary>
    public AnimState Lower(bool crouched, string pace, int eighth) =>
        _lower.TryGetValue($"{(crouched ? "crouch" : "stand")}/{pace}/{Eighths[eighth]}", out AnimState s) ? s
        : crouched ? _lower["crouch/idle"] : _lower.TryGetValue($"stand/run/{Eighths[eighth]}", out s) ? s : _lower["stand/run/F"];

    public AnimState Lower(bool crouched, string still) => _lower.TryGetValue($"{(crouched ? "crouch" : "stand")}/{still}", out AnimState s) ? s : _lower[$"stand/{still}"];

    /// <summary>The upper body's animation for the weapon held: the first of <paramref name="states"/> it has.</summary>
    public AnimState Upper(uint? weapon, bool crouched, params ReadOnlySpan<string> states)
    {
        string set = weapon is { } w && w < _weaponAnim.Length && _weaponAnim[w] is { } name && _upper.ContainsKey($"{name}/stand/aim") ? name : DefaultWeapon;
        foreach (string state in states)
            if ((crouched && _upper.TryGetValue($"{set}/crouch/{state}", out AnimState s)) || _upper.TryGetValue($"{set}/stand/{state}", out s))
                return s;
        return _upper[$"{set}/stand/aim"];
    }
}

/// <summary>
/// Picks what one bot's two networked trackers play each tick, as a console does for its own player, and when to send it:
/// at once when it changes, and again every so often, so a lost update does not leave a wrong pose (a player update is not
/// resent). A refresh does not restart anything: the host leaves an animation that is already playing alone.
/// </summary>
public sealed class GciAnimator(GciBodyTable table, IReadOnlyList<AnimLayer> trackers, int phaseMs)
{
    private const float StartMoving = 0.6f, StopMoving = 0.3f, StartRunning = 2.9f, StopRunning = 2.5f;
    /// <summary>How long a direction or pace is kept before another may replace it, how long the other must last to do
    /// so, ms, and how far past an eighth's edge the movement must turn (radians): no flicker between two animations
    /// while a bot turns and weaves (offline 2026-12-22: half of all leg animations lasted under 0.25 s) [guess].</summary>
    private const int KeepMs = 250, LastMs = 130;
    private const float PastEdge = 0.2f;
    /// <summary>Animation refresh, ms [guess: often enough that a lost one is not noticed, far under the every-tick
    /// updates of 2026-12-09].</summary>
    private const int RefreshMs = 700, ConfirmMs = 120;
    /// <summary>How long after its last shot a gun is still shown firing; how fast a gun must fire to loop [guess].</summary>
    private const int FireHoldMs = 180;
    private const float LoopFireUnderMs = 260f;
    private const int SelectMs = 450;

    private bool _moving, _running, _sprinting;
    private int _eighth;
    private (bool Moving, bool Running, bool Sprinting, int Eighth) _next;
    private long _nextSince;
    private long _lowerSince = long.MinValue / 2, _firedAt = long.MinValue / 2, _selectUntil, _sentAt = long.MinValue / 2;
    private bool _confirm;
    private uint? _weapon;
    private readonly List<AnimPlay> _now = [], _sent = [];

    /// <summary>A new body: everything goes again.</summary>
    public void Reset()
    {
        _sent.Clear();
        _moving = _running = _sprinting = false;
        _eighth = 0;
        _next = default;
        _firedAt = long.MinValue / 2;
        _selectUntil = 0;
        _weapon = null;
    }

    /// <summary>What to send this tick, null when there is nothing to.</summary>
    public IReadOnlyList<AnimPlay>? Next(in BodyState b, long nowMs)
    {
        if (b.Weapon != _weapon)
        {
            if (_weapon is not null && b.Weapon is not null)
                _selectUntil = nowMs + SelectMs;
            _weapon = b.Weapon;
        }
        _now.Clear();
        AnimPlay lower = Lower(b, nowMs), upper = Upper(b, nowMs);
        for (int i = 0; i < trackers.Count; i++)
            _now.Add((i == 0 ? lower : upper) with { Tracker = trackers[i].Tracker, WeightSet = trackers[i].WeightSet });

        bool changed = _sent.Count != _now.Count;
        for (int i = 0; i < _now.Count && !changed; i++)
            changed = _now[i].Restart || _now[i] != _sent[i] with { Restart = false };
        if (!changed && nowMs - _sentAt < (_confirm ? ConfirmMs : RefreshMs + phaseMs))
            return null;
        // A change goes twice (once more a moment later), then at the slow pace.
        _confirm = changed;
        _sentAt = nowMs;
        _sent.Clear();
        _sent.AddRange(_now);
        return _now;
    }

    private AnimPlay Lower(in BodyState b, long now)
    {
        if (b.Rising)
            return new AnimPlay(0, 0, table.Lower(false, "jump"), Loop: false);
        if (b.Falling)
            return new AnimPlay(0, 0, table.Lower(false, "fall"), Loop: true);
        bool moving = b.Speed > (_moving ? StopMoving : StartMoving), running = b.Speed > (_running ? StopRunning : StartRunning);
        // Kept while the movement is within its own eighth and a little past it.
        float eighthOf = MathF.PI / 4;
        int eighth = _eighth;
        if (!_moving || MathF.Abs(FootBodyMotor.WrapAngle(b.Heading - _eighth * eighthOf)) > eighthOf / 2 + PastEdge)
            eighth = (int)MathF.Round(b.Heading / eighthOf) & 7;
        var next = (moving, running, b.Sprinting && running, moving ? eighth : _eighth);
        if (next != _next)
            (_next, _nextSince) = (next, now);
        // Setting off shows at once; anything else once it has lasted, and what plays has had its time.
        if (next != (_moving, _running, _sprinting, _eighth)
            && ((moving && !_moving) || (now - _nextSince >= LastMs && now - _lowerSince >= KeepMs)))
        {
            (_moving, _running, _sprinting, _eighth) = next;
            _lowerSince = now;
        }
        return new AnimPlay(0, 0, !_moving ? table.Lower(b.Crouched, "idle")
            : table.Lower(b.Crouched, b.Crouched || !_running ? "walk" : _sprinting ? "sprint" : "run", _eighth), Loop: true);
    }

    private AnimPlay Upper(in BodyState b, long now)
    {
        if (b.Firing)
            _firedAt = now;
        if (b.Reloading)
            return Play(false, "reload", "aim");
        bool loops = b.ShotEveryMs <= LoopFireUnderMs;
        if (now - _firedAt < (loops ? Math.Max(FireHoldMs, (long)b.ShotEveryMs + 60) : FireHoldMs + 120))
        {
            // An automatic loops its fire while the shots keep coming; a slower gun plays it again for each shot.
            AnimPlay fire = b.Aiming ? Play(loops, "fire_sight", "fire", "aim") : _running && _moving ? Play(loops, "fire_run", "fire", "aim") : Play(loops, "fire", "aim");
            return fire with { Restart = !loops && b.Firing };
        }
        if (now < _selectUntil)
            return Play(false, "select", "aim");
        if (_moving && _sprinting && b is { Rising: false, Falling: false })
            return Play(true, "sprint", "aim_run", "aim");
        return b.Aiming ? Play(true, "sight", "aim") : _moving && _running ? Play(true, "aim_run", "aim") : Play(true, "aim");
    }

    private AnimPlay Play(bool loop, params ReadOnlySpan<string> states) => new(0, 0, table.Upper(_weapon, false, states), loop);
}

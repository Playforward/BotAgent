using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotAgent.Bridge.Adapters;

/// <summary>
/// Gotham City Impostors (NPUB30252 1.06): its part of the bridge, moved unchanged out of <see cref="Match"/>.
/// <para>Weapons and shooting are the game's own client messages from game.json bridge "messages": "player_info"
/// once a bot's player exists (the loadout: a bot spawns with none otherwise), "equip" (the weapon a person in the
/// match holds: the bots copied the host's loadout, so they own it), "shot" while the brain holds fire, paced by the
/// held gun's rate from the profile, and "reload", with the magazine counted here. Movement is GCI's player update
/// (client message 100, <see cref="GciPlayerUpdate"/>) when game.json bridge "moves" is "messages". Jumps along the
/// map's jump links and the level's launch pads (game.json bridge "launch", games/gci/pads) are flown here.</para>
/// <para>Researched 2026-12-10 (RE-Work/gci/MESSAGES.md "Weapons a seat can use" and 133; NOTES.md "Client
/// messages"), not built yet:
/// <list type="bullet">
/// <item>the host equips and fires only weapons a seat owns, and a seat owns what its loadout grid (in its player
/// info, 103) gives at spawn, so other guns need a bot's own grid, not just an equip;</item>
/// <item>the host spreads every shot itself by the weapon's own cone from the shot's seed and perturb byte, so the
/// bridge adds no spread (it sends perturb 0, the steadiest);</item>
/// <item>in the player update, bit 1 after the velocity is "on ground", and bit 2 is crouched [static guess, to
/// confirm live]; the bridge sends 0 for both.</item>
/// </list>
/// So GCI declares only fire, sprint and reload.</para>
/// </summary>
public sealed class GciAdapter : IGameAdapter
{
    private const uint BitFire = 1u << 0, BitReload = 1u << 2;
    /// <summary>The item the brain is told each player holds (the profile's gun with this id paces shots).</summary>
    private const ushort HeldItemId = 1;
    private const int InfoTries = 3, InfoRetryMs = 5000, EquipAfterMs = 500, EquipEveryMs = 2000;
    /// <summary>[guess] The body's radius when it steps on a pad (the map tool's navigation body is 0.25 m).</summary>
    private const float PadRadius = 0.25f;
    /// <summary>[guess] How long a bot may stand in a pad's volume before it launches with no link to fly to (the
    /// game launches at once; the body waits a moment for the brain's heading across the pad to name the link).</summary>
    private const int PadWaitMs = 300;

    /// <summary>GCI's per-bot state.</summary>
    private sealed class State
    {
        /// <summary>The animation state last sent (sent again only when it changes, and after a respawn).</summary>
        public bool AnimSent, AnimMoving, AnimReloading, AnimAir, AnimRising;
        /// <summary>Player info (the loadout) sent this many times; when last; the weapon the world last reported.</summary>
        public int InfoSent;
        public long InfoAt;
        public uint Weapon;
        /// <summary>Shooting: when the next shot may go, reloading until.</summary>
        public long NextShot, ReloadUntil;
        public int Shots, Reloads;
        public long EquipAt;
        public int EquipSent;
        /// <summary>Equips of the loadout's primary in a row that did not take (then a person's weapon is copied instead).</summary>
        public int PrimaryMisses;
        /// <summary>The last equip sent: its weapon index, and the record the bot held then (a change after it names the index's record).</summary>
        public uint? EquipSlot;
        public uint EquipFrom, EquipOn;
        /// <summary>A flight: where it took off, where it flies to (a link's far end), its kind; since when in a pad's volume, how many.</summary>
        public float TakeOff;
        public Vector3? FlyTo;
        public LaunchKind? Flight;
        public long OnPadSince;
        public int Launches, Jumps;
    }

    private IBridgeHost _host = null!;
    private GameSpace _space = null!;
    /// <summary>The level's launch pads the body flies bots from (games/gci/pads, from launchlinks.py).</summary>
    private List<LaunchPad> _pads = [];
    /// <summary>Jump links' ends a bot came down far from this match (bots don't jump them again).</summary>
    private readonly HashSet<Vector3> _badJumps = [];
    private readonly Dictionary<int, SeatMessage> _updateOf = [];

    /// <summary>
    /// The weapon table (games/gci/weapons.json, RE-Work/gci/tools/weapontable.py from Siren.gamedb): weapon names in
    /// arsenal order, and per loadout slot the entries a grid byte picks with their configurations' weapons.
    /// </summary>
    private sealed record WeaponTable(string[] Weapons, int?[][][][] Slots);
    private WeaponTable? _table;
    /// <summary>Where the host's loadout grid is (game.json bridge "loadout"); null: bots copy a person's weapon.</summary>
    private (uint Manager, uint Slots, uint Client, uint Grid)? _gridAt;
    /// <summary>The host's requested loadout grid (the bots send a copy of that loadout): 5 slots x 3 bytes.</summary>
    private byte[]? _grid;
    private long _nextGridPeek;
    /// <summary>The weapon the host gives at a respawn (game.json bridge "loadout" "default_weapon"): never copied.</summary>
    private int _defaultWeapon = -1;
    /// <summary>Weapon records by arsenal index, learned from the world (a record whose cached slot is known).</summary>
    private readonly Dictionary<uint, uint> _recordOf = [];
    private readonly Dictionary<uint, uint> _slotOf = [];
    private const int GridPeekMs = 3000, PrimaryTries = 5;

    public string Name => "gci";

    public IReadOnlyList<string> Actions { get; } = ["fire", "sprint", "reload"];

    public TeamsSpec Teams(IReadOnlyList<PlayerRecord> world) => new() { Ids = [0, 1], Hostile = [[0, 1]] };

    public ushort HeldItem(PlayerRecord player) => HeldItemId;

    public void BuildManifest(Manifest manifest)
    {
    }

    public void Attach(IBridgeHost host)
    {
        _host = host;
        _space = host.Space;
        _pads = _space.Pads(host.Map.Id);
        LoadWeapons();
    }

    private void LoadWeapons()
    {
        string config = Path.Combine(_space.GameDir, "game.json");
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(config));
        if (!doc.RootElement.GetProperty("bridge").TryGetProperty("loadout", out JsonElement lo))
            return;
        static uint Hex(JsonElement e) => e.ValueKind == JsonValueKind.Number ? e.GetUInt32() : Convert.ToUInt32(e.GetString()!, 16);
        string tablePath = Path.Combine(_space.GameDir, lo.GetProperty("table").GetString()!);
        if (!File.Exists(tablePath))
        {
            _host.Log($"no weapon table at {tablePath} (RE-Work/gci/tools/weapontable.py makes it): bots copy a person's weapon");
            return;
        }
        using JsonDocument t = JsonDocument.Parse(File.ReadAllText(tablePath));
        string[] weapons = [.. t.RootElement.GetProperty("weapons").EnumerateArray().Select(w => w.GetString()!)];
        int?[][][][] slots = [.. t.RootElement.GetProperty("slots").EnumerateArray().Select(sl =>
            sl.GetProperty("entries").EnumerateArray().Select(e =>
                e.GetProperty("configs").EnumerateArray().Select(c =>
                    c.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.Number ? (int?)x.GetInt32() : null).ToArray()).ToArray()).ToArray())];
        _table = new WeaponTable(weapons, slots);
        _defaultWeapon = lo.TryGetProperty("default_weapon", out JsonElement dw) ? Array.IndexOf(weapons, dw.GetString()) : -1;
        JsonElement cd = lo.GetProperty("client_data");
        _gridAt = (Hex(cd.GetProperty("pointer")), Hex(cd.GetProperty("slots")), Hex(cd.GetProperty("host_client")), Hex(lo.GetProperty("grid")));
    }

    private string WeaponName(uint slot) => _table is { } t && slot < t.Weapons.Length ? t.Weapons[slot] : $"#{slot}";

    /// <summary>
    /// Reads the host's loadout grid every few seconds, through the game's own pointers (ServerConnectionMgr ->
    /// GameClientData by client id -> requested loadout), each only once read from the one before.
    /// </summary>
    private void PollGrid()
    {
        if (_gridAt is not { } g || _host.NowMs < _nextGridPeek)
            return;
        _nextGridPeek = _host.NowMs + GridPeekMs;
        static uint U32(byte[] d) => d.Length >= 4 ? BinaryPrimitives.ReadUInt32BigEndian(d) : 0;
        _host.Peek(g.Manager, 4, d =>
        {
            uint mgr = U32(d);
            if (!Match.Pointer(mgr))
                return;
            _host.Peek(mgr + g.Slots, 4, d2 =>
            {
                uint slots = U32(d2);
                if (!Match.Pointer(slots))
                    return;
                _host.Peek(slots + 4 * g.Client, 4, d3 =>
                {
                    uint gcd = U32(d3);
                    if (!Match.Pointer(gcd))
                        return;
                    _host.Peek(gcd + g.Grid, 15, grid =>
                    {
                        if (grid.Length < 15 || (_grid is { } old && old.AsSpan().SequenceEqual(grid)))
                            return;
                        _grid = grid;
                        _host.Log($"host loadout grid {Convert.ToHexString(grid)}: primary {(Primary() is { } w ? WeaponName(w) : "unknown")}");
                    });
                });
            });
        });
    }

    /// <summary>
    /// The weapon the loadout's primary slot gives (grid byte 0 of slot 0 picks the entry, byte 1 its configuration;
    /// the Joker side's weapon, else the Batman side's [GCI's table names Joker weapons only]).
    /// </summary>
    private uint? Primary()
    {
        if (_grid is not { } g || _table is not { } t || t.Slots.Length == 0)
            return null;
        int[] pick = [g[0], g[5]];
        if (pick[0] >= t.Slots[0].Length || pick[1] >= t.Slots[0][pick[0]].Length)
            return null;
        int?[] sides = t.Slots[0][pick[0]][pick[1]];
        return (uint?)(sides[0] ?? sides.ElementAtOrDefault(1));
    }

    /// <summary>Learns weapon records by arsenal index from every player whose cached weapon is its current one.</summary>
    private void Learn()
    {
        foreach (PlayerRecord h in _host.World)
            if (h.Weapon != 0 && h.Weapon == h.WeaponCached && !_recordOf.ContainsKey(h.WeaponSlot))
            {
                _recordOf[h.WeaponSlot] = h.Weapon;
                _slotOf[h.Weapon] = h.WeaponSlot;
            }
    }

    /// <summary>The arsenal index of a player's current weapon, if known.</summary>
    private uint? SlotOf(PlayerRecord p) => p.Weapon == 0 ? null
        : p.Weapon == p.WeaponCached ? p.WeaponSlot : _slotOf.TryGetValue(p.Weapon, out uint s) ? s : null;

    public void OnSeatTaken(BridgeBot bot, SeatTake take) => bot.GameState = new State();

    public void OnChoiceReply(BridgeBot bot, ChoiceReply reply)
    {
    }

    public void OnSeatClosed(BridgeBot bot) => _updateOf.Remove(bot.Slot);

    private static State Of(BridgeBot bot) => (State)(bot.GameState ??= new State());

    private Profile.GunSpec? Held => _host.Profile.Guns.Find(g => g.Item.Id == HeldItemId);

    public void OnRecord(BridgeBot bot, PlayerRecord p)
    {
        PollGrid();
        Learn();
        Loadout(bot, p);
        Equip(bot, p);
    }

    public void OnPlaced(BridgeBot bot)
    {
        State s = Of(bot);
        s.AnimSent = false;
        s.ReloadUntil = 0;
        s.FlyTo = null;
        s.OnPadSince = 0;
        s.EquipSlot = null;
    }

    public void OnCorrected(BridgeBot bot, bool onFloor)
    {
        State s = Of(bot);
        s.FlyTo = null;
        s.OnPadSince = 0;
        if (onFloor)
            return;
        // In the air: fall from here as a jump comes down (the flight lands on the first floor below).
        bot.InAir = _space.JumpKind is not null;
        s.Flight = _space.JumpKind;
    }

    /// <summary>
    /// The player info a console sends when its player picks a class (game.json bridge messages "player_info"): the
    /// bot's loadout. Sent once its player exists, and again while it is alive with no weapon (a few times, then
    /// left, logged): the host may not have taken it (e.g. the player wasn't ready).
    /// </summary>
    private void Loadout(BridgeBot bot, PlayerRecord p)
    {
        State s = Of(bot);
        if (p.Weapon != s.Weapon)
        {
            if (_space.ReportsWeapon)
                _host.Log($"{bot.Name} weapon 0x{s.Weapon:x8} -> 0x{p.Weapon:x8}");
            s.Weapon = p.Weapon;
        }
        if (!_space.Messages.TryGetValue("player_info", out MessageTemplate? info))
            return;
        long now = _host.NowMs;
        bool unarmed = _space.ReportsWeapon && p.Weapon == 0 && p.State == _space.AliveState;
        if (s.InfoSent > 0 && !(unarmed && s.InfoSent < InfoTries && now - s.InfoAt > InfoRetryMs))
            return;
        SeatMessage m = new();
        info.Build(m, new Dictionary<string, object> { ["name"] = bot.Name });
        _host.Send(bot, m, reliable: true);
        s.InfoSent++;
        s.InfoAt = now;
        _host.Log($"{bot.Name}: player info (loadout) sent{(s.InfoSent > 1 ? $", try {s.InfoSent}: still no weapon" : "")}");
    }

    /// <summary>
    /// The weapon change a console sends after spawning (game.json bridge messages "equip", message 129): while the bot is
    /// alive and not holding it, after its player info, every couple of seconds. The weapon is the primary of the
    /// loadout the bots copied (the host's grid, read by peek; the host gives a respawned player its default weapon,
    /// Unarmed, live 2026-12-08). The host only equips a weapon the player owns (0x93c3d8), so after
    /// <see cref="PrimaryTries"/> equips that did not take, or with no grid, the bot copies the gun a person holds,
    /// never the default (live 2026-12-10: copying a person who held Unarmed left bots unarmed most of a match).
    /// </summary>
    private void Equip(BridgeBot bot, PlayerRecord p)
    {
        State s = Of(bot);
        if (!_space.Messages.TryGetValue("equip", out MessageTemplate? equip) || s.InfoSent == 0
            || p.State != _space.AliveState)
            return;
        long now = _host.NowMs;
        // The equip just sent took: the record the bot now holds is that weapon's. Only soon after it, on the same
        // player record (a respawn is a new record, and also changes the weapon).
        if (s.EquipSlot is { } sent && now - s.EquipAt < 1000 && p.Id == s.EquipOn && p.Weapon != 0 && p.Weapon != s.EquipFrom
            && !_slotOf.ContainsKey(p.Weapon))
        {
            _slotOf[p.Weapon] = sent;
            _recordOf.TryAdd(sent, p.Weapon);
            s.EquipSlot = null;
        }
        if (now - s.InfoAt < EquipAfterMs || now - s.EquipAt < EquipEveryMs)
            return;
        uint? held = SlotOf(p);
        uint? target = null;
        string why = "";
        if (Primary() is { } primary && s.PrimaryMisses < PrimaryTries)
        {
            if (held == primary)
            {
                s.PrimaryMisses = 0;
                return;
            }
            target = primary;
            why = "the loadout's primary";
            s.PrimaryMisses++;
        }
        else
        {
            PlayerRecord? person = _host.World.Cast<PlayerRecord?>().FirstOrDefault(h => h is { IsSeat: false } x && x.Weapon != 0
                && x.Weapon == x.WeaponCached && x.WeaponSlot != _defaultWeapon);
            if (person is not { } h || p.Weapon == h.Weapon)
                return;
            target = h.WeaponSlot;
            why = $"as player 0x{h.Id:x8} holds";
        }
        s.EquipAt = now;
        s.EquipSlot = target;
        s.EquipFrom = p.Weapon;
        s.EquipOn = p.Id;
        SeatMessage m = new();
        equip.Build(m, new Dictionary<string, object> { ["weapon_slot"] = target.Value });
        _host.Send(bot, m, reliable: true);
        if (s.EquipSent++ % 10 == 0)
            _host.Log($"{bot.Name}: equip weapon slot {target} {WeaponName(target.Value)} ({why}), try {s.EquipSent}");
    }

    public bool EncodeMovement(BridgeBot bot, Vector3 game, Quaternion q)
    {
        if (!_space.MoveByMessages)
            return false;
        // The player update a real console would send: the host's own code applies it.
        State s = Of(bot);
        if (!_updateOf.TryGetValue(bot.Slot, out SeatMessage? message))
            _updateOf[bot.Slot] = message = new SeatMessage();
        Vector3 velocity = _space.ToGame(bot.Velocity, bot.InAir ? bot.VZ : 0);
        bool moving = bot.Velocity.LengthSquared() > 0.09f, reloading = s.ReloadUntil != 0;
        bool rising = bot.InAir && bot.VZ > 0;
        GciPlayerUpdate.Build(message, _space, game, velocity, q, moving, reloading, bot.InAir, rising,
            !s.AnimSent || s.AnimMoving != moving || s.AnimReloading != reloading || s.AnimAir != bot.InAir
            || s.AnimRising != rising);
        s.AnimRising = rising;
        s.AnimSent = true;
        s.AnimMoving = moving;
        s.AnimReloading = reloading;
        s.AnimAir = bot.InAir;
        _host.Send(bot, message);
        return true;
    }

    /// <summary>
    /// Shots while the brain holds fire (game.json bridge messages "shot"): from the bot's view position along its
    /// aim, at the held gun's rate. Nothing is sent without a weapon (the host would fire nothing).
    /// Reloads: when the magazine is empty, or the brain asks with rounds missing. The bot sends the reload a console
    /// sends (game.json "reload", message 152: the host refills the weapon's clip) and plays the reload animation
    /// (game.json anims, sent with the player update) for its length; no shots meanwhile, then the magazine is full.
    /// The magazine size is the profile's (the database's ShotsPerClip).
    /// </summary>
    public void EncodeActions(BridgeBot bot, PlayerRecord p, Vector3 game)
    {
        if (!_space.Messages.TryGetValue("shot", out MessageTemplate? shot) || Held is not { } gun)
            return;
        State s = Of(bot);
        long now = _host.NowMs;
        // Armed: holding a weapon, and not the default one a respawn gives (Unarmed: nothing to shoot or reload).
        bool armed = !_space.ReportsWeapon || (s.Weapon != 0 && (_defaultWeapon < 0 || SlotOf(p) != (uint)_defaultWeapon));
        if (bot.InMag < 0)
            bot.InMag = gun.Item.Mag;
        if (s.ReloadUntil != 0)
        {
            if (now < s.ReloadUntil)
                return;
            bot.InMag = gun.Item.Mag;
            s.ReloadUntil = 0;
        }
        if (armed && (bot.InMag == 0 || ((bot.Held & BitReload) != 0 && bot.InMag < gun.Item.Mag)))
        {
            Reload(bot, p, gun, now);
            return;
        }
        if ((bot.Held & BitFire) == 0 || bot.InMag == 0 || now < s.NextShot || !armed)
            return;
        s.NextShot = now + (long)(1000 / Math.Max(gun.Item.RoundsPerS, 0.5f));
        bot.InMag--;
        float flat = MathF.Cos(bot.Pitch);
        Vector3 aimBrain = new(MathF.Cos(bot.Yaw) * flat, MathF.Sin(bot.Yaw) * flat, MathF.Sin(bot.Pitch));
        Vector3 aim = _space.DirectionToGame(aimBrain);
        Vector3 eye = game + new Vector3(0, _space.EyeHeight, 0);
        Vector3 eyeBrain = new(bot.Position, bot.Height + _space.EyeHeight / _space.UnitsPerMetre);
        _host.Shot(bot, p, eyeBrain, aimBrain);
        SeatMessage m = new();
        shot.Build(m, new Dictionary<string, object> { ["seed"] = (uint)_host.Random.Next(256), ["eye"] = eye, ["aim"] = aim });
        _host.Send(bot, m);
        if (++s.Shots % 50 == 1)
            _host.Log($"{bot.Name}: shot {s.Shots}");
    }

    /// <summary>
    /// Starts a reload: the time is the reload animation's length (game.json anims), else the profile's guess. The
    /// reload message names the current weapon by its arsenal slot, known when the world's cached weapon is the
    /// current one; otherwise only the animation and the wait happen (the host's clip count is not checked when
    /// firing: 0x932a24 checks the ammo total).
    /// </summary>
    private void Reload(BridgeBot bot, PlayerRecord p, Profile.GunSpec gun, long now)
    {
        State s = Of(bot);
        int ms = _space.ReloadMs > 0 ? _space.ReloadMs : (int)(gun.Item.ReloadS * 1000);
        s.ReloadUntil = now + Math.Max(ms, 1);
        bool sent = false;
        uint? slot = SlotOf(p);
        if (_space.Messages.TryGetValue("reload", out MessageTemplate? reload) && slot is { } ws)
        {
            SeatMessage m = new();
            reload.Build(m, new Dictionary<string, object> { ["weapon_slot"] = ws });
            _host.Send(bot, m, reliable: true);
            sent = true;
        }
        if (++s.Reloads % 10 == 1)
            _host.Log($"{bot.Name}: reload {s.Reloads} ({bot.InMag} left, {ms} ms{(sent ? $", slot {slot} {WeaponName(slot!.Value)}" : ", no message: slot not known")})");
    }

    public bool Traverse(BridgeBot bot, Vector2 wanted, Vector2 target)
    {
        if (bot.InAir)
        {
            Fly(bot, wanted);
            return true;
        }
        return _host.Map.Nav is { } nav && bot.Polygon != 0 && Jump(bot, nav, target);
    }

    public void AfterWalk(BridgeBot bot)
    {
        if (_host.Map.Nav is { } nav)
            Launch(bot, nav);
    }

    /// <summary>
    /// A jump (game.json bridge launch kind "jump"): a bot stopped at a floor's edge, heading along one of the map's
    /// jump links (the map tool's <see cref="NavMap.JumpArea"/>: up onto a ledge, across a gap, over a railing), takes
    /// off as a player jumps and flies the arc to the link's end (<see cref="Fly"/>), as the map tool checked it. The
    /// stop rule is the motor's for drops (a body sliding along an edge lined with links must not take them).
    /// </summary>
    private bool Jump(BridgeBot bot, NavMap nav, Vector2 target)
    {
        if (_space.JumpKind is not { } jump || bot.FallSpeed > 0 || bot.Velocity.LengthSquared() < 0.25f)
            return false;
        Vector3 feet = new(bot.Position, bot.Height);
        long polygon = bot.Polygon;
        Vector3 moved = nav.Move(feet, new Vector3(target, bot.Height), ref polygon);
        bool stopped = Vector2.Distance(new Vector2(moved.X, moved.Y), bot.Position) < 0.5f * Vector2.Distance(target, bot.Position);
        if (!stopped || !nav.LinkAt(moved, bot.Velocity, out _, out Vector3 land, out byte area) || area != NavMap.JumpArea
            || _pads.Exists(p => p.Holds(feet, PadRadius)) || _badJumps.Contains(land))
            return false;
        State s = Of(bot);
        bot.InAir = true;
        s.Flight = jump;
        bot.VZ = jump.SpeedUp;
        s.TakeOff = bot.Height;
        bot.Velocity *= jump.KeepAcross;
        s.FlyTo = land;
        bot.Polygon = 0;
        if (++s.Jumps % 10 == 1)
            _host.Log($"{bot.Name}: jumped from ({feet.X:F1}, {feet.Y:F1}, {feet.Z:F1}) to ({land.X:F1}, {land.Y:F1}, {land.Z:F1}), "
                + $"{land.Z - feet.Z:+0.0;-0.0} m, jump {s.Jumps}");
        return true;
    }

    /// <summary>
    /// A launch pad (game.json bridge "launch", the level's pads): a bot whose feet are in a pad's volume is thrown
    /// up as the game throws a player (a console flies its own player, so the host never moves a seat). It flies to
    /// the far end of the pad's link its heading names (the map's one-way links from launchlinks.py: the brain steers
    /// across the pad toward the end it wants), else, after a moment, up and down with the brain's stick.
    /// </summary>
    private void Launch(BridgeBot bot, NavMap nav)
    {
        if (_pads.Count == 0 || bot.FallSpeed > 0)
            return;
        State s = Of(bot);
        Vector3 feet = new(bot.Position, bot.Height);
        LaunchPad? pad = _pads.Find(p => p.Holds(feet, PadRadius));
        if (pad is null)
        {
            s.OnPadSince = 0;
            return;
        }
        long now = _host.NowMs;
        if (s.OnPadSince == 0)
            s.OnPadSince = now;
        Vector3? to = nav.DropAt(new Vector3(pad.Centre, pad.Floor), bot.Velocity, out Vector3 end) && end.Z > pad.Floor + 0.5f ? end : null;
        // Only to a floor the mesh has (a link's end the build could not join to a floor leads nowhere).
        if (to is { } t0 && !nav.Floor(t0, out _, out Vector3 onMesh, across: 0.3f, below: 0.5f, above: 0.5f))
        {
            _host.Log($"{bot.Name}: {pad.Name}'s link to ({t0.X:F1}, {t0.Y:F1}, {t0.Z:F1}) ends off the mesh; flying without it");
            to = null;
        }
        if (to is null && now - s.OnPadSince < PadWaitMs)
            return;
        bot.InAir = true;
        s.Flight = pad.Kind;
        bot.VZ = pad.Kind.SpeedUp;
        s.TakeOff = bot.Height;
        bot.Velocity *= pad.Kind.KeepAcross;
        s.FlyTo = to;
        bot.Polygon = 0;
        s.OnPadSince = 0;
        if (++s.Launches % 5 == 1)
            _host.Log($"{bot.Name}: launched from {pad.Name}" + (to is { } t ? $" to ({t.X:F1}, {t.Y:F1}, {t.Z:F1}), {t.Z - pad.Floor:F1} m up" : " with no link") + $", launch {s.Launches}");
    }

    /// <summary>A step of a launch pad's flight: up and down under the kind's gravity; across, steered at the kind's air
    /// acceleration toward the speed that reaches the link's end as the arc comes down through its height (as
    /// launchlinks.py flies it), or toward the brain's stick. Lands on the first navigation floor the feet come
    /// down onto.
    /// </summary>
    private void Fly(BridgeBot bot, Vector2 stick)
    {
        State s = Of(bot);
        LaunchKind k = s.Flight!;
        Vector2 wanted = stick;
        if (s.FlyTo is { } jumpTo && k == _space.JumpKind)
        {
            // A jump: across at full steering toward the end, braking to arrive (the map tool's JumpSpec.Across:
            // full acceleration from a standstill), so the arc passes where the tool checked it.
            Vector2 left = new Vector2(jumpTo.X, jumpTo.Y) - bot.Position;
            float distance = left.Length();
            wanted = distance > 1e-3f ? left / distance * MathF.Min(k.AirMax, MathF.Sqrt(2 * k.AirAccel * distance)) : Vector2.Zero;
        }
        else if (s.FlyTo is { } to)
        {
            float disc = bot.VZ * bot.VZ + 2 * k.Gravity * (bot.Height - to.Z);
            float left = disc >= 0 ? (bot.VZ + MathF.Sqrt(disc)) / k.Gravity : bot.VZ / k.Gravity;
            wanted = (new Vector2(to.X, to.Y) - bot.Position) / MathF.Max(left, Match.Dt);
        }
        if (wanted.Length() > k.AirMax)
            wanted *= k.AirMax / wanted.Length();
        Vector2 change = wanted - bot.Velocity;
        if (change.Length() > k.AirAccel * Match.Dt)
            change *= k.AirAccel * Match.Dt / change.Length();
        bot.Velocity += change;
        bot.Position += bot.Velocity * Match.Dt;
        float was = bot.Height;
        bot.Height += bot.VZ * Match.Dt;
        bot.VZ -= k.Gravity * Match.Dt;
        if (bot.VZ >= 0 || _host.Map.Nav is not { } nav)
            return;
        // Coming down: the first floor between the last height and this one.
        Vector3 at = new(bot.Position, was);
        bool fell = bot.Height < s.TakeOff - 40f;
        if (nav.Floor(at, out long polygon, out Vector3 floor, across: fell ? 3f : 0.3f, below: was - bot.Height + (fell ? 60f : 0.1f), above: 0.05f)
            && (fell || floor.Z >= bot.Height - 0.05f))
        {
            // A jump that came down far from its end (another floor on the way): not tried again this match.
            if (s.Flight == _space.JumpKind && s.FlyTo is { } missed && Vector3.Distance(floor, missed) > 2f && _badJumps.Add(missed))
                _host.Log($"{bot.Name}: the jump to ({missed.X:F1}, {missed.Y:F1}, {missed.Z:F1}) came down {Vector3.Distance(floor, missed):F1} m off; left out from now on");
            if (s.Flight == _space.JumpKind ? s.Jumps % 10 == 1 : s.Launches % 5 == 1)
                _host.Log($"{bot.Name}: landed at ({floor.X:F1}, {floor.Y:F1}, {floor.Z:F1})" + (s.FlyTo is { } aim
                    ? $", {Vector3.Distance(floor, aim):F1} m from where it flew to" : "") + (fell ? ", after falling 40 m (no floor on the way)" : ""));
            bot.Height = floor.Z;
            bot.Position = new Vector2(floor.X, floor.Y);
            bot.Polygon = polygon;
            bot.InAir = false;
            bot.VZ = 0;
            bot.FallSpeed = 0;
            s.FlyTo = null;
        }
    }
}

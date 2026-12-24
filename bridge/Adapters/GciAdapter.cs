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
/// <para>Since 2026-12-15 (WO-2026-12-14 GCI, owner-approved parts; RE-Work/gci/MESSAGES.md "Weapons a seat can
/// use" and 133; NOTES.md "Client messages"):
/// <list type="bullet">
/// <item>each bot carries its own primary: the brain builds its loadouts from the catalog this adapter declares
/// (Manifest.Progression: the primaries of games/gci/weapons.json that the profile has a gun for), and the bot sends
/// a second player info ("player_info_own") whose grid is its own, written into its seat by relay op 9 "set" (the
/// host equips and fires only weapons a seat owns, and a seat owns what its grid gives at spawn); at each death the
/// brain may pick another of its loadouts (CHOICE "loadout"), applied at the next spawn;</item>
/// <item>shots are paced by the profile gun of the weapon the bot holds, and carry a perturb byte from the bot's
/// state (game.json bridge "bloom"): the host spreads each shot itself by the weapon's own cone, so the bridge adds
/// no spread of its own;</item>
/// <item>the player update's bit A (on ground) is set while the bot is not in a flight; bit B (crouched) and the
/// "crouch" verb only with game.json bridge "crouch" "enabled", once movebits.py has confirmed bit B live.</item>
/// </list></para>
/// </summary>
public sealed class GciAdapter : IGameAdapter
{
    private const uint BitFire = 1u << 0, BitReload = 1u << 2;
    /// <summary>The catalog category of a bot's primary (Manifest.Progression).</summary>
    public const string PrimaryCategory = "primary";
    /// <summary>The item the brain is told each player holds (the profile's gun with this id paces shots).</summary>
    private const ushort HeldItemId = 1;
    private const int InfoTries = 3, InfoRetryMs = 5000, UnarmedMs = 3000, EquipAfterMs = 500, EquipEveryMs = 2000;
    /// <summary>[guess] The body's radius when it steps on a pad (the map tool's navigation body is 0.25 m).</summary>
    private const float PadRadius = 0.25f;
    /// <summary>[guess] How long a bot stands in a pad's volume with no link its way before that is logged (the brain's
    /// heading across the pad may name a link a moment later; a bot never launches without one since 2026-12-15).</summary>
    private const int PadWaitMs = 300;
    /// <summary>[guess] A fall this far below the take-off with no floor met is lost (GCI's drops are a few floors).</summary>
    private const float LostFallM = 15f;

    /// <summary>GCI's per-bot state.</summary>
    private sealed class State
    {
        /// <summary>Picks its animations and when to send them.</summary>
        public GciAnimator? Animator;
        /// <summary>Player info (the loadout) sent this many times; when last; the weapon the world last reported.</summary>
        public int InfoSent;
        public long InfoAt;
        public uint Weapon;
        /// <summary>Shooting: when the next shot may go, reloading until.</summary>
        public double NextShot;
        public long ReloadUntil;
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
        /// <summary>The flight is a jump of its own (<see cref="Hop"/>), not a link's; the jump button is down; how many.</summary>
        public bool Hop, JumpHeld;
        public int Hops;
        /// <summary>The movement gadget it spawned with (the loadout last sent before the spawn), or null.</summary>
        public Gadget? Gadget;
        /// <summary>Own loadout: the brain's loadouts arrived; which one the bot means to spawn with; the grid last sent (player_info_own).</summary>
        public bool StateSent, Planned;
        public int LoadoutIndex = -1;
        public byte[]? GridSent;
        public int OwnSent;
        /// <summary>Alive on the last record (a death offers the brain its loadouts again).</summary>
        public bool WasAlive;
        /// <summary>Equips of the host's primary that did not take, after the bot's own primary did not either.</summary>
        public int HostPrimaryMisses;
        /// <summary>Equips of the secondary (primary dry) that did not take.</summary>
        public int SecondaryMisses;
        /// <summary>The profile gun the magazine was counted for (a weapon change refills it).</summary>
        public int MagGun;
        /// <summary>Bloom: the firing streak (0..shots_max), the weapon's own bloom (0..1, body.json), when last brought up to date.</summary>
        public float Streak, Bloom;
        public long StreakAt;
        /// <summary>Since when it has been alive with no weapon, ms (0: it holds one); its own loadout sent again for that, this life.</summary>
        public long UnarmedSince;
        public uint LifeId;
        public int OwnRetries;
        /// <summary>Ammo this life: rounds left by weapon arsenal index; out of ammo logged.</summary>
        public readonly Dictionary<uint, int> AmmoLeft = [];
        public bool DryLogged;
        /// <summary>Care stations: when the next refill update is due, the station it stands at (-1 none: logged once a visit).</summary>
        public long NextRefillAt;
        public int AtStation = -1;
        public bool RefillLogged;
    }

    /// <summary>One primary of the catalog: its grid bytes (entry and configuration in the PrimaryEquipment list),
    /// the weapon's arsenal index, and the profile gun that paces it.</summary>
    public sealed record CatalogPrimary(string Id, int Entry, int Config, uint Weapon, Profile.GunSpec Gun, CatalogItemSpec Item);

    /// <summary>The shot's perturb from a bot's state (game.json bridge "bloom"; all numbers [guess] until measured).</summary>
    public sealed record BloomSpec(float Still = 0f, float Moving = 0.1f, float Sprinting = 0.2f, float Airborne = 0.35f, float Crouched = -0.05f,
        float PerShot = 0.04f, float ShotsMax = 0.2f, float RecoverPerS = 0.2f)
    {
        /// <summary>Perturb 0..1: the stance's term plus the firing streak.</summary>
        public float Perturb(bool moving, bool sprinting, bool airborne, bool crouched, float streak)
        {
            float stance = airborne ? Airborne : sprinting ? Sprinting : moving ? Moving : Still;
            if (crouched && !airborne)
                stance += Crouched;
            return Math.Clamp(stance + streak, 0f, 1f);
        }

        /// <summary>The perturb byte the shot carries (byte / 255 in the host).</summary>
        public static uint Byte(float perturb) => (uint)MathF.Round(Math.Clamp(perturb, 0f, 1f) * 255f);
    }

    /// <summary>
    /// What the game keeps of each bot's soldier between matches (Rule 10: the body owns it): its saved loadouts, by
    /// bot name, for as long as this bridge runs [not written to disk yet]. Each LOADOUT_STATE tells the brain these,
    /// so a bot keeps a build that works.
    /// </summary>
    private static readonly Dictionary<string, List<CustomLoadoutSpec>> Saved = [];

    private IBridgeHost _host = null!;
    private GameSpace _space = null!;
    /// <summary>The level's launch pads the body flies bots from (games/gci/pads, from launchlinks.py).</summary>
    private List<LaunchPad> _pads = [];
    /// <summary>Jump links' ends a bot came down far from this match (bots don't jump them again).</summary>
    private readonly HashSet<Vector3> _badJumps = [];
    /// <summary>Pads a bot stepped on with no landing on the mesh its way (logged once a pad).</summary>
    private readonly HashSet<string> _padsWithoutLanding = [];
    private readonly Dictionary<int, SeatMessage> _updateOf = [];

    /// <summary>
    /// The weapon table (games/gci/weapons.json, RE-Work/gci/tools/weapontable.py from Siren.gamedb): weapon names in
    /// arsenal order, and per loadout slot the entries a grid byte picks with their configurations' weapons.
    /// </summary>
    private sealed record WeaponTable(string[] Weapons, int?[][][][] Slots);
    private WeaponTable? _table;
    /// <summary>Per weapon arsenal index: [rounds a player spawns with, most it carries] (weapons.json "ammo"; null: not counted).</summary>
    private int[]?[] _ammo = [];
    /// <summary>Per weapon arsenal index: rounds a care station gives it each update (weapons.json "refill"; null: none).</summary>
    private int?[] _refill = [];
    /// <summary>A care station's reach (game units) and update period (weapons.json "care_station").</summary>
    private float _careRadius = 300f;
    private long _careUpdateMs = 400;
    /// <summary>This map's care stations (games/gci/supply.json, RE-Work/gci/tools/supplypoints.py): name, game position.</summary>
    private List<(string Name, Vector3 At)> _supply = [];
    /// <summary>The manifest item of a care station (effect "resupply"), and the entity ids its points get.</summary>
    public const ushort SupplyItem = 60;
    public const uint SupplyEntityBase = 0x61000000;
    /// <summary>
    /// [guess] How far from a station's middle the brain is told its refill reaches, metres: under the station's
    /// radius (3 m) so a bot that stops at the edge is still inside, measured from the bot's object (about 0.7 m
    /// above its feet).
    /// </summary>
    private const float SupplyAreaM = 2.2f;
    /// <summary>The PrimaryEquipment entries' pack names (weapons.json), by grid byte.</summary>
    private string[]? _entryNames;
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

    /// <summary>The catalog of primaries by item id (empty without a weapon table or matching profile guns).</summary>
    private readonly Dictionary<string, CatalogPrimary> _catalog = new(StringComparer.Ordinal);
    /// <summary>Weapon arsenal index -> the profile gun that paces it (by its PrimaryEquipment pack's name).</summary>
    private readonly Dictionary<uint, Profile.GunSpec> _gunOfWeapon = [];
    private int _customSlots = 3;
    private BloomSpec _bloom = new();
    /// <summary>Whether the brain may jump (game.json bridge "hop"); the grid bytes of the gadget slot and the gadgets bots wear ("gadgets").</summary>
    private bool _hopOn;
    private (int[] At, Gadget[] Kinds)? _gadgets;
    /// <summary>Crouching (game.json bridge "crouch" "enabled"): off until bit B is confirmed live.</summary>
    private bool _crouchOn;
    /// <summary>Aiming down the sights (game.json bridge "aim" "enabled"): the "aim" verb and the shot's aiming bit.</summary>
    private bool _aimOn;
    /// <summary>The weapons' own bloom (body.json) rather than bridge "bloom"'s guesses (bridge "bloom" "weapon_data").</summary>
    private bool _bloomFromWeapon;
    private GciBodyTable _body = null!;

    /// <summary>The catalog of primaries the manifest declares (for tests and logs).</summary>
    public IReadOnlyDictionary<string, CatalogPrimary> Catalog => _catalog;

    public string Name => "gci";

    public IReadOnlyList<string> Actions => [.. (string[])["fire", "sprint", "reload"], .. _aimOn ? (string[])["aim"] : [], .. _crouchOn ? (string[])["crouch"] : [], .. _hopOn ? (string[])["jump"] : []];

    /// <summary>The bit of the "jump" action (the last of <see cref="Actions"/>), or 0.</summary>
    private uint BitJump => _hopOn ? 1u << (3 + (_aimOn ? 1 : 0) + (_crouchOn ? 1 : 0)) : 0;

    public TeamsSpec Teams(IReadOnlyList<PlayerRecord> world) => new() { Ids = [0, 1], Hostile = [[0, 1]] };

    /// <summary>The profile gun of the weapon the player holds (by its pack), else the default one.</summary>
    public ushort HeldItem(PlayerRecord player) => SlotOf(player) is { } w && _gunOfWeapon.TryGetValue(w, out Profile.GunSpec? g) ? (ushort)g.Item.Id : HeldItemId;

    /// <summary>
    /// GCI's custom loadouts for the brain (spec 5.4): one category, the primary, and every primary configuration the
    /// profile has a gun for, tagged by its gun's class and its modification. No budget, levels or prices: GCI's own
    /// unlocks are not read [guess: every bot owns everything].
    /// </summary>
    public void BuildManifest(Manifest manifest)
    {
        if (_supply.Count > 0)
        {
            manifest.KitCatalog.Add(new KitEntrySpec
            {
                Id = SupplyItem, SlotKind = SlotKinds.Gear, Delivery = new DeliverySpec { Kind = DeliveryKinds.GroundAoe, AreaM = SupplyAreaM },
                Resource = new ResourceCostSpec { Kind = CostKinds.Cooldown }, Effects = [new EffectSpec { Kind = EffectKinds.Resupply }],
            });
            _host.Log($"care stations: {_supply.Count} on this map ({string.Join(", ", _supply.Select(p => p.Name))}), told to the brain as resupply points");
        }
        if (_catalog.Count == 0)
            return;
        manifest.Progression = new ProgressionSpec
        {
            SlotCount = _customSlots,
            AllowMidMatchEdit = false,
            Categories = [new LoadoutCategorySpec { Id = PrimaryCategory, Role = LoadoutRoles.Primary, Min = 1, Max = 1 }],
            Catalog = [.. _catalog.Values.Select(c => c.Item)],
        };
        _host.Log($"loadout catalog: {_catalog.Count} primaries in {_catalog.Values.Select(c => c.Entry).Distinct().Count()} packs, {_customSlots} custom loadouts a bot");
    }

    public void Attach(IBridgeHost host)
    {
        _host = host;
        _space = host.Space;
        _pads = _space.Pads(host.Map.Id);
        _body = new GciBodyTable(Path.Combine(_space.GameDir, "body.json"));
        LoadWeapons();
        BuildCatalog();
        LoadSupply(host.Map.Id);
    }

    /// <summary>This map's care stations (games/gci/supply.json); none when the file or the map is missing.</summary>
    private void LoadSupply(string mapId)
    {
        _supply = [];
        string path = Path.Combine(_space.GameDir, "supply.json");
        if (!File.Exists(path))
            return;
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.GetProperty("maps").TryGetProperty(mapId, out JsonElement points))
            return;
        foreach (JsonElement p in points.EnumerateArray())
        {
            JsonElement at = p.GetProperty("pos");
            _supply.Add((p.GetProperty("name").GetString()!.Replace(".Refill", ""), new Vector3(at[0].GetSingle(), at[1].GetSingle(), at[2].GetSingle())));
        }
    }

    /// <summary>The map's care stations, as pickups anyone may use, of the resupply item.</summary>
    public void FillEntities(ObserveFrame frame)
    {
        for (int i = 0; i < _supply.Count; i++)
        {
            if (frame.EntityCount == frame.Entities.Length)
                Array.Resize(ref frame.Entities, Math.Max(16, frame.EntityCount * 2));
            Vector3 at = _space.ToBrain(_supply[i].At);
            frame.Entities[frame.EntityCount++] = new EntityRecord
            {
                Id = SupplyEntityBase + (uint)i, Kind = EntityKind.Pickup, Team = 255, Flags = EntityFlags.Alive,
                X = at.X, Y = at.Y, Z = at.Z, HeldItem = SupplyItem, Health = 255, Seat = 255,
            };
        }
    }

    private void LoadWeapons()
    {
        string config = Path.Combine(_space.GameDir, "game.json");
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(config));
        JsonElement bridge = doc.RootElement.GetProperty("bridge");
        _hopOn = _space.JumpKind is not null && bridge.TryGetProperty("hop", out JsonElement hop) && hop.GetProperty("enabled").GetBoolean();
        if (bridge.TryGetProperty("gadgets", out JsonElement gad) && gad.GetProperty("enabled").GetBoolean())
            _gadgets = ([.. gad.GetProperty("grid_bytes").EnumerateArray().Select(b => b.GetInt32())],
                [.. gad.GetProperty("kinds").EnumerateArray().Select(k => new Gadget(k.GetProperty("name").GetString()!, k.GetProperty("entry").GetInt32(),
                    k.GetProperty("run").GetSingle(), k.GetProperty("sprint").GetSingle(), k.GetProperty("jump_up").GetSingle(), k.GetProperty("share").GetSingle()))]);
        if (bridge.TryGetProperty("crouch", out JsonElement cr) && cr.TryGetProperty("enabled", out JsonElement on))
            _crouchOn = on.GetBoolean();
        if (bridge.TryGetProperty("aim", out JsonElement aim) && aim.TryGetProperty("enabled", out JsonElement aimOn))
            _aimOn = aimOn.GetBoolean();
        if (bridge.TryGetProperty("bloom", out JsonElement bl))
        {
            _bloomFromWeapon = bl.TryGetProperty("weapon_data", out JsonElement wd) && wd.GetBoolean();
            float F(string name, float d) => bl.TryGetProperty(name, out JsonElement v) ? v.GetSingle() : d;
            BloomSpec d = new();
            _bloom = new BloomSpec(F("still", d.Still), F("moving", d.Moving), F("sprinting", d.Sprinting), F("airborne", d.Airborne),
                F("crouched", d.Crouched), F("per_shot", d.PerShot), F("shots_max", d.ShotsMax), F("recover_per_s", d.RecoverPerS));
        }
        if (!bridge.TryGetProperty("loadout", out JsonElement lo))
            return;
        if (lo.TryGetProperty("custom_slots", out JsonElement cs))
            _customSlots = Math.Max(1, cs.GetInt32());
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
        if (t.RootElement.TryGetProperty("ammo", out JsonElement am))
            _ammo = [.. am.EnumerateArray().Select(a => a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Select(x => x.GetInt32()).ToArray() : null)];
        if (t.RootElement.TryGetProperty("refill", out JsonElement rf))
            _refill = [.. rf.EnumerateArray().Select(a => a.ValueKind == JsonValueKind.Number ? (int?)a.GetInt32() : null)];
        if (t.RootElement.TryGetProperty("care_station", out JsonElement care))
        {
            _careRadius = care.GetProperty("radius_cm").GetSingle();
            _careUpdateMs = Math.Max(100, care.GetProperty("update_ms").GetInt64());
        }
        _entryNames = [.. t.RootElement.GetProperty("slots")[0].GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("name").GetString()!)];
        _defaultWeapon = lo.TryGetProperty("default_weapon", out JsonElement dw) ? Array.IndexOf(weapons, dw.GetString()) : -1;
        JsonElement cd = lo.GetProperty("client_data");
        _gridAt = (Hex(cd.GetProperty("pointer")), Hex(cd.GetProperty("slots")), Hex(cd.GetProperty("host_client")), Hex(lo.GetProperty("grid")));
    }

    /// <summary>Tags of a primary for the brain: its gun's class, and what its configuration adds (by the weapon's
    /// name after the pack's: Silencer, Reflex, Scope, Extended, Stabilizer).</summary>
    private static List<string> TagsOf(Profile.GunSpec gun, string pack, string weapon)
    {
        List<string> tags = [];
        string? cls = gun.Item.Class switch
        {
            "rifle" => "assault", "smg" => "smg", "shotgun" => "shotgun", "sniper" => "sniper", "lmg" => "lmg", "pistol" => "sidearm",
            _ => null,
        };
        if (cls is not null)
            tags.Add(cls);
        string mod = weapon.StartsWith(pack, StringComparison.Ordinal) ? weapon[pack.Length..] : "";
        string? modTag = mod switch
        {
            "Silencer" => "suppressor", "Reflex" => "optic_short", "Scope" => "optic_long", "Extended" => "ext_mag", "Stabilizer" => "perk_stability",
            _ => null,
        };
        if (modTag is not null)
            tags.Add(modTag);
        if (mod.Length == 0)
            tags.Add("default_starter");
        return tags;
    }

    /// <summary>
    /// The catalog: each configuration of each PrimaryEquipment pack (weapons.json) whose pack the profile has a gun
    /// for (by the gun's label). Item id "primary:entry:configuration", the grid bytes it stands for.
    /// </summary>
    private void BuildCatalog()
    {
        _catalog.Clear();
        _gunOfWeapon.Clear();
        if (_table is not { } t || t.Slots.Length == 0 || _entryNames is not { } names)
            return;
        for (int e = 0; e < t.Slots[0].Length && e < names.Length; e++)
        {
            Profile.GunSpec? gun = _host.Profile.Guns.Find(g => g.Label == names[e]);
            if (gun is null)
                continue;
            for (int c = 0; c < t.Slots[0][e].Length; c++)
            {
                if (t.Slots[0][e][c] is not [{ } joker, ..] || joker < 0 || joker >= t.Weapons.Length)
                    continue;
                string weapon = t.Weapons[joker];
                _gunOfWeapon[(uint)joker] = gun;
                string id = $"{PrimaryCategory}:{e}:{c}";
                bool modded = weapon != names[e];
                _catalog[id] = new CatalogPrimary(id, e, c, (uint)joker, gun, new CatalogItemSpec
                {
                    Id = id,
                    Categories = [PrimaryCategory],
                    ManifestItemId = gun.Item.Id,
                    PowerTier = modded ? 0.25f : 0f,
                    Tags = TagsOf(gun, names[e], weapon),
                    Label = weapon,
                });
            }
        }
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
    private uint? Primary() => PrimaryOf(_grid);

    /// <summary>The primary weapon a grid gives (see <see cref="Primary"/>).</summary>
    private uint? PrimaryOf(byte[]? grid)
    {
        if (grid is not { } g || _table is not { } t || t.Slots.Length == 0)
            return null;
        int[] pick = [g[0], g[5]];
        if (pick[0] >= t.Slots[0].Length || pick[1] >= t.Slots[0][pick[0]].Length)
            return null;
        int?[] sides = t.Slots[0][pick[0]][pick[1]];
        return (uint?)(sides[0] ?? sides.ElementAtOrDefault(1));
    }

    /// <summary>The secondary weapon a grid gives (slot 1: entry byte 1, configuration byte 6; the Joker side).</summary>
    private uint? SecondaryOf(byte[]? grid)
    {
        if (grid is not { } g || _table is not { } t || t.Slots.Length < 2)
            return null;
        if (g[1] >= t.Slots[1].Length || g[6] >= t.Slots[1][g[1]].Length)
            return null;
        int?[] sides = t.Slots[1][g[1]][g[6]];
        return (uint?)(sides[0] ?? sides.ElementAtOrDefault(1));
    }

    /// <summary>Rounds this life left for a weapon as counted (null: not fired yet this life, or not counted).</summary>
    private static int? CountedLeft(State s, uint weapon) =>
        s.AmmoLeft.TryGetValue(weapon, out int left) ? left : null;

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

    /// <summary>A bot sits down: it tells the brain the soldier the game keeps (its saved loadouts; it owns the whole
    /// catalog), and the brain answers with the loadouts it builds (<see cref="OnLoadoutUpdate"/>).</summary>
    public void OnSeatTaken(BridgeBot bot, SeatTake take)
    {
        State s = new();
        bot.GameState = s;
        if (_catalog.Count == 0)
            return;
        List<CustomLoadoutSpec> saved;
        lock (Saved)
            saved = Saved.TryGetValue(bot.Name, out List<CustomLoadoutSpec>? l) ? l : [];
        _host.SendLoadoutState(new LoadoutStateMessage
        {
            Slot = bot.Slot,
            Level = 1,
            OwnedIds = [.. _catalog.Keys],
            CurrentLoadouts = saved,
        });
        s.StateSent = true;
    }

    /// <summary>
    /// The brain's loadouts for a bot: each kept if its primary is in the catalog (the body judges what is legal, and
    /// skips the rest), saved for the bot, and the preferred one is what the bot spawns with (sent as its own player
    /// info once its first one has gone, <see cref="Loadout"/>).
    /// </summary>
    public void OnLoadoutUpdate(BridgeBot bot, LoadoutUpdateMessage update)
    {
        State s = Of(bot);
        List<CustomLoadoutSpec> kept = [.. update.Loadouts.Where(l => PrimaryItem(l) is not null).OrderBy(l => l.Index)];
        if (kept.Count == 0)
        {
            _host.Log($"{bot.Name}: the brain's loadouts name no primary of the catalog; it keeps the host's");
            return;
        }
        lock (Saved)
            Saved[bot.Name] = kept;
        s.Planned = true;
        int preferred = kept.FindIndex(l => l.Index == update.PreferredSlot);
        s.LoadoutIndex = preferred >= 0 ? preferred : 0;
        _host.Log($"{bot.Name}: loadouts " + string.Join(", ", kept.Select((l, i) => (i == s.LoadoutIndex ? "*" : "") + PrimaryItem(l)!.Item.Label)));
    }

    /// <summary>A loadout's primary, if the catalog has it.</summary>
    private CatalogPrimary? PrimaryItem(CustomLoadoutSpec loadout) =>
        loadout.Slots.TryGetValue(PrimaryCategory, out List<string>? ids) && ids.Count > 0 && _catalog.TryGetValue(ids[0], out CatalogPrimary? c) ? c : null;

    /// <summary>The bot's own grid: the host's (the costume halves and the rest are what the seat already holds) with
    /// the chosen primary (entry, configuration, skin 0 [guess: the default skin]); a secondary equal to it becomes
    /// the host's primary instead, or (that too the same pack) the first other entry, configuration 0 [guess: whether
    /// GCI refuses one pack in both slots is not read; the host's own grids so far never had it].</summary>
    public static byte[] OwnGrid(byte[] host, int entry, int config, (int Entry, int Config)? secondary = null)
    {
        byte[] g = (byte[])host.Clone();
        if (secondary is { } sec && sec.Entry != entry)
            (g[1], g[6], g[11]) = ((byte)sec.Entry, (byte)sec.Config, 0);
        else if (g[1] == entry)
        {
            if (host[0] != entry)
                (g[1], g[6], g[11]) = (host[0], host[5], host[10]);
            else
                (g[1], g[6], g[11]) = ((byte)(entry == 0 ? 1 : 0), 0, 0);
        }
        g[0] = (byte)entry;
        g[5] = (byte)config;
        g[10] = 0;
        return g;
    }

    /// <summary>The grid the bot should be holding now, or null (no plan, no host grid yet).</summary>
    private byte[]? WantedGrid(BridgeBot bot)
    {
        State s = Of(bot);
        if (!s.Planned || _grid is not { } host)
            return null;
        List<CustomLoadoutSpec>? saved;
        lock (Saved)
            saved = Saved.GetValueOrDefault(bot.Name);
        if (saved is null || s.LoadoutIndex < 0 || s.LoadoutIndex >= saved.Count || PrimaryItem(saved[s.LoadoutIndex]) is not { } c)
            return null;
        byte[] own = OwnGrid(host, c.Entry, c.Config, SecondaryPick(saved, s.LoadoutIndex, c.Entry));
        if (_gadgets is { } gs && GadgetOf(bot.Name, gs.Kinds) is { } mine)
        {
            own[gs.At[0]] = (byte)mine.Entry;
            for (int i = 1; i < gs.At.Length; i++)
                own[gs.At[i]] = 0;
        }
        return own;
    }

    /// <summary>A movement gadget of the loadout's second support slot: its entry there, how much faster its wearer runs
    /// and sprints, how fast its jump goes up (m/s; 0: the player's own), and its share among the bots.</summary>
    public sealed record Gadget(string Name, int Entry, float Run, float Sprint, float JumpUp, float Share);

    /// <summary>The gadget a player always carries: by its name, by share (the same every match).</summary>
    public static Gadget? GadgetOf(string name, Gadget[] kinds)
    {
        float total = kinds.Sum(k => k.Share);
        if (total <= 0)
            return null;
        uint h = 2166136261;
        foreach (char ch in name)
            h = (h ^ ch) * 16777619;
        h ^= h >> 15;
        float at = h % 10007 / 10007f * total;
        foreach (Gadget k in kinds)
        {
            at -= k.Share;
            if (at < 0)
                return k;
        }
        return kinds[^1];
    }

    /// <summary>
    /// The gun a bot carries second, for when its primary runs dry (Equip): the primary of the first of its other
    /// loadouts with another pack (what the brain planned it would also play), else the first catalog pack that is
    /// not the primary's, its plain configuration. Only catalog packs, so the gun is one the profile paces.
    /// [guess] The host gives a seat its grid's secondary the way it gives the primary (not read; checked by the
    /// equip taking, see the "secondary" log lines).
    /// </summary>
    private (int Entry, int Config)? SecondaryPick(List<CustomLoadoutSpec> saved, int current, int primaryEntry)
    {
        for (int i = 0; i < saved.Count; i++)
            if (i != current && PrimaryItem(saved[i]) is { } other && other.Entry != primaryEntry)
                return (other.Entry, other.Config);
        return _catalog.Values.Where(c => c.Entry != primaryEntry).OrderBy(c => c.Entry).ThenBy(c => c.Config)
            .Select(c => ((int, int)?)(c.Entry, c.Config)).FirstOrDefault();
    }

    /// <summary>
    /// At a death, the brain may pick another of the bot's loadouts, as a person picks a class on the respawn screen
    /// (CHOICE "loadout": each option the manifest gun its primary is). The pick goes out as the bot's player info and
    /// is applied at its next spawn.
    /// </summary>
    private void OfferLoadouts(BridgeBot bot)
    {
        State s = Of(bot);
        List<CustomLoadoutSpec>? saved;
        lock (Saved)
            saved = Saved.GetValueOrDefault(bot.Name);
        if (!s.Planned || saved is not { Count: > 1 })
            return;
        _host.SendChoice(new ChoiceMessage
        {
            Slot = bot.Slot,
            Kind = "loadout",
            Current = s.LoadoutIndex,
            Options = [.. saved.Select(l => PrimaryItem(l) is { } c
                ? new ChoiceOption { Items = [c.Gun.Item.Id], Label = c.Item.Label }
                : new ChoiceOption { Items = [HeldItemId] })],
        });
    }

    public void OnChoiceReply(BridgeBot bot, ChoiceReply reply)
    {
        State s = Of(bot);
        if (reply.Kind != "loadout" || reply.Option == s.LoadoutIndex || reply.Option < 0)
            return;
        int count;
        lock (Saved)
            count = Saved.GetValueOrDefault(bot.Name)?.Count ?? 0;
        if (reply.Option >= count)
            return;
        s.LoadoutIndex = reply.Option;
        _host.Log($"{bot.Name}: switches to loadout {reply.Option} at its next spawn");
    }

    public void OnSeatClosed(BridgeBot bot) => _updateOf.Remove(bot.Slot);

    private static State Of(BridgeBot bot) => (State)(bot.GameState ??= new State());

    private Profile.GunSpec? Held => _host.Profile.Guns.Find(g => g.Item.Id == HeldItemId);

    public void OnRecord(BridgeBot bot, PlayerRecord p)
    {
        PollGrid();
        Learn();
        State s = Of(bot);
        bool alive = p.State == _space.AliveState;
        if (s.WasAlive && !alive)
            OfferLoadouts(bot);
        if (alive && (!s.WasAlive || p.Id != s.LifeId))
        {
            // A new life, with full ammo. Not told by the record's id alone: the game keeps one player object for all of
            // a client's lives (live 2026-12-23), and counting by id left bots out of ammo from their second life on.
            s.LifeId = p.Id;
            s.AmmoLeft.Clear();
            s.DryLogged = false;
            s.UnarmedSince = 0;
            s.OwnRetries = 0;
        }
        s.WasAlive = alive;
        if (SlotOf(p) is { } slot)
            _slotNow[bot.Slot] = slot;
        else if (p.Weapon == 0)
            _slotNow.Remove(bot.Slot);
        Loadout(bot, p);
        Equip(bot, p);
    }

    public void OnPlaced(BridgeBot bot)
    {
        State s = Of(bot);
        s.Animator?.Reset();
        s.ReloadUntil = 0;
        s.Bloom = s.Streak = 0;
        s.FlyTo = null;
        s.OnPadSince = 0;
        s.EquipSlot = null;
        // A new life: the loadout sent before it is the one it spawned with, so its primary is tried again.
        s.PrimaryMisses = 0;
        s.HostPrimaryMisses = 0;
        s.SecondaryMisses = 0;
        // The gadget of the loadout it spawned with is on its feet from now.
        s.Gadget = _gadgets is { } gs && s.GridSent is { } worn && worn[gs.At[0]] is var entry ? Array.Find(gs.Kinds, k => k.Entry == entry) : null;
        (bot.RunPace, bot.SprintPace) = s.Gadget is { } on ? (on.Run, on.Sprint) : (1f, 1f);
        // Spawned unarmed (the host's default weapon): nothing carried yet. Not "unknown" (Match sends 999): the brain
        // takes the most it saw in a life as a full reserve, and a 999 made every bot short of ammo all life long.
        if (_ammo.Length > 0)
            bot.Reserve = 0;
    }

    public void OnCorrected(BridgeBot bot, bool onFloor)
    {
        State s = Of(bot);
        s.FlyTo = null;
        s.OnPadSince = 0;
        if (onFloor)
            return;
        // In the air: fall from here as a jump comes down (the flight lands on the first floor below).
        s.TakeOff = bot.Height;
        bot.InAir = _space.JumpKind is not null;
        s.Flight = _space.JumpKind;
        s.Hop = false;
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
        if (!unarmed)
            s.UnarmedSince = 0;
        else if (s.UnarmedSince == 0)
            s.UnarmedSince = Math.Max(now, 1);
        // Every life begins with a moment of no weapon, and the host arms the player itself. Only a bot left without one
        // is sent a loadout again: the host puts one on a living player at once (0x86ca08), a new body in the middle of
        // its first steps (live 2026-12-23: the host's loadout, then the bot's own, at every respawn).
        bool leftUnarmed = unarmed && now - s.UnarmedSince >= UnarmedMs && now - s.InfoAt > InfoRetryMs;
        if (s.InfoSent > 0 && !(leftUnarmed && s.OwnSent == 0 && s.InfoSent < InfoTries))
        {
            if (leftUnarmed && s.OwnSent > 0 && s.OwnRetries < InfoTries)
            {
                s.OwnRetries++;
                s.InfoAt = now;
                s.GridSent = null; // its own goes again, never the host's over it
                _host.Log($"{bot.Name}: still no weapon after {(now - s.UnarmedSince) / 1000.0:F1} s alive: its own loadout again ({s.OwnRetries})");
            }
            OwnLoadout(bot, s, alive: p.State == _space.AliveState);
            return;
        }
        SeatMessage m = new();
        info.Build(m, new Dictionary<string, object> { ["name"] = bot.Name });
        _host.Send(bot, m, reliable: true);
        s.InfoSent++;
        s.InfoAt = now;
        s.GridSent = null; // the host's copy replaced the seat's grid: the bot's own goes again
        _host.Log($"{bot.Name}: player info (loadout) sent{(s.InfoSent > 1 ? $", try {s.InfoSent}: still no weapon" : "")}");
    }

    /// <summary>
    /// The bot's own loadout (game.json bridge messages "player_info_own"): once its first player info has gone, and
    /// whenever the grid it should hold (the brain's chosen loadout on the host's grid) differs from the one last sent.
    /// Reliable, so it runs after the first one, in order.
    /// </summary>
    private void OwnLoadout(BridgeBot bot, State s, bool alive)
    {
        if (!_space.Messages.TryGetValue("player_info_own", out MessageTemplate? own) || WantedGrid(bot) is not { } want
            || (s.GridSent is { } sent && sent.AsSpan().SequenceEqual(want)))
            return;
        // A change waits for its next death, as a person's pick does: the brain's answer can come after the respawn, and a
        // person changing class changes the grid every bot's is made from; the host would remake the living body.
        if (alive && s.GridSent is not null)
            return;
        SeatMessage m = new();
        own.Build(m, new Dictionary<string, object> { ["name"] = bot.Name, ["grid"] = want });
        _host.Send(bot, m, reliable: true);
        s.GridSent = want;
        s.OwnSent++;
        s.PrimaryMisses = 0;
        _host.Log($"{bot.Name}: own loadout sent (grid {Convert.ToHexString(want)}: primary {(PrimaryOf(want) is { } w ? WeaponName(w) : "unknown")})");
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
        // The equip just sent took: the record the bot now holds is that weapon's. Only soon after it, in the same life
        // (a respawn also changes the weapon: OnPlaced forgets the equip).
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
        // The bot's own primary (its own grid, else the host's it copied); then the host's primary (owned from the
        // first player info if the own one was not applied yet); then a person's gun.
        uint? own = PrimaryOf(s.GridSent) ?? Primary(), hostPrimary = Primary();
        // Out of rounds for the primary (a console player's weapon switch when it clicks empty): the secondary, while
        // it has rounds; both dry, it keeps what it holds. A care station's refill brings the primary back (below).
        uint? second = s.GridSent is not null ? SecondaryOf(s.GridSent) : null;
        if (own is { } dryPrimary && CountedLeft(s, dryPrimary) == 0)
        {
            if (second is not { } sec || sec == dryPrimary || CountedLeft(s, sec) == 0 || s.SecondaryMisses >= PrimaryTries)
                return;
            if (held == sec)
            {
                s.SecondaryMisses = 0;
                return;
            }
            target = sec;
            why = "its secondary: the primary is out of ammo";
            s.SecondaryMisses++;
        }
        else if (own is { } primary && s.PrimaryMisses < PrimaryTries)
        {
            if (held == primary)
            {
                s.PrimaryMisses = 0;
                return;
            }
            target = primary;
            why = s.GridSent is not null ? "its own primary" : "the loadout's primary";
            s.PrimaryMisses++;
        }
        else if (hostPrimary is { } hp && hp != own && s.HostPrimaryMisses < PrimaryTries)
        {
            if (held == hp)
                return;
            target = hp;
            why = "the host's primary (its own was not taken)";
            s.HostPrimaryMisses++;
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
        bool falling = _space.Mover ? !bot.InAir && bot.AirMs >= FallShownMs && bot.Moved.Z < -1.5f : !bot.InAir && bot.FallSpeed > 0f;
        bool airborne = bot.InAir || falling;
        float vz = bot.InAir ? bot.VZ : (falling ? -bot.FallSpeed : 0f);
        bool place = false;
        Vector2 across = bot.Velocity;
        if (_space.Mover)
        {
            // The host's mover flies it: a flight's upward speed at the start (a jump from the ground), then the host's
            // own gravity; never the bridge's held vertical speed (live 2026-12-17: with it, bots launched again and again
            // climbed 36 m). The start goes in a few updates, as one may be lost: off the ground the mover ignores it. A
            // put-back is a placement the host carries out, asked for until the game shows it (Match.Follow).
            vz = bot.InAir && bot.FlightKick ? bot.KickSpeed : 0f;
            if (bot.KickTicks > 0)
                bot.KickTicks--;
            place = bot.PlacePending;
            across = place ? default : bot.SentVelocity;
        }
        Vector3 velocity = _space.ToGame(across, vz);
        bool crouched = _crouchOn && bot.Crouched;
        // What it looks like: how the body really moves (a bot held by a wall stands, one pushed along slides that way).
        Vector2 moved = _space.Mover ? new Vector2(bot.Moved.X, bot.Moved.Y) : bot.Velocity;
        float speed = moved.Length();
        s.Animator ??= new GciAnimator(_body, _space.AnimLayers, bot.Slot % 8 * 40);
        uint? weapon = _slotNow.TryGetValue(bot.Slot, out uint held) ? held : null;
        BodyState look = new(speed, speed > 0.05f ? GameSpace.Wrap(MathF.Atan2(moved.Y, moved.X) - bot.Yaw) : 0f,
            bot.Sprinting && speed > 3f, crouched, bot.Aiming, Rising: bot.InAir && bot.VZ > 0, Falling: falling || (bot.InAir && bot.VZ <= 0),
            s.ReloadUntil != 0, bot.ShotNow, ShotEveryMs(weapon), weapon);
        bot.ShotNow = false;
        GciPlayerUpdate.Build(message, _space, game, velocity, q, s.Animator.Next(look, _host.NowMs), airborne, crouched, Match.Dt, inFlight: false, place: place);
        _host.Send(bot, message);
        return true;
    }

    /// <summary>[guess] A bot off the ground this long with no jump is shown falling (a step down is not).</summary>
    private const float FallShownMs = 150f;
    /// <summary>The weapon each bot holds, by slot (arsenal index; none while not known).</summary>
    private readonly Dictionary<int, uint> _slotNow = [];

    /// <summary>Time between the weapon's shots, ms (its profile gun's rate).</summary>
    private float ShotEveryMs(uint? weapon) =>
        1000f / Math.Max((weapon is { } w && _gunOfWeapon.TryGetValue(w, out Profile.GunSpec? g) ? g : Held)?.Item.RoundsPerS ?? 5f, 0.5f);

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
        if (!_space.Messages.TryGetValue("shot", out MessageTemplate? shot) || GunOf(p) is not { } gun)
            return;
        State s = Of(bot);
        long now = _host.NowMs;
        // Another gun in hand (its own primary after the host's, a fallback): its own magazine.
        if (s.MagGun != gun.Item.Id)
        {
            s.MagGun = gun.Item.Id;
            bot.InMag = gun.Item.Mag;
            s.DryLogged = false; // its secondary (or the primary back): its own "out of ammo" line
        }
        // Armed: holding a weapon, and not the default one a respawn gives (Unarmed: nothing to shoot or reload).
        uint? slot = SlotOf(p);
        bool armed = !_space.ReportsWeapon || (s.Weapon != 0 && (_defaultWeapon < 0 || slot != (uint)_defaultWeapon));
        // The rounds it carries, as the host counts them (the host fires nothing once they are spent: CWeapon::Fire
        // 0x932a24 checks the arsenal's total, 0x937cec; a reload only refills the magazine from it). Null: not counted.
        int? left = armed ? AmmoLeftOf(s, slot) : null;
        if (left is { } before0 && slot is { } w0)
            left = Refill(bot, s, w0, before0, game, now);
        if (bot.InMag < 0)
            bot.InMag = gun.Item.Mag;
        if (left is { } carried && bot.InMag > carried)
            bot.InMag = carried;
        // Unknown (-1, sent as 999) only for a weapon held whose ammo is not counted; unarmed carries nothing. While the
        // weapon itself is not known yet (the first moments of a life), what was last told: one 999 there and the brain,
        // which takes the most it saw in a life as a full reserve, felt short of ammo for the rest of it and stood at
        // care stations for as long as it lets itself (found offline 2026-12-22).
        bot.Reserve = left is { } r ? Math.Max(0, r - bot.InMag) : _ammo.Length == 0 ? -1
            : armed && slot is null ? Math.Max(bot.Reserve, 0) : armed ? -1 : 0;
        if (s.ReloadUntil != 0)
        {
            if (now < s.ReloadUntil)
                return;
            bot.InMag = left is { } l ? Math.Min(gun.Item.Mag, l) : gun.Item.Mag;
            bot.Reserve = left is { } r2 ? Math.Max(0, r2 - bot.InMag) : -1;
            s.ReloadUntil = 0;
        }
        if (left == 0)
        {
            // Out of ammo: nothing to fire or reload until a respawn gives it more (the brain is told 0 and 0).
            if (!s.DryLogged)
                _host.Log($"{bot.Name}: out of ammo for {WeaponName(slot!.Value)} after {s.Shots} shots");
            s.DryLogged = true;
            return;
        }
        if (armed && (left is null || left > bot.InMag) && (bot.InMag == 0 || ((bot.Held & BitReload) != 0 && bot.InMag < gun.Item.Mag)))
        {
            Reload(bot, p, gun, now);
            return;
        }
        if ((bot.Held & BitFire) == 0 || bot.InMag == 0 || now < s.NextShot || !armed)
            return;
        // The next one a full interval after this one was due, not after this tick: rounding each up to a tick made an
        // 11-a-second gun fire 10. After a pause it starts from now.
        double every = 1000.0 / Math.Max(gun.Item.RoundsPerS, 0.5f);
        s.NextShot = now - s.NextShot < Math.Min(every, 1000 * Match.Dt) ? s.NextShot + every : now + every;
        bot.ShotNow = true;
        bot.InMag--;
        if (left is { } before && slot is { } held)
        {
            s.AmmoLeft[held] = before - 1;
            bot.Reserve = Math.Max(0, before - 1 - bot.InMag);
        }
        float flat = MathF.Cos(bot.Pitch);
        Vector3 aimBrain = new(MathF.Cos(bot.Yaw) * flat, MathF.Sin(bot.Yaw) * flat, MathF.Sin(bot.Pitch));
        Vector3 aim = _space.DirectionToGame(aimBrain);
        Vector3 eye = game + new Vector3(0, _space.EyeHeight, 0);
        Vector3 eyeBrain = new(bot.Position, bot.Height + _space.EyeAbove(bot.Lift));
        _host.Shot(bot, p, eyeBrain, aimBrain);
        float perturb = NextPerturb(bot, s, now);
        SeatMessage m = new();
        // Down the sights: the message's first bit set, and how far they are up (u8, all the way), as a console's shot.
        bool sights = _aimOn && bot.Aiming && !bot.Sprinting;
        if (sights && _space.Messages.TryGetValue("shot_aimed", out MessageTemplate? aimed))
            shot = aimed;
        shot.Build(m, new Dictionary<string, object>
        {
            ["seed"] = (uint)_host.Random.Next(256), ["perturb"] = BloomSpec.Byte(perturb), ["eye"] = eye, ["aim"] = aim,
        });
        _host.Send(bot, m);
        if (++s.Shots % 50 == 1)
            _host.Log($"{bot.Name}: shot {s.Shots} ({gun.Label}, perturb {perturb:F2}{(sights ? ", sights" : "")})");
    }

    /// <summary>
    /// Rounds this life still carries for the weapon held: what it spawned with (weapons.json "ammo") less the shots
    /// sent since (OnRecord starts each life with full ammo). Null when the weapon or its ammo is not known.
    /// [guess] Weapons sharing an ammo type are counted apart; care stations are counted (Refill), pickups are not.
    /// </summary>
    private int? AmmoLeftOf(State s, uint? slot)
    {
        if (slot is not { } w || w >= _ammo.Length || _ammo[w] is not [var initial, ..])
            return null;
        return s.AmmoLeft.TryGetValue(w, out int left) ? left : initial;
    }

    /// <summary>
    /// A care station's refill, as the host gives it (Arsenal/RefillStations "CareStation": every update_ms, to anyone
    /// within radius): while the bot stands in one, the held weapon's count grows by its "refill" each update, up to
    /// what it can carry (weapons.json "ammo" max). [guess] Measured as a sphere round the station from the bot's
    /// object, which may count a little less than the host gives (never more); the host's own range test is not read.
    /// [guess] Only the held weapon is counted. Returns the rounds now carried.
    /// </summary>
    private int Refill(BridgeBot bot, State s, uint weapon, int left, Vector3 game, long now)
    {
        int station = -1;
        for (int i = 0; i < _supply.Count && station < 0; i++)
            if (Vector3.DistanceSquared(_supply[i].At, game) <= _careRadius * _careRadius)
                station = i;
        if (station < 0)
        {
            s.AtStation = -1;
            return left;
        }
        if (s.AtStation != station)
        {
            s.AtStation = station;
            s.RefillLogged = false;
            s.NextRefillAt = now + _careUpdateMs;
            _host.Log($"{bot.Name}: at care station {_supply[station].Name} with {left} rounds of {WeaponName(weapon)}");
            return left;
        }
        if (now < s.NextRefillAt)
            return left;
        s.NextRefillAt = now + _careUpdateMs;
        // The station refills every ammo the player carries: the held weapon, the ones counted this life, and the
        // own grid's primary and secondary (so a bot on its secondary gets its primary back).
        HashSet<uint> carried = [weapon, .. s.AmmoLeft.Keys];
        if (PrimaryOf(s.GridSent) is { } gp)
            carried.Add(gp);
        if (SecondaryOf(s.GridSent) is { } gs)
            carried.Add(gs);
        int heldNow = left;
        foreach (uint w in carried)
        {
            if (w >= _refill.Length || _refill[w] is not { } per || w >= _ammo.Length || _ammo[w] is not [var initial, var max])
                continue;
            int was = w == weapon ? left : s.AmmoLeft.TryGetValue(w, out int l) ? l : initial;
            if (was >= max)
                continue;
            int got = Math.Min(max, was + per);
            s.AmmoLeft[w] = got;
            if (w == weapon)
            {
                heldNow = got;
                if (was == 0)
                    s.DryLogged = false;
                if (got == max && !s.RefillLogged) // once a visit, not after each shot's top-up while standing in it
                {
                    s.RefillLogged = true;
                    _host.Log($"{bot.Name}: refilled to {max} rounds at {_supply[station].Name}");
                }
            }
        }
        return heldNow;
    }

    /// <summary>The profile gun of the weapon the bot holds (by its pack), else the default gun.</summary>
    private Profile.GunSpec? GunOf(PlayerRecord p) =>
        SlotOf(p) is { } w && _gunOfWeapon.TryGetValue(w, out Profile.GunSpec? g) ? g : Held;

    /// <summary>
    /// This shot's perturb (game.json bridge "bloom"): the bot's stance now plus its firing streak, which falls off
    /// between shots and grows with each one.
    /// </summary>
    private float NextPerturb(BridgeBot bot, State s, long now)
    {
        if (s.StreakAt != 0)
            s.Streak = MathF.Max(0f, s.Streak - _bloom.RecoverPerS * (now - s.StreakAt) / 1000f);
        float since = Math.Clamp((now - s.StreakAt) / 1000f, 0f, 10f);
        s.StreakAt = now;
        if (_bloomFromWeapon && _slotNow.TryGetValue(bot.Slot, out uint held) && _body.Accuracy(held) is { } a)
        {
            // The weapon's own numbers: toward its stance's bloom at the weapon's rates [guess: the console's formula is
            // not read; the numbers are the game's], and the firing streak on top.
            float speed = _space.Mover ? new Vector2(bot.Moved.X, bot.Moved.Y).Length() : bot.Velocity.Length();
            bool crouched = _crouchOn && bot.Crouched;
            float want = bot.InAir ? a.Air : speed < 0.3f ? (crouched ? a.CrouchStill : a.Still) : crouched ? a.CrouchWalk
                : speed < 2.9f ? a.Walk : a.Run;
            s.Bloom = s.Bloom < want ? MathF.Min(want, s.Bloom + a.UpPerS * since) : MathF.Max(want, s.Bloom - a.DownPerS * since);
            float own = Math.Clamp(s.Bloom + s.Streak, 0f, 1f);
            s.Streak = MathF.Min(s.Streak + _bloom.PerShot, _bloom.ShotsMax);
            return own;
        }
        bool moving = bot.Velocity.LengthSquared() > 0.09f;
        float perturb = _bloom.Perturb(moving, bot.Sprinting, bot.InAir || bot.FallSpeed > 0f, _crouchOn && bot.Crouched, s.Streak);
        s.Streak = MathF.Min(s.Streak + _bloom.PerShot, _bloom.ShotsMax);
        return perturb;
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
        // The reload animation's length is the default gun's (game.json anims); any other gun takes its profile time.
        int ms = _space.ReloadMs > 0 && gun.Item.Id == HeldItemId ? _space.ReloadMs : (int)(gun.Item.ReloadS * 1000);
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
        if (_host.Map.Nav is not { } nav || bot.Polygon == 0)
            return false;
        State s = Of(bot);
        bool pressed = (bot.Held & BitJump) != 0, first = pressed && !s.JumpHeld;
        s.JumpHeld = pressed;
        return Jump(bot, nav, target) || first && Hop(bot, s, nav);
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
        s.Hop = false;
        bot.VZ = jump.SpeedUp;
        bot.FlightKick = true;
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
    /// A player's own jump, where the brain presses it: on along the way it is running, at its gadget's height where there
    /// is headroom for that, else a plain one. Only to floor it could have walked to (the flight then ends on the mesh, as
    /// <see cref="Launch"/> asks), under an open sky for the whole arc; the host's own physics fly it.
    /// </summary>
    private bool Hop(BridgeBot bot, State s, NavMap nav)
    {
        if (_space.JumpKind is not { } jump || bot.FallSpeed > 0 || bot.DropTo is not null)
            return false;
        Vector3 feet = new(bot.Position, bot.Height);
        if (_pads.Exists(p => p.Holds(feet, PadRadius)))
            return false;
        foreach (float up in s.Gadget is { JumpUp: var g } && g > jump.SpeedUp ? (float[])[g, jump.SpeedUp] : [jump.SpeedUp])
        {
            float flight = 2 * up / jump.Gravity, top = up * up / (2 * jump.Gravity);
            Vector2 across = bot.Velocity * flight;
            Vector3 there = feet + new Vector3(across, 0);
            long polygon = bot.Polygon;
            Vector3 land = nav.Move(feet, there, ref polygon);
            if (Vector2.Distance(new Vector2(land.X, land.Y), new Vector2(there.X, there.Y)) > 0.4f || MathF.Abs(land.Z - feet.Z) > 0.6f)
                continue;
            Vector3 waist = new(0, 0, 1f), peak = (feet + land) / 2 + new Vector3(0, 0, top + HeadRoomM);
            if (!_host.Map.LineOfSight(feet + waist, peak) || !_host.Map.LineOfSight(peak, land + waist)
                || !_host.Map.LineOfSight(feet + waist, feet + new Vector3(across * 0.2f, 0.65f * top + HeadRoomM)))
                continue;
            bot.InAir = true;
            s.Flight = jump;
            s.Hop = true;
            bot.VZ = up;
            bot.FlightKick = true;
            s.TakeOff = bot.Height;
            s.FlyTo = land;
            bot.Polygon = 0;
            if (++s.Hops % 25 == 1)
                _host.Log($"{bot.Name}: hopped at ({feet.X:F1}, {feet.Y:F1}, {feet.Z:F1}), {across.Length():F1} m on, {top:F1} m up"
                    + $"{(up > jump.SpeedUp ? $" ({s.Gadget!.Name})" : "")}, hop {s.Hops}");
            return true;
        }
        return false;
    }

    /// <summary>Room over the feet at the top of a hop, m: a player's height and a little.</summary>
    private const float HeadRoomM = 2.1f;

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
        Vector3? to = nav.LinkAt(new Vector3(pad.Centre, pad.Floor), bot.Velocity, out _, out Vector3 end, out byte area)
            && NavMap.IsWalkOffLink(area) && area != NavMap.JumpArea && end.Z > pad.Floor + 0.5f ? end : null;
        // Only to a floor the mesh has (a link's end the build could not join to a floor leads nowhere).
        if (to is { } t0 && !nav.Floor(t0, out _, out Vector3 onMesh, across: 0.3f, below: 0.5f, above: 0.5f))
            to = null;
        // No landing on the mesh: no flight. A flight without one was steered by the stick and came down on whatever
        // floor the mesh had under it, through roofs and walls the mesh leaves out (unreachable roofs are pruned), or
        // fell on past the level's bottom (live 2026-12-15: bots in walls and under the map). The host does not bounce
        // a seat itself (it goes where its updates put it), so the bot just walks over the pad.
        if (to is null)
        {
            if (now - s.OnPadSince >= PadWaitMs && _padsWithoutLanding.Add(pad.Name))
                _host.Log($"{bot.Name}: {pad.Name} has no landing on the mesh this way; bots walk over it");
            return;
        }
        bot.InAir = true;
        s.Flight = pad.Kind;
        s.Hop = false;
        bot.VZ = pad.Kind.SpeedUp;
        bot.FlightKick = true;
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
        if (s.FlyTo is { } jumpTo && k == _space.JumpKind && !s.Hop)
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
        // Fallen far below where it took off with no floor met: lost (past the level's edge, or through a floor the
        // mesh lacks). Back to where it last stood, before the game shows it under the map.
        if (bot.Height < s.TakeOff - LostFallM && bot.ReturnToLastGood())
        {
            s.FlyTo = null;
            s.Flight = null;
            _host.Log($"{bot.Name}: fell {LostFallM:F0} m below its take-off with no floor; put back where it last stood (put back {bot.PutBack})");
            return;
        }
        // Coming down: the first floor between the last height and this one.
        Vector3 at = new(bot.Position, was);
        bool fell = bot.Height < s.TakeOff - 40f;
        if (nav.Floor(at, out long polygon, out Vector3 floor, across: fell ? 3f : 0.3f, below: was - bot.Height + (fell ? 60f : 0.1f), above: 0.05f)
            && (fell || (floor.Z >= bot.Height - 0.05f && floor.Z <= was + 0.05f)))
        {
            // A jump that came down far from its end (another floor on the way): not tried again this match.
            if (s.Flight == _space.JumpKind && !s.Hop && s.FlyTo is { } missed && Vector3.Distance(floor, missed) > 2f && _badJumps.Add(missed))
                _host.Log($"{bot.Name}: the jump to ({missed.X:F1}, {missed.Y:F1}, {missed.Z:F1}) came down {Vector3.Distance(floor, missed):F1} m off; left out from now on");
            if (s.Hop ? s.Hops % 25 == 1 : s.Flight == _space.JumpKind ? s.Jumps % 10 == 1 : s.Launches % 5 == 1)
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

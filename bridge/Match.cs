using System.Buffers.Binary;
using System.Net.Sockets;
using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotAgent.Bridge;

/// <summary>
/// One match on the host: it picks the level's map package from where players spawn, links to the brain,
/// seats the bots through the agent and walks them on the map each tick, as the brain's sticks say.
/// <para>A body of the server-side kind (BotBrain docs/ADDING-A-GAME.md): in a peer-to-peer game the clients own
/// their characters, so the bot's movement is done here, on the map package's navigation mesh (as the MAG body's
/// WalkOnMesh). Everything one game alone needs (its actions and teams, its movement and weapon messages, its jumps)
/// is its <see cref="IGameAdapter"/>'s; this class knows no game.</para>
/// </summary>
public sealed class Match : IDisposable, IBridgeHost
{
    public const int TickHz = 30;
    public const float Dt = 1f / TickHz;

    private readonly GameSpace _space;
    private readonly Profile _profile;
    private readonly GridMap _map;
    private readonly IRelay _relay;
    private readonly int _botCount;
    private readonly FootBodyMotor _motor;
    private readonly object _gate = new();
    private readonly List<BridgeBot> _bots = [];
    private readonly Dictionary<int, BridgeBot> _bySlot = [];
    private readonly Dictionary<int, byte> _wantedTeams = [];
    private readonly List<PlayerRecord> _orphans = [];
    /// <summary>The brain's WELCOME after the link came back (external brain only), for the tick loop to act on.</summary>
    private Welcome? _relink;
    /// <summary>Tries to get a dropped link to an external brain back before the match's bots stop [guess: about half a minute].</summary>
    public const int ReconnectTries = 6;
    private AttachClient? _attach;
    private Thread? _tickThread;
    private volatile bool _stop;
    private int _disposed;
    private uint _tick;
    private PlayerRecord[] _world = [];
    private readonly VelocityEstimator _humanVelocity = new()
    {
        TeleportThresholdM = TeleportThresholdM,
        MaxSpeedMs = MaxHumanSpeedMs,
        MinDtS = 0.005f,
        MaxDtS = 0.6f,
        HoldVelocityMs = 300,
    };
    private readonly Dictionary<uint, EntitySnapshot> _prevEntities = [];
    private readonly List<ShooterRay> _recentShots = [];
    /// <summary>Shot events made for each person (not a seat), for the log.</summary>
    private readonly Dictionary<uint, int> _humanShots = [];
    private readonly Dictionary<uint, (uint AttackerId, long Ms)> _lastDamagedBy = [];
    private readonly List<EventRecord> _events = [];
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    /// <summary>The score kept for the brain (KillRace.cs); null when the game's settings name no race.</summary>
    private readonly KillRace? _race;

    private readonly record struct EntitySnapshot(bool Alive, float Hp, float HpMax, Vector3 BrainPos, float Yaw, float Pitch, byte Team, uint Weapon, uint Ammo, double FiredAt);
    private readonly record struct ShooterRay(uint EntityId, byte Team, Vector3 Origin, Vector3 Dir, long Ms);

    /// <summary>Maximum distance (m) between consecutive snapshots before a human position jump is treated as a teleport/respawn.</summary>
    public const float TeleportThresholdM = 12f;
    /// <summary>Maximum plausible human ground speed (m/s) [guess].</summary>
    public const float MaxHumanSpeedMs = 25f;

    public event Action<string>? Log;
    /// <summary>This tick's client messages for bots' seats (the adapter's movement and actions).</summary>
    private readonly List<OutMessage> _messages = [];
    /// <summary>Ticks a bot's control was missing or stale and it was held neutral (health line).</summary>
    private long _staleControls;

    public GridMap Map => _map;
    private readonly Random _random = new();
    private readonly IGameAdapter _adapter;
    private readonly uint _bitSprint, _bitCrouch, _bitProne, _bitAim;
    private readonly List<float> _measuredLifts = [];
    /// <summary>[guess] How far back the game's copy of a bot may trail what was sent (48 positions kept, about 1.6 s at 30 Hz).</summary>
    private const int SentHistoryMs = 1200;

    public Match(GameSpace space, Profile profile, GridMap map, IRelay relay, int bots, IGameAdapter adapter)
    {
        _space = space;
        _profile = profile;
        _map = map;
        _relay = relay;
        _botCount = bots;
        _adapter = adapter;
        _race = space.Race is { } race ? new KillRace(race, _clock.ElapsedMilliseconds) : null;
        FootMotorConfig motor = profile.ToFootMotorConfig() with { PitchMin = -1.3f, PitchMax = 1.3f };
        _motor = new FootBodyMotor(space.Gravity > 0 ? motor with { Gravity = space.Gravity } : motor);
        // The adapter first: its game data may decide which verbs it declares.
        adapter.Attach(this);
        _bitSprint = BitOf("sprint");
        _bitCrouch = BitOf("crouch");
        _bitProne = BitOf("prone");
        _bitAim = BitOf("aim");
        _relay.PeekReplied += OnPeek;
    }

    /// <summary>
    /// Whether the host is playing the match (game.json bridge "playing"): null until first read, or when the game
    /// declares no gate. While false the bots are held: no messages at all for them. Live 2026-12-10 (Gotham Power):
    /// the match ended at 23:13:25 and the game put every player on its end-of-match spot, still alive; the bots ran
    /// and shot on, and the host's memory grew 1 MB every 4 s until an allocation failed and the game crashed at
    /// 23:17:14 (RPCS3: sys_memory_allocate ENOMEM, then a write to 0 at 0xf2b6f4). During the 10 minutes of play
    /// before, it had not grown.
    /// </summary>
    private bool? _playing;
    private uint _gameState = uint.MaxValue;
    private long _nextGatePeek;
    private const int GatePeekMs = 250;

    /// <summary>Peeks waiting for their reply, by address (an address asked twice is answered to both).</summary>
    private readonly Dictionary<uint, List<Action<byte[]>>> _peekWaiters = [];

    public void Peek(uint addr, ushort len, Action<byte[]> reply)
    {
        lock (_gate)
        {
            if (!_peekWaiters.TryGetValue(addr, out List<Action<byte[]>>? list))
                _peekWaiters[addr] = list = [];
            if (list.Count > 8)
                list.RemoveAt(0); // replies lost: don't grow
            list.Add(reply);
        }
        _relay.Peek(addr, len);
    }

    private void OnPeek(uint addr, ushort status, byte[] data)
    {
        lock (_gate)
        {
            if (!_peekWaiters.Remove(addr, out List<Action<byte[]>>? list) || status != 0)
                return;
            foreach (Action<byte[]> reply in list)
                reply(data);
        }
    }

    /// <summary>A plausible guest heap or data pointer (a peek through anything else could crash the game).</summary>
    public static bool Pointer(uint v) => v >= 0x10000 && v < 0x80000000 && (v & 3) == 0;

    /// <summary>Reads the host's game state: the pointer first, then the state through the pointer just read.</summary>
    private void PollPlaying(long now)
    {
        if (_space.Playing is not { } gate || now < _nextGatePeek)
            return;
        _nextGatePeek = now + GatePeekMs;
        Peek(gate.Pointer, 4, d =>
        {
            if (d.Length < 4)
                return;
            uint v = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(d);
            if (!Pointer(v))
            {
                SetGameState(uint.MaxValue - 1, gate);
                return;
            }
            Peek(v + gate.Offset, 4, d2 =>
            {
                if (d2.Length >= 4)
                    SetGameState(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(d2), gate);
            });
        });
    }

    private void SetGameState(uint state, PlayingGate gate)
    {
        lock (_gate) // re-entered from a peek reply (already held): fine
        {
            if (state == _gameState)
                return;
            bool playing = gate.States.Contains(state);
            Log?.Invoke(state == uint.MaxValue - 1 ? "game state: no game (the host's pointer is empty); bots held"
                : $"game state {(_gameState == uint.MaxValue ? "?" : _gameState.ToString())} -> {state}: "
                  + (playing ? "playing" : "not playing; bots held"));
            _gameState = state;
            _playing = playing;
        }
    }

    /// <summary>The adapter serving this match.</summary>
    public IGameAdapter Adapter => _adapter;

    /// <summary>For the bridge's health line: bots seated and alive, ticks held neutral for want of fresh control, and how old the world is.</summary>
    public (int Seated, int Alive, long StaleControls, long WorldAgeMs) Health()
    {
        lock (_gate)
            return (_bots.Count(b => b.Seat != 0), _bots.Count(b => b.Alive), _staleControls, _clock.ElapsedMilliseconds - _worldAt);
    }

    public uint BitOf(string action)
    {
        int i = -1;
        for (int k = 0; k < _adapter.Actions.Count; k++)
            if (_adapter.Actions[k] == action)
                i = k;
        return i is >= 0 and < 32 ? 1u << i : 0;
    }

    // IBridgeHost: what the adapter may use.
    GameSpace IBridgeHost.Space => _space;
    Profile IBridgeHost.Profile => _profile;
    IReadOnlyList<PlayerRecord> IBridgeHost.World => _world;
    long IBridgeHost.NowMs => _clock.ElapsedMilliseconds;
    Random IBridgeHost.Random => _random;
    void IBridgeHost.Send(BridgeBot bot, SeatMessage message, bool reliable) => _messages.Add(new OutMessage(bot.Seat, message, reliable));
    void IBridgeHost.SendChoice(ChoiceMessage choice) => _attach?.SendChoice(choice);
    void IBridgeHost.SendLoadoutState(LoadoutStateMessage state) => _attach?.SendLoadoutState(state);
    void IBridgeHost.Log(string text) => Log?.Invoke(text);

    void IBridgeHost.Shot(BridgeBot bot, PlayerRecord player, Vector3 eye, Vector3 aim)
    {
        _events.Add(new EventRecord { Kind = EventKind.Shot, A = player.Id, X = eye.X, Y = eye.Y, Z = eye.Z });
        _recentShots.Add(new ShooterRay(player.Id, player.Team, eye, aim, _clock.ElapsedMilliseconds));
    }

    /// <summary>Links to the brain and asks it for the bots; false if the brain can't be used.</summary>
    /// <param name="reconnect">
    /// Get the link back when it drops (WO-2026-12-14 A.4): only for a brain
    /// in its own process (<c>--brain HOST:PORT</c>), which can restart under
    /// a running match. The bots keep their seats in the game meanwhile and
    /// are handed to the new world's seats as the bot seats already in the
    /// match are at a bridge restart.
    /// </param>
    public bool Start(string host, int port, IReadOnlyList<PlayerRecord> world, bool reconnect = false)
    {
        AttachClient? attach = null;
        try
        {
            attach = new AttachClient();
            attach.SeatTaken += OnSeatTaken;
            attach.SeatLeft += OnSeatLeft;
            attach.ChoiceReplied += OnChoiceReplied;
            attach.LoadoutUpdateReceived += OnLoadoutUpdate;
            attach.Disconnected += OnBrainDisconnected;
            if (reconnect)
            {
                // 0.5, 1, 2, 4, 8, 16 s, then the match's bots stop as before.
                attach.Reconnect = new ReconnectPolicy { MaxAttempts = ReconnectTries };
                attach.Reconnected += welcome => { lock (_gate) _relink = welcome; };
                attach.ReconnectGaveUp += () =>
                {
                    Log?.Invoke("the brain did not come back; the bots stop");
                    _stop = true;
                };
            }

            _teams = _adapter.Teams(world);
            Welcome welcome = attach.Connect(host, port, Manifest());
            if (!welcome.MapLoaded)
            {
                Log?.Invoke($"the brain has no map package {_map.Id} ({_map.Hash()}); no bots");
                attach.Dispose();
                return false;
            }

            // Teams: fill the smallest side first, counting the people already in the match.
            List<int> teams = _teams.Ids.Count > 0 ? _teams.Ids : [0];
            Dictionary<int, int> onTeam = teams.ToDictionary(t => t, _ => 0);
            foreach (PlayerRecord p in world)
                if (!p.IsSeat && onTeam.ContainsKey(p.Team))
                    onTeam[p.Team]++;
            List<SeatInfo> wanted = [];
            lock (_gate)
            {
                _wantedTeams.Clear();
                _orphans.Clear();
                // Bot seats already in the match (a bridge restarted mid-match): taken over, team by team, not opened again.
                foreach (PlayerRecord p in world)
                    if (p.IsSeat)
                        _orphans.Add(p);
                for (int i = 0; i < _botCount; i++)
                {
                    int team = teams.MinBy(t => onTeam[t]);
                    onTeam[team]++;
                    wanted.Add(new SeatInfo { Slot = i, Team = team });
                    _wantedTeams[i] = (byte)team;
                }
                _attach = attach;
            }

            attach.SendSeats(new SeatsMessage { Slots = wanted });
            attach.SendObjectives(_race?.Goals(_clock.ElapsedMilliseconds) ?? new GoalsMessage());
            attach.SendPhase(new PhaseMessage { Phase = "live" });
            _tickThread = new Thread(TickLoop) { IsBackground = true, Name = "bridge-tick" };
            _tickThread.Start();
            Log?.Invoke($"brain world {welcome.WorldId} on {_map.Id}: requested {wanted.Count} seats");
            return true;
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException)
        {
            attach?.Dispose();
            lock (_gate)
                _attach = null;
            Log?.Invoke($"the brain at {host}:{port} could not be used: {e.Message}");
            return false;
        }
    }

    private void OnSeatTaken(SeatTake take)
    {
        lock (_gate)
        {
            if (_bySlot.ContainsKey(take.Slot))
                return;
            byte team = _wantedTeams.TryGetValue(take.Slot, out byte t) ? t : (byte)0;
            BridgeBot bot = new(take.Slot, take.Name, team);
            int adopt = _orphans.FindIndex(p => p.Team == bot.Team);
            if (adopt < 0)
                adopt = _orphans.Count > 0 ? 0 : -1;
            if (adopt >= 0)
            {
                bot.Seat = _orphans[adopt].Client;
                _orphans.RemoveAt(adopt);
                Log?.Invoke($"{bot.Name} takes over seat 0x{bot.Seat:x8} already in the match");
            }
            _adapter.OnSeatTaken(bot, take);
            _bots.Add(bot);
            _bySlot[bot.Slot] = bot;
            Log?.Invoke($"{bot.Name} (team {bot.Team}) seated on slot {bot.Slot}");
        }
    }

    private void OnSeatLeft(SeatLeave leave)
    {
        uint seatToClose = 0;
        lock (_gate)
        {
            if (_bySlot.Remove(leave.Slot, out BridgeBot? bot))
            {
                _bots.Remove(bot);
                _adapter.OnSeatClosed(bot);
                if (bot.Seat != 0)
                {
                    seatToClose = bot.Seat;
                    bot.Seat = 0;
                }
                Log?.Invoke($"{bot.Name} left slot {bot.Slot} ({leave.Reason})");
            }
        }
        if (seatToClose != 0)
        {
            try
            {
                _relay.SeatClose(seatToClose);
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
            {
            }
        }
    }

    private void OnBrainDisconnected(Exception? error)
    {
        if (_attach is { Reconnect: not null })
            Log?.Invoke($"the link to the brain went down ({error?.Message ?? "closed"}); the bots stand still while it comes back");
        else
            _stop = true;
    }

    /// <summary>
    /// The link came back: the brain has a new world with nobody in it. Every
    /// bot's seat in the game becomes a seat to take over (as at a bridge
    /// restart), and the same slots are asked for again; the new world's
    /// seats take them over team by team.
    /// </summary>
    private void Relink(Welcome welcome, AttachClient attach)
    {
        if (!welcome.MapLoaded)
        {
            Log?.Invoke($"the brain came back without the map package {_map.Id}; the bots stop");
            _stop = true;
            return;
        }
        List<SeatInfo> wanted = [];
        lock (_gate)
        {
            foreach (BridgeBot bot in _bots)
            {
                _adapter.OnSeatClosed(bot);
                if (bot.Seat != 0)
                    _orphans.Add(new PlayerRecord(0, 0, bot.Team, default, default, 0, 0, bot.Seat, 0));
            }
            _bots.Clear();
            _bySlot.Clear();
            foreach ((int slot, byte team) in _wantedTeams.OrderBy(w => w.Key))
                wanted.Add(new SeatInfo { Slot = slot, Team = team });
            if (_race is not null)
                _events.AddRange(_race.All()); // the new world knows no score
        }
        attach.SendSeats(new SeatsMessage { Slots = wanted });
        attach.SendObjectives(_race?.Goals(_clock.ElapsedMilliseconds) ?? new GoalsMessage());
        attach.SendPhase(new PhaseMessage { Phase = "live" });
        Log?.Invoke($"the brain is back (world {welcome.WorldId}); asked again for {wanted.Count} seats, {_orphans.Count} in the game to take over");
    }

    private void OnChoiceReplied(ChoiceReply reply)
    {
        lock (_gate)
            if (_bySlot.TryGetValue(reply.Slot, out BridgeBot? bot))
                _adapter.OnChoiceReply(bot, reply);
    }

    private void OnLoadoutUpdate(LoadoutUpdateMessage update)
    {
        lock (_gate)
            if (_bySlot.TryGetValue(update.Slot, out BridgeBot? bot))
                _adapter.OnLoadoutUpdate(bot, update);
    }

    private TeamsSpec _teams = new();

    /// <summary>How tall this game's people are, where game.json says both how high the body's middle and its eyes are.</summary>
    private BodySpec? Body => _space is { Mover: true, EyeHeight: > 0 } ? new BodySpec { EyeM = _space.EyeAbove(_space.MoverHalf) } : null;

    public Manifest Manifest()
    {
        Manifest manifest = new()
        {
            Title = _profile.Game,
            Build = "bridge",
            BodyKind = "server_side",
            TickHz = TickHz,
            Truth = "full",
            LookOutput = "stick",
            Space = new SpaceSpec { Kinds = [SpaceKinds.NavMesh3D], Map = new MapRef { Id = _map.Id, Hash = _map.Hash() } },
            Controls = [new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = [.. _adapter.Actions], Look = _profile.Look, Move = _profile.Move, Body = Body }],
            Teams = _teams,
            KitCatalog = [.. _profile.Guns.Select(g => g.Item.ToKit())],
            GoalKinds = [GoalKinds.ScoreRace],
        };
        _adapter.BuildManifest(manifest);
        return manifest;
    }

    /// <summary>The latest world from the agent (relay thread).</summary>
    public void OnWorld(PlayerRecord[] players)
    {
        lock (_gate)
        {
            _world = players;
            _worldAt = _clock.ElapsedMilliseconds;
        }
    }

    private long _worldAt;

    /// <summary>A seat reply from the agent (relay thread).</summary>
    public void OnSeatReply(SeatReply r)
    {
        lock (_gate)
        {
            if (r.Op == RelayType.SeatMessage)
            {
                BridgeBot? who = _bots.Find(b => b.Seat == r.Seat);
                if (who is not null && who.MessageFailure != (r.Status, r.Detail))
                {
                    who.MessageFailure = (r.Status, r.Detail);
                    Log?.Invoke($"{who.Name}: the agent refused a seat message (status {r.Status}, at operation {r.Detail})");
                }
                return;
            }
            BridgeBot? bot = _bots.Find(b => b.Request == r.Request);
            if (bot is null || r.Op != RelayType.SeatOpen)
                return;
            bot.Request = uint.MaxValue;
            if (r.Status == 0)
            {
                bot.Seat = r.Seat;
                Log?.Invoke($"{bot.Name} seated as 0x{r.Seat:x8}");
            }
            else
                Log?.Invoke($"{bot.Name}: the agent refused the seat (status {r.Status}, detail {r.Detail}); asking again later");
        }
    }

    private void TickLoop()
    {
        ObserveFrame observe = new();
        EventBatch eventBatch = new();
        byte[] buffer = new byte[64 * 1024];
        List<SeatMove> moves = [];
        long next = 0;
        try
        {
            while (!_stop && _attach is { } attach)
            {
                long now = _clock.ElapsedMilliseconds;
                if (now < next)
                {
                    Thread.Sleep((int)Math.Min(next - now, 1000 / TickHz));
                    continue;
                }
                next = Math.Max(next + 1000 / TickHz, now - 100);
                _tick++;
                moves.Clear();
                Welcome? relink;
                lock (_gate)
                    (relink, _relink) = (_relink, null);
                if (relink is not null)
                    Relink(relink, attach);
                PollPlaying(now);
                lock (_gate)
                {
                    AskSeats();
                    Step(moves);
                    SynthesizeEvents(now);
                    Fill(observe, now);
                    eventBatch.Tick = _tick;
                    eventBatch.Count = 0;
                    foreach (EventRecord ev in _events)
                        eventBatch.Add(ev);
                    _events.Clear();
                }
                if (moves.Count > 0)
                    _relay.SeatMoves(moves);
                if (_messages.Count > 0)
                    _relay.SendSeatMessages(_messages);
                _messages.Clear();
                attach.SendObserve(observe, ref buffer);
                if (eventBatch.Count > 0)
                    attach.SendEvents(eventBatch, ref buffer);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            Log?.Invoke($"the link to the brain went down ({e.Message}); the bots stand still");
        }
        _stop = true;
    }

    /// <summary>Asks the agent for each bot's seat, again every few seconds until it has one.</summary>
    private void AskSeats()
    {
        DateTime now = DateTime.UtcNow;
        foreach (BridgeBot bot in _bots)
        {
            if (bot.Seat != 0 || (now - bot.AskedAt).TotalSeconds < 5)
                continue;
            // One at a time: the agent opens a seat per request, and the game takes a moment over each.
            if (_bots.Any(b => b.Request != uint.MaxValue && (now - b.AskedAt).TotalSeconds < 5))
                return;
            bot.AskedAt = now;
            bot.Request = _relay.SeatOpen(bot.Name, bot.Team);
            return;
        }
    }

    /// <summary>
    /// The world record of a seat's player: the alive one. The game keeps one player object for all of a client's lives
    /// (the owner's own had the same id across deaths, live 2026-12-23) and leaves a dead body beside it (state 2, its
    /// own id), so a seat can have several records; the first was often the dead body, and the bot stood still on its
    /// living one while the brain steered it (live 2026-12-09, Crime Alley: 57% of alive time stuck).
    /// With none alive, the newest (last) record, else -1.
    /// </summary>
    private int RecordOf(uint seat)
    {
        int last = -1;
        for (int i = 0; i < _world.Length; i++)
        {
            if (_world[i].Client != seat)
                continue;
            if (_world[i].State == _space.AliveState)
                return i;
            last = i;
        }
        return last;
    }

    private void Step(List<SeatMove> moves)
    {
        // No fresh world (the game stopped, or is between levels): nothing to act on.
        if (_clock.ElapsedMilliseconds - _worldAt > 1000)
            return;
        // The host is not playing the match (before it, or its end): hold every bot, send nothing. Each comes alive
        // again (re-placed where the game has it) once play resumes.
        if (_playing == false)
        {
            foreach (BridgeBot bot in _bots)
                bot.Alive = false;
            return;
        }
        long controlNowMs = Environment.TickCount64;
        foreach (BridgeBot bot in _bots)
        {
            if (bot.Seat == 0)
                continue;
            int at = RecordOf(bot.Seat);
            bot.Entity = at >= 0 && _world[at].State == _space.AliveState ? _world[at].Id : 0;
            if (at >= 0)
                _adapter.OnRecord(bot, _world[at]);
            if (at < 0 || _world[at].State != _space.AliveState)
            {
                bot.Alive = false; // not in the world yet, or dead: the agent asks the game to respawn it
                continue;
            }
            SlotControl control = new() { Slot = (ushort)bot.Slot };
            if (_attach is not { } attach || !attach.TryGetControl((ushort)bot.Slot, controlNowMs, out control))
            {
                control = new SlotControl { Slot = (ushort)bot.Slot };
                _staleControls++;
            }
            bot.MoveX = control.MoveX;
            bot.MoveY = control.MoveY;
            bot.LookX = control.LookX;
            bot.LookY = control.LookY;
            bot.Held = control.Held;

            PlayerRecord p = _world[at];
            // With the mover: where its last update put it, not the object, which trails that by some frames.
            Vector3 there = _space.ToBrain(_space.Mover && bot.Alive ? p.BodyAt(BodyReachM * _space.UnitsPerMetre) : p.Pos);
            // Newly alive, or put somewhere else by the game (a respawn): start from where the game has it. The
            // game's copy trails what was sent by some frames, which after a jump or a launch is metres: a position
            // the bot was sent at in the last SentHistoryMs is that lag, not a move by the game (live 2026-12-10:
            // bots ping-ponged between stale positions and, re-measuring the lift each time, floated up to 3.5 m).
            if (!bot.Alive)
                Place(bot, there, p.Rot);
            else if (_space.Mover)
                Follow(bot, there);
            else if (!bot.WasSentNear(there, 2f, _clock.ElapsedMilliseconds - SentHistoryMs))
                Correct(bot, there);
            Turn(bot);
            // Where it is now, before this tick's step: what it shoots from.
            Vector3 body = _space.ToGame(bot.Position, bot.Height + bot.Lift);
            if (_space.Mover)
            {
                if (bot.PlacePending)
                    bot.Velocity = bot.SentVelocity = default; // it stands where it is being put
                else
                {
                    Vector3 feet = new(bot.Position, bot.Height);
                    long polygon = bot.Polygon;
                    Walk(bot);
                    KeepNearMesh(bot);
                    bot.SentVelocity = bot.PlacePending ? default : KeepInside(bot, feet, polygon);
                }
            }
            else
            {
                Walk(bot);
                KeepOnMesh(bot);
            }
            Vector3 game = _space.ToGame(bot.Position, bot.Height + bot.Lift);
            // A player update carries the whole view, as a console's does; a plain seat move turns the object: yaw only.
            Quaternion q = _space.Space.GameRotation(bot.Yaw, _space.MoveByMessages ? bot.Pitch : 0f);
            bot.Sent = _space.ToBrain(game);
            bot.Remember(bot.Sent, _clock.ElapsedMilliseconds);
            if (!_adapter.EncodeMovement(bot, game, q))
                moves.Add(new SeatMove(bot.Seat, game.X, game.Y, game.Z, q.X, q.Y, q.Z, q.W));
            _adapter.EncodeActions(bot, p, _space.Mover ? body : game);
        }
        BodyLog();
    }

    /// <summary>With the mover: a body reported farther than this from its object is another life's [as runtime/mover.c TELEPORT].</summary>
    private const float BodyReachM = 3f;

    /// <summary>Bodies since the last line: ticks alive, off the mesh, in the air; put back (logged every 30 s).</summary>
    private long _aliveTicks, _offTicks, _airTicks, _bodyLogAt;
    private int _putBacksLogged;

    private void BodyLog()
    {
        if (!_space.Mover)
            return;
        foreach (BridgeBot bot in _bots)
            if (bot.Alive)
            {
                _aliveTicks++;
                if (bot.InAir)
                    _airTicks++;
                else if (bot.Polygon == 0)
                    _offTicks++;
            }
        long now = _clock.ElapsedMilliseconds;
        if (_bodyLogAt == 0)
            _bodyLogAt = Math.Max(now, 1);
        if (now - _bodyLogAt < 30_000 || _aliveTicks == 0)
            return;
        int putBacks = _bots.Sum(b => b.PutBack);
        Log?.Invoke($"bodies: {100.0 * _offTicks / _aliveTicks:F1}% of the time off the play area, {100.0 * _airTicks / _aliveTicks:F1}% in flight, {putBacks - _putBacksLogged} put back in 30 s");
        (_aliveTicks, _offTicks, _airTicks, _bodyLogAt, _putBacksLogged) = (0, 0, 0, now, putBacks);
        LogBodyChecks();
    }

    private uint[]? _bodyChecks;

    /// <summary>
    /// What the agent found wrong with living bots' bodies since the last line and put right (game.json bridge
    /// "body_check"; the seat code of the game): each count names one cause of a broken look, so a match shows
    /// which happen. A count that keeps growing fast is something putting it back every frame.
    /// </summary>
    private void LogBodyChecks()
    {
        if (_space.BodyChecks is not { } spec)
            return;
        Peek(spec.Address, (ushort)(4 * (spec.Fields.Count + 1)), d =>
        {
            if (d.Length < 4 * (spec.Fields.Count + 1) || BinaryPrimitives.ReadUInt32BigEndian(d) != spec.Magic)
                return; // an agent without it
            uint[] now = [.. Enumerable.Range(1, spec.Fields.Count).Select(i => BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(4 * i)))];
            // The counts start over with the game.
            uint[] was = _bodyChecks is { } b && b[0] <= now[0] ? b : new uint[now.Length];
            _bodyChecks = now;
            Log?.Invoke("body checks: " + string.Join(", ", spec.Fields.Select((name, i) =>
                name.StartsWith("last", StringComparison.Ordinal) ? $"{name} 0x{now[i]:x8}" : $"{name} {now[i] - was[i]}")));
        });
    }

    /// <summary>
    /// With the mover: the velocity to ask the host for, so the body stays on the mesh (the play area: the level's own
    /// walls stop it, but nothing in the physics marks where a player may not go). The host has the body a few frames
    /// after it is asked, so the way is checked that far ahead: a bot slows into an edge instead of running over it.
    /// Never faster than the bot runs: a body a little off the mesh is led back, not thrown.
    /// </summary>
    /// <param name="feet">Where the body is now (<see cref="Walk"/> has already moved the bridge's copy on by a tick: from
    /// there, bots stopped a step short of every edge and never took the links over them).</param>
    private Vector2 KeepInside(BridgeBot bot, Vector3 feet, long polygon)
    {
        if (bot.InAir)
            return bot.Velocity;
        Vector2 at = new(feet.X, feet.Y);
        float top = _profile.Move.SprintMS * MathF.Max(1f, bot.SprintPace) * 1.05f;
        Vector2 v = bot.Velocity.Length() > top ? bot.Velocity * (top / bot.Velocity.Length()) : bot.Velocity;
        if (_map.Nav is not { } nav)
            return v;
        if (bot.DropTo is { } drop)
        {
            // Over an edge along a link: on until it is over the lower floor.
            Vector2 way = new Vector2(drop.X, drop.Y) - at;
            Vector2 over = new Vector2(drop.X, drop.Y) - new Vector2(bot.DropFrom.X, bot.DropFrom.Y);
            float along = over.Length() > 0.05f ? Vector2.Dot(at - new Vector2(bot.DropFrom.X, bot.DropFrom.Y), over / over.Length()) : 0;
            // The end of the link can be nearer the lip than half a body: its feet still rest on the edge there, and let go
            // of, it was led back, and a whole team teetered on one ledge of The Docks (offline 2026-12-23). On till it falls.
            bool onTheLip = over.Length() > 0.05f && feet.Z > bot.DropFrom.Z - 0.3f && along < over.Length() + LipM;
            if (_clock.ElapsedMilliseconds - bot.DropSinceMs > DropMs || (way.Length() < 0.25f || along > over.Length()) && !onTheLip)
                bot.DropTo = null;
            else if (way.Length() < 0.25f || along > over.Length())
                return over / over.Length() * 2f;
            else
                return way / way.Length() * MathF.Min(MathF.Max(v.Length(), 2.5f), way.Length() / AheadS);
        }
        if (polygon == 0)
        {
            // Off the mesh: back to it if it is close (it is put back when that does not work, KeepNearMesh).
            if (!nav.Floor(feet, out _, out Vector3 near, across: 2.5f, below: 1.5f, above: 1.5f))
                return default;
            Vector2 way = new Vector2(near.X, near.Y) - at;
            return way.Length() < 0.05f ? default : way / way.Length() * MathF.Min(3f, way.Length() / AheadS);
        }
        Vector3 to = nav.Move(feet, feet + new Vector3(v * AheadS, 0), ref polygon);
        Vector2 kept = (new Vector2(to.X, to.Y) - at) / AheadS;
        float limit = MathF.Max(v.Length(), 1.5f);
        return kept.Length() > limit ? kept * (limit / kept.Length()) : kept;
    }

    /// <summary>[guess] How far ahead the way is checked, s: the relay, the host's frame and the world back (3-4 frames).</summary>
    private const float AheadS = 0.12f;
    /// <summary>How far past a drop link's end a bot goes on while its feet are still on the edge, m: a body's half width and a little.</summary>
    private const float LipM = 0.7f;
    /// <summary>[guess] Longest a bot keeps on along a drop link before the mesh rules again, ms.</summary>
    private const int DropMs = 1500;

    /// <summary>
    /// With the host's mover (game.json bridge "mover", 2026-12-17): the game has the body where the host's physics put
    /// it, so the bridge's body is wherever the game has it, every tick (on the mesh floor there when there is one).
    /// Not just after a placement (<see cref="BridgeBot.FollowFromMs"/>): the game's copy still shows the old spot.
    /// In a flight the bridge steers across and the host's gravity moves it up and down; the flight is over when the
    /// game has it still, on its way down, for <see cref="LandTicks"/> ticks. Live 2026-12-17 without this: the bridge
    /// put bots back on a launch pad the game had them far above, they launched again and again, and climbed 36 m.
    /// </summary>
    private void Follow(BridgeBot bot, Vector3 there)
    {
        long now = _clock.ElapsedMilliseconds;
        Vector3 feet = there - new Vector3(0, 0, bot.Lift);
        if (bot.PlacePending)
        {
            // Being put back: every update asks for it until the game shows it there (or it has long not worked).
            if (bot.FollowFromMs == 0)
                bot.FollowFromMs = now + PlaceHoldMs;
            if (Vector3.Distance(feet, new Vector3(bot.Position, bot.Height)) > PlacedM && now < bot.FollowFromMs)
                return;
            bot.PlacePending = false;
            bot.FollowFromMs = 0;
            bot.ClearTrack();
        }
        float down = bot.GameZ - there.Z;
        bot.StillTicks = MathF.Abs(down) < StillM ? bot.StillTicks + 1 : 0;
        bot.GameZ = there.Z;
        bot.Track(feet, now);
        bot.Position = new Vector2(feet.X, feet.Y);
        bot.Height = feet.Z;
        Vector3 floor = default;
        bool onMesh = _map.Nav is { } nav && nav.Floor(feet, out bot.Polygon, out floor, across: 0.5f, below: 0.6f, above: 0.6f);
        // In the air: a flight, or going down with nothing just under its feet.
        bool falling = !bot.InAir && bot.Moved.Z < -1.5f && (!onMesh || feet.Z - floor.Z > 0.35f);
        bot.AirMs = bot.InAir || falling ? bot.AirMs + Dt * 1000 : 0;
        if (bot.InAir)
        {
            // Down: it has stopped going up and down, or it keeps to a floor (running on down a slope).
            bot.NearFloorTicks = bot.VZ < 0 && onMesh && MathF.Abs(feet.Z - floor.Z) < 0.3f && MathF.Abs(down) < 0.12f ? bot.NearFloorTicks + 1 : 0;
            if (bot.VZ >= 0 || (bot.StillTicks < LandTicks && bot.NearFloorTicks < LandTicks))
            {
                bot.Polygon = 0;
                // No flight lasts this long: it fell out of the level, or hangs on something.
                if (bot.AirMs > LongestFlightMs && bot.ReturnToLastGood())
                    Log?.Invoke($"{bot.Name}: in the air for {LongestFlightMs / 1000:0} s; put back where it last stood (put back {bot.PutBack})");
                return;
            }
            bot.InAir = false;
            bot.VZ = 0;
            bot.KickTicks = 0;
            bot.AirMs = 0;
            _adapter.OnCorrected(bot, onFloor: true);
        }
        bot.FallSpeed = 0;
        if (onMesh)
            bot.Height = floor.Z;
        else
            bot.Polygon = 0;
    }

    /// <summary>With the mover: a placement has happened when the game shows the body this near it, m.</summary>
    private const float PlacedM = 1f;
    /// <summary>[guess] Longest flight, ms: the highest launch pad's is about 3 s.</summary>
    private const float LongestFlightMs = 6000f;

    /// <summary>
    /// With the mover: a standing bot the game has off the mesh (a roof, a ledge the mesh leaves out, under the map) is
    /// put back where it last stood on it, by a placement the host carries out (MOVE_PLACE): after
    /// <see cref="OffMeshPlaceMs"/>, or <see cref="NothingBelowPlaceMs"/> with no floor at all within 8 m below. A
    /// moment off it is left alone (a crate, a gap the mesh is coarse over).
    /// </summary>
    private void KeepNearMesh(BridgeBot bot)
    {
        if (bot.InAir || _map.Nav is not { } nav)
        {
            bot.OffMeshMs = 0;
            return;
        }
        if (bot.Polygon != 0)
        {
            bot.LastGood = new Vector3(bot.Position, bot.Height);
            bot.LastGoodPolygon = bot.Polygon;
            bot.OffMeshMs = 0;
            return;
        }
        bot.OffMeshMs += Dt * 1000;
        bool nothingBelow = !nav.Floor(new Vector3(bot.Position, bot.Height), out _, out _, across: 1f, below: 8f, above: 0.6f);
        // On its way down to a floor (off a ledge): that is no place it is stuck in.
        if (!nothingBelow && bot.Moved.Z < -1.5f && bot.AirMs < LongestFallMs)
        {
            bot.OffMeshMs = MathF.Min(bot.OffMeshMs, OffMeshPlaceMs / 2);
            return;
        }
        float offMs = bot.OffMeshMs;
        Vector2 off = bot.Position;
        if ((offMs >= OffMeshPlaceMs || (nothingBelow && offMs >= NothingBelowPlaceMs)) && bot.ReturnToLastGood()
            && bot.PutBack % 10 == 1)
            Log?.Invoke($"{bot.Name}: off the mesh at ({off.X:0.0}, {off.Y:0.0}) for {offMs:0} ms" +
                $"{(nothingBelow ? " with no floor below" : "")}; placed back where it last stood (put back {bot.PutBack})");
    }

    /// <summary>With the mover: the game's height changing less than this a tick (m) is standing still [guess].</summary>
    private const float StillM = 0.01f;
    /// <summary>With the mover: ticks still, coming down, that end a flight [guess: 0.1 s].</summary>
    private const int LandTicks = 3;
    /// <summary>With the mover: how long a standing bot may be off the mesh before it is placed back, ms [guess].</summary>
    private const float OffMeshPlaceMs = 800f;
    /// <summary>With the mover: a fall longer than this is put back like any other body off the mesh, ms [guess].</summary>
    private const float LongestFallMs = 2000f;
    /// <summary>With the mover: the same with no floor at all within 8 m below it, ms [guess].</summary>
    private const float NothingBelowPlaceMs = 200f;
    /// <summary>With the mover: longest a placement is asked for, ms, before the bot goes on from where the game has it.</summary>
    public const int PlaceHoldMs = 600;

    /// <summary>
    /// The game put a living bot somewhere it was not sent (pushed out of something, a teleport): the body goes on
    /// from there, keeping its lift (measured at the spawn: the body's own gap, not this spot's), on the floor under
    /// it, or falling to one when there is none close below.
    /// </summary>
    private void Correct(BridgeBot bot, Vector3 there)
    {
        Vector3 feet = there - new Vector3(0, 0, bot.Lift);
        bot.Position = new Vector2(feet.X, feet.Y);
        bot.InAir = false;
        bot.VZ = 0;
        Vector3 floor = default;
        bool onFloor = _map.Nav is { } nav && nav.Floor(feet, out bot.Polygon, out floor, across: 0.5f, below: 0.6f, above: 0.6f);
        if (onFloor)
        {
            bot.Position = new Vector2(floor.X, floor.Y);
            bot.Height = floor.Z;
        }
        else if (_map.Nav is { } nav2 && !nav2.Floor(feet, out _, out _, across: 0.5f, below: 8f, above: 0.05f) && bot.ReturnToLastGood())
        {
            // Pushed somewhere with no floor under it (into a wall, over the level's edge): not followed into the
            // void; it goes back to where it last stood, and its next update moves the game's copy there too.
            bot.Sent = there;
            if (bot.PutBack % 10 == 1)
                Log?.Invoke($"{bot.Name}: the game has it at ({there.X:0.0}, {there.Y:0.0}, {there.Z:0.0}) m with no floor under it; put back where it last stood (put back {bot.PutBack})");
            return;
        }
        else
        {
            // In the air: the adapter may fly it down from here (as a jump comes down).
            bot.Height = feet.Z;
            bot.Polygon = 0;
        }
        bot.FallSpeed = 0;
        _adapter.OnCorrected(bot, onFloor);
        bot.Sent = there;
        if (++bot.Corrections % 20 == 1)
            Log?.Invoke($"{bot.Name}: the game has it at ({there.X:0.0}, {there.Y:0.0}, {there.Z:0.0}) m, not where it was sent; "
                + $"going on from there{(bot.InAir ? ", falling" : "")} (correction {bot.Corrections})");
    }

    /// <summary>
    /// Remembers where a walking bot stands on the mesh; a bot that is neither in a flight nor on the mesh (walking on
    /// the grid, where nothing stops it at a wall or a level's edge: live 2026-12-15, bots in walls and under the map)
    /// goes onto the floor close under it, else back to that spot.
    /// </summary>
    private void KeepOnMesh(BridgeBot bot)
    {
        if (_map.Nav is not { } nav || bot.InAir)
            return;
        if (bot.Polygon != 0)
        {
            bot.LastGood = new Vector3(bot.Position, bot.Height);
            bot.LastGoodPolygon = bot.Polygon;
            return;
        }
        if (nav.Floor(new Vector3(bot.Position, bot.Height), out long polygon, out Vector3 floor, across: 0.75f, below: 1.5f, above: 0.75f))
        {
            bot.Position = new Vector2(floor.X, floor.Y);
            bot.Height = floor.Z;
            bot.Polygon = polygon;
        }
        else if (bot.ReturnToLastGood() && bot.PutBack % 10 == 1)
            Log?.Invoke($"{bot.Name}: off the mesh at ({bot.Position.X:0.0}, {bot.Position.Y:0.0}) with no floor near; put back where it last stood (put back {bot.PutBack})");
    }

    private void Place(BridgeBot bot, Vector3 there, Quaternion rot)
    {
        bot.Alive = true;
        bot.LastGoodPolygon = 0;
        bot.PlacePending = false;
        bot.FollowFromMs = 0;
        bot.OffMeshMs = 0;
        bot.KickTicks = 0;
        bot.SentVelocity = default;
        bot.GameZ = there.Z;
        bot.ClearTrack();
        bot.InMag = -1;
        bot.Reserve = -1;
        bot.InAir = false;
        bot.VZ = 0;
        bot.Position = new Vector2(there.X, there.Y);
        bot.Velocity = default;
        bot.FallSpeed = 0;
        bot.Yaw = _space.Space.BrainYaw(rot);
        bot.Pitch = 0;
        // The game's position is the object's, some way above the feet: the gap to the floor under it, measured here.
        float? rawLift = null;
        if (_map.Nav is { } nav && nav.Floor(there, out bot.Polygon, out Vector3 floor, across: 1f, below: 3f, above: 0.5f))
        {
            bot.Position = new Vector2(floor.X, floor.Y);
            bot.Height = floor.Z;
            rawLift = there.Z - floor.Z;
            bot.Lift = StabilizeLift(_measuredLifts, rawLift.Value);
            bot.LastGood = floor;
            bot.LastGoodPolygon = bot.Polygon;
        }
        else
        {
            bot.Polygon = 0;
            bot.Height = there.Z;
            bot.Lift = 0;
        }
        if (_space.Mover)
        {
            // The mover stands a body with its middle this far over the floor, as the game's own players stand (measured
            // 2026-12-22: 100 cm on six maps' collision); the gap to the mesh's floor is up to 0.3 m off it.
            bot.Lift = _space.MoverHalf;
            bot.Position = new Vector2(there.X, there.Y);
            if (bot.Polygon == 0)
            {
                bot.Height = there.Z - bot.Lift;
                // Spawned off the mesh: the nearest floor is where it goes if it does not get onto it by itself.
                if (_map.Nav is { } wide && wide.Floor(there, out long nearPolygon, out Vector3 near, across: 4f, below: 6f, above: 2f))
                {
                    bot.LastGood = near;
                    bot.LastGoodPolygon = nearPolygon;
                }
            }
        }
        bot.Sent = there;
        _adapter.OnPlaced(bot);
        string rawNote = rawLift is { } rl && MathF.Abs(bot.Lift - rl) > 1e-3f ? $" (raw {rl:0.00} m)" : "";
        Log?.Invoke($"{bot.Name} alive at ({there.X:0.0}, {there.Y:0.0}, {there.Z:0.0}) m, feet {bot.Lift:0.00} m{rawNote} below, polygon {bot.Polygon}");
    }

    /// <summary>
    /// Stabilizes a spawn's measured height-to-floor against recent spawn lifts in this match so ±0.20 m
    /// navmesh voxel quantization at an uneven spawn does not leave a bot floating or sunk in the floor.
    /// </summary>
    public static float StabilizeLift(List<float> samples, float rawLift)
    {
        if (rawLift is >= 0.3f and <= 1.5f)
        {
            if (samples.Count >= 64)
                samples.RemoveAt(0);
            samples.Add(rawLift);
        }
        if (samples.Count < 3)
            return rawLift;
        float[] sorted = [.. samples];
        Array.Sort(sorted);
        float median = sorted[sorted.Length / 2];
        return Math.Clamp(rawLift, median - 0.08f, median + 0.08f);
    }

    private void Turn(BridgeBot bot) => _motor.StepLook(ref bot.Yaw, ref bot.Pitch, bot.LookX, bot.LookY, Dt);

    private void Walk(BridgeBot bot)
    {
        bot.Prone = (bot.Held & _bitProne) != 0 && !bot.InAir;
        bot.Crouched = (bot.Held & _bitCrouch) != 0 && !bot.Prone && !bot.InAir;
        bot.Aiming = (bot.Held & _bitAim) != 0;
        Vector2 wanted = _motor.ComputeWantedVelocity(
            bot.MoveX, bot.MoveY, bot.Yaw,
            (bot.Held & _bitSprint) != 0,
            bot.Crouched, bot.Prone, bot.Aiming,
            out bot.Sprinting);
        wanted *= bot.Sprinting ? bot.SprintPace : bot.RunPace;
        // A flight under way (the adapter's: a jump, a launch).
        if (bot.InAir && _adapter.Traverse(bot, wanted, bot.Position))
            return;
        bot.Velocity = _motor.StepVelocity(bot.Velocity, wanted, Dt);
        Vector2 target = bot.Position + bot.Velocity * Dt;
        if (_map.Nav is { } nav && bot.Polygon != 0)
        {
            // A flight starting here (the adapter's jump links).
            if (bot.DropTo is null && _adapter.Traverse(bot, wanted, target))
                return;
            Vector2 was = bot.Position;
            _motor.WalkOnMesh(nav, ref bot.Position, ref bot.Velocity, ref bot.Height, ref bot.FallSpeed, ref bot.Polygon, target, Dt);
            // A body a little off the mesh is snapped onto it, and the motor takes that as its speed (up to 0.5 m in a tick):
            // a launch pad under it then kept a share of that and threw it out of the level at 26 m/s (offline 2026-12-22).
            float top = _profile.Move.SprintMS * MathF.Max(1f, bot.SprintPace) * 1.05f;
            if (_space.Mover && bot.Velocity.Length() > top)
                bot.Velocity *= top / bot.Velocity.Length();
            // The motor took a drop link: with the mover the body walks off the edge itself, and the host drops it.
            if (_space.Mover && bot.DropTo is null && Vector2.Distance(bot.Position, was) > Vector2.Distance(target, was) + 0.15f)
            {
                bot.DropTo = new Vector3(bot.Position, bot.Height);
                bot.DropFrom = new Vector3(was, bot.GameZ - bot.Lift);
                bot.DropSinceMs = _clock.ElapsedMilliseconds;
                bot.Position = was;
            }
            _adapter.AfterWalk(bot);
            return;
        }
        if (_space.Mover)
        {
            // Off the mesh: KeepInside leads it back, or the host drops it; the grid knows no walls or floors up here.
            bot.Position = target;
            return;
        }
        _motor.WalkOnGrid(_map, ref bot.Position, ref bot.Velocity, ref bot.Height, ref bot.FallSpeed, target, Dt);
    }

    /// <summary>How far above its feet a body's position is, as the bots standing now show; 0 while none does.</summary>
    private float LiftOfBots() => _bots.FirstOrDefault(b => b.Lift > 0)?.Lift ?? 0;

    private Vector3 BrainPositionOf(PlayerRecord p)
    {
        BridgeBot? bot = p.IsSeat ? _bots.Find(b => b.Seat == p.Client) : null;
        if (bot is { Alive: true } && p.Id == bot.Entity)
            return new Vector3(bot.Position, bot.Height);
        float lift = LiftOfBots();
        Vector3 at = _space.ToBrain(p.Pos);
        return new Vector3(at.X, at.Y, at.Z - lift);
    }

    private void SynthesizeEvents(long now)
    {
        if (_world.Length == 0)
            return;
        _recentShots.RemoveAll(s => now - s.Ms > 500);
        float eyeOffset = _space.EyeAbove(LiftOfBots());

        // Pass 1: explicit human firing/ammo-drop shot events.
        foreach (PlayerRecord p in _world)
        {
            if (p.IsSeat || p.State != _space.AliveState)
                continue;
            bool known = _prevEntities.TryGetValue(p.Id, out EntitySnapshot prev);
            bool fired = p.Firing != 0
                || (known && prev.Alive && p.Weapon == prev.Weapon && prev.Ammo > 0 && p.Ammo < prev.Ammo)
                // World field "fired_at": the game's own time of the player's last shot moved on since the last frame.
                || (known && p.FiredAt > prev.FiredAt);
            if (!fired)
                continue;
            Vector3 pos = BrainPositionOf(p);
            Vector3 eye = pos + new Vector3(0, 0, eyeOffset);
            float yaw = _space.Space.BrainYaw(p.Rot), pitch = _space.PitchOf(p), flat = MathF.Cos(pitch);
            Vector3 aim = new(MathF.Cos(yaw) * flat, MathF.Sin(yaw) * flat, MathF.Sin(pitch));
            _events.Add(new EventRecord { Kind = EventKind.Shot, A = p.Id, X = eye.X, Y = eye.Y, Z = eye.Z });
            _recentShots.Add(new ShooterRay(p.Id, p.Team, eye, aim, now));
            int heard = _humanShots[p.Id] = _humanShots.GetValueOrDefault(p.Id) + 1;
            if (heard == 1 || heard % 25 == 0)
                Log?.Invoke($"person 0x{p.Id:x8} (team {p.Team}) fired at ({eye.X:F1}, {eye.Y:F1}, {eye.Z:F1}): shot event {heard}"
                    + (p.FiredAt > 0 ? $", game time {p.FiredAt:F2}" : ""));
        }

        // Pass 2: health drops -> Damage, alive -> dead transitions -> Death.
        HashSet<uint> present = [];
        foreach (PlayerRecord p in _world)
        {
            present.Add(p.Id);
            bool alive = p.State == _space.AliveState;
            Vector3 pos = BrainPositionOf(p);
            float yaw = _space.Space.BrainYaw(p.Rot), pitch = _space.PitchOf(p);
            if (_prevEntities.TryGetValue(p.Id, out EntitySnapshot prev) && prev.Alive)
            {
                float currentHp = alive ? p.Hp : MathF.Max(p.Hp, 0);
                float hpDrop = prev.Hp - currentHp;
                if (!alive && hpDrop <= 0 && prev.Hp > 0)
                    hpDrop = prev.Hp;
                if (hpDrop > 0.01f)
                {
                    uint attackerId = InferAttacker(in p, pos, now, out Vector3 toward);
                    _events.Add(new EventRecord
                    {
                        Kind = EventKind.Damage,
                        A = p.Id,
                        B = attackerId,
                        X = toward.X,
                        Y = toward.Y,
                        Z = toward.Z,
                        Value = hpDrop,
                    });
                    if (attackerId != 0)
                        _lastDamagedBy[p.Id] = (attackerId, now);
                }
                if (!alive)
                {
                    uint killerId = _lastDamagedBy.TryGetValue(p.Id, out var lastHit) && now - lastHit.Ms <= 3000 ? lastHit.AttackerId : 0;
                    _events.Add(new EventRecord
                    {
                        Kind = EventKind.Death,
                        A = p.Id,
                        B = killerId,
                        C = _adapter.HeldItem(p),
                        X = pos.X,
                        Y = pos.Y,
                        Z = pos.Z,
                    });
                    if (_race is not null)
                        _events.AddRange(_race.Died(p.Team, _teams.Ids));
                    _lastDamagedBy.Remove(p.Id);
                    _humanVelocity.Remove(p.Id);
                }
            }
            _prevEntities[p.Id] = new EntitySnapshot(alive, p.Hp, p.HpMax, pos, yaw, pitch, p.Team, p.Weapon, p.Ammo, p.FiredAt);
        }
        foreach (uint gone in _prevEntities.Keys.Where(id => !present.Contains(id)).ToList())
            _prevEntities.Remove(gone);
    }

    private uint InferAttacker(in PlayerRecord victim, Vector3 victimPos, long now, out Vector3 toward)
    {
        toward = default;
        uint bestId = 0;
        Vector3 bestOrigin = default;
        float bestScore = float.MinValue;
        Vector3 victimCenter = victimPos + new Vector3(0, 0, 0.9f);
        foreach (ShooterRay shot in _recentShots)
        {
            if (shot.Team == victim.Team || shot.EntityId == victim.Id || now - shot.Ms > 500)
                continue;
            Vector3 toVictim = victimCenter - shot.Origin;
            float dist = toVictim.Length();
            if (dist < 0.05f || dist > 120f)
                continue;
            float dot = Vector3.Dot(shot.Dir, toVictim / dist);
            if (dot > 0.75f && dot > bestScore)
            {
                bestScore = dot;
                bestId = shot.EntityId;
                bestOrigin = shot.Origin;
            }
        }
        if (bestId == 0)
        {
            // [guess] Fallback when the world snapshot has no explicit firing/ammo field: an alive enemy facing the victim within 80 m.
            float eyeOffset = _space.EyeAbove(LiftOfBots());
            foreach (PlayerRecord other in _world)
            {
                if (other.Id == victim.Id || other.Team == victim.Team || other.State != _space.AliveState)
                    continue;
                Vector3 otherPos = BrainPositionOf(other);
                Vector3 otherEye = otherPos + new Vector3(0, 0, eyeOffset);
                Vector3 toVictim = victimCenter - otherEye;
                float dist = toVictim.Length();
                if (dist < 0.05f || dist > 80f)
                    continue;
                float yaw = _space.Space.BrainYaw(other.Rot), pitch = _space.PitchOf(other), flat = MathF.Cos(pitch);
                Vector3 aim = new(MathF.Cos(yaw) * flat, MathF.Sin(yaw) * flat, MathF.Sin(pitch));
                float dot = Vector3.Dot(aim, toVictim / dist);
                if (dot > 0.85f && dot > bestScore)
                {
                    bestScore = dot;
                    bestId = other.Id;
                    bestOrigin = otherEye;
                }
            }
            if (bestId != 0 && !_recentShots.Any(s => s.EntityId == bestId && now - s.Ms <= 100))
            {
                Vector3 aimDir = Vector3.Normalize(victimCenter - bestOrigin);
                _events.Add(new EventRecord { Kind = EventKind.Shot, A = bestId, X = bestOrigin.X, Y = bestOrigin.Y, Z = bestOrigin.Z });
                _recentShots.Add(new ShooterRay(bestId, (byte)(victim.Team == 0 ? 1 : 0), bestOrigin, aimDir, now));
            }
        }
        if (bestId != 0)
        {
            Vector3 d = bestOrigin - victimPos;
            d.Z = 0;
            if (d.LengthSquared() > 1e-6f)
                toward = Vector3.Normalize(d);
        }
        return bestId;
    }

    /// <summary>
    /// A person: a client with a network connection. A dead bot's body loses its client once the bot has a new one, and
    /// then looks like neither: the brain was told of a person lying there, watching (2026-12-22).
    /// </summary>
    private bool IsPerson(in PlayerRecord p)
    {
        if (p.IsSeat)
            _seatBodies.Add(p.Id);
        else if (p.Net != 0)
            _seatBodies.Remove(p.Id); // a record's id is its address: used again for a person
        return !p.IsSeat && !_seatBodies.Contains(p.Id) && (p.Net != 0 || p.State == _space.AliveState);
    }

    /// <summary>Player records that were a seat's at some time this match.</summary>
    private readonly HashSet<uint> _seatBodies = [];

    private void Fill(ObserveFrame frame, long now)
    {
        if (frame.Entities.Length < _world.Length)
            frame.Entities = new EntityRecord[_world.Length * 2];
        if (frame.Observers.Length < _world.Length)
            frame.Observers = new ObserverRecord[_world.Length * 2];
        frame.Tick = _tick;
        frame.TimeMs = (uint)now;
        frame.EntityCount = frame.AgentCount = frame.ObserverCount = 0;
        foreach (PlayerRecord p in _world)
        {
            bool alive = p.State == _space.AliveState;
            EntityRecord e = new()
            {
                Id = p.Id,
                Kind = EntityKind.Player,
                Team = p.Team,
                HeldItem = _adapter.HeldItem(p),
                Seat = 255,
                Flags = alive ? EntityFlags.Alive : EntityFlags.None,
                Health = (byte)Math.Clamp(p.HpMax > 0 ? p.Hp / p.HpMax * 254 : 0, 0, 254),
            };
            BridgeBot? bot = p.IsSeat ? _bots.Find(b => b.Seat == p.Client) : null;
            // Only the bot's current body is the agent; an old dead body of the same seat is an ordinary entity.
            if (bot is { Alive: true } && p.Id == bot.Entity)
            {
                e.X = bot.Position.X;
                e.Y = bot.Position.Y;
                e.Z = bot.Height;
                e.Vx = bot.Velocity.X;
                e.Vy = bot.Velocity.Y;
                e.Yaw = bot.Yaw;
                e.Pitch = bot.Pitch;
                if (bot.Sprinting)
                    e.Flags |= EntityFlags.Sprinting;
                if (bot.Prone)
                    e.Flags |= EntityFlags.Prone;
                else if (bot.Crouched)
                    e.Flags |= EntityFlags.Crouched;
                if (bot.Aiming)
                    e.Flags |= EntityFlags.Aiming;
                frame.Agents[frame.AgentCount++] = new AgentRecord
                {
                    Slot = (ushort)bot.Slot,
                    Entity = p.Id,
                    ControlMode = ControlMode.FootShooter,
                    AmmoInMag = (ushort)Math.Max(bot.InMag, 0),
                    AmmoReserve = (ushort)(bot.Reserve >= 0 ? bot.Reserve : 999),
                };
            }
            else
            {
                Vector3 at = _space.ToBrain(p.Pos);
                // Feet: the record is the object's position; a person's is taken as a bot's measured lift, if any.
                float lift = LiftOfBots();
                e.X = at.X;
                e.Y = at.Y;
                e.Z = at.Z - lift;
                e.Yaw = _space.Space.BrainYaw(p.Rot);
                e.Pitch = _space.PitchOf(p);
                // A person's stance, where the game reports it and the adapter declares the verb.
                if (alive && _bitCrouch != 0 && p.Crouched != 0)
                    e.Flags |= EntityFlags.Crouched;
                if (IsPerson(p))
                {
                    e.Flags |= EntityFlags.Human;
                    Vector2 velocity = _humanVelocity.Update(p.Id, at, now, alive);
                    e.Vx = velocity.X;
                    e.Vy = velocity.Y;
                    frame.Observers[frame.ObserverCount++] = new ObserverRecord
                    {
                        Entity = p.Id, X = at.X, Y = at.Y, Z = at.Z, Yaw = e.Yaw, Pitch = e.Pitch, Fov = 1.4f,
                    };
                }
            }
            frame.Entities[frame.EntityCount++] = e;
        }
        _adapter.FillEntities(frame);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _stop = true;
        _relay.PeekReplied -= OnPeek;
        List<uint> seatsToClose = [];
        lock (_gate)
        {
            foreach (BridgeBot bot in _bots)
            {
                if (bot.Seat != 0)
                {
                    seatsToClose.Add(bot.Seat);
                    bot.Seat = 0;
                    _adapter.OnSeatClosed(bot);
                }
            }
        }
        foreach (uint seat in seatsToClose)
        {
            try
            {
                _relay.SeatClose(seat);
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
            {
            }
        }
        try
        {
            _attach?.SendBye();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
        _attach?.Dispose();
        if (_tickThread is { } tick && Thread.CurrentThread != tick)
            tick.Join(2000);
    }
}

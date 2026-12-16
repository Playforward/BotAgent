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
    private readonly Dictionary<uint, (uint AttackerId, long Ms)> _lastDamagedBy = [];
    private readonly List<EventRecord> _events = [];
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

    private readonly record struct EntitySnapshot(bool Alive, float Hp, float HpMax, Vector3 BrainPos, float Yaw, float Pitch, byte Team, uint Weapon, uint Ammo);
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
    /// <summary>[guess] How far back the game's copy of a bot may trail what was sent (32 positions kept, about 1 s at 30 Hz).</summary>
    private const int SentHistoryMs = 700;

    public Match(GameSpace space, Profile profile, GridMap map, IRelay relay, int bots, IGameAdapter adapter)
    {
        _space = space;
        _profile = profile;
        _map = map;
        _relay = relay;
        _botCount = bots;
        _adapter = adapter;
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
            attach.SendObjectives(new ObjectivesMessage());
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
        }
        attach.SendSeats(new SeatsMessage { Slots = wanted });
        attach.SendObjectives(new ObjectivesMessage());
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

    internal Manifest Manifest()
    {
        Manifest manifest = new()
        {
            Title = _profile.Game,
            Build = "bridge",
            BodyKind = "server_side",
            TickHz = TickHz,
            Truth = "full",
            LookOutput = "stick",
            ControlModes = { ["foot_shooter"] = new ControlModeSpec { Actions = [.. _adapter.Actions], Look = _profile.Look, Move = _profile.Move } },
            Teams = _teams,
            Items = [.. _profile.Guns.Select(g => g.Item)],
            Objectives = ["score_race"],
            Map = new MapRef { Id = _map.Id, Hash = _map.Hash() },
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
    /// The world record of a seat's player: the alive one. A player who died stays in the game's player list as a
    /// dead body (state 2, its own id) while the game makes it a new player object on respawn (NOTES 2026-12-07), so a
    /// seat can have several records; the first was often the dead body, and the bot stood still on its new body
    /// while the brain steered it (live 2026-12-09, Crime Alley: 57% of alive time stuck, T-pose after a respawn).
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
            Vector3 there = _space.ToBrain(p.Pos);
            // Newly alive, or put somewhere else by the game (a respawn): start from where the game has it. The
            // game's copy trails what was sent by some frames, which after a jump or a launch is metres: a position
            // the bot was sent at in the last SentHistoryMs is that lag, not a move by the game (live 2026-12-10:
            // bots ping-ponged between stale positions and, re-measuring the lift each time, floated up to 3.5 m).
            if (!bot.Alive)
                Place(bot, there, p.Rot);
            else if (!bot.WasSentNear(there, 2f, _clock.ElapsedMilliseconds - SentHistoryMs))
                Correct(bot, there);
            Turn(bot);
            Walk(bot);
            KeepOnMesh(bot);
            Vector3 game = _space.ToGame(bot.Position, bot.Height + bot.Lift);
            Quaternion q = _space.Space.GameRotation(bot.Yaw);
            bot.Sent = _space.ToBrain(game);
            bot.Remember(bot.Sent, _clock.ElapsedMilliseconds);
            if (!_adapter.EncodeMovement(bot, game, q))
                moves.Add(new SeatMove(bot.Seat, game.X, game.Y, game.Z, q.X, q.Y, q.Z, q.W));
            _adapter.EncodeActions(bot, p, game);
        }
    }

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
            bot.Height = floor.Z;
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
        if (_map.Nav is { } nav && nav.Floor(there, out bot.Polygon, out Vector3 floor, across: 1f, below: 3f, above: 0.5f))
        {
            bot.Height = floor.Z;
            bot.Lift = there.Z - floor.Z;
        }
        else
        {
            bot.Polygon = 0;
            bot.Height = there.Z;
            bot.Lift = 0;
        }
        bot.Sent = there;
        _adapter.OnPlaced(bot);
        Log?.Invoke($"{bot.Name} alive at ({there.X:0.0}, {there.Y:0.0}, {there.Z:0.0}) m, feet {bot.Lift:0.00} m below, polygon {bot.Polygon}");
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
        // A flight under way (the adapter's: a jump, a launch).
        if (bot.InAir && _adapter.Traverse(bot, wanted, bot.Position))
            return;
        bot.Velocity = _motor.StepVelocity(bot.Velocity, wanted, Dt);
        Vector2 target = bot.Position + bot.Velocity * Dt;
        if (_map.Nav is { } nav && bot.Polygon != 0)
        {
            // A flight starting here (the adapter's jump links).
            if (_adapter.Traverse(bot, wanted, target))
                return;
            _motor.WalkOnMesh(nav, ref bot.Position, ref bot.Velocity, ref bot.Height, ref bot.FallSpeed, ref bot.Polygon, target, Dt);
            _adapter.AfterWalk(bot);
            return;
        }
        _motor.WalkOnGrid(_map, ref bot.Position, ref bot.Velocity, ref bot.Height, ref bot.FallSpeed, target, Dt);
    }

    private Vector3 BrainPositionOf(PlayerRecord p)
    {
        BridgeBot? bot = p.IsSeat ? _bots.Find(b => b.Seat == p.Client) : null;
        if (bot is { Alive: true } && p.Id == bot.Entity)
            return new Vector3(bot.Position, bot.Height);
        float lift = _bots.FirstOrDefault(b => b.Lift > 0)?.Lift ?? 0;
        Vector3 at = _space.ToBrain(p.Pos);
        return new Vector3(at.X, at.Y, at.Z - lift);
    }

    private void SynthesizeEvents(long now)
    {
        if (_world.Length == 0)
            return;
        _recentShots.RemoveAll(s => now - s.Ms > 500);
        float eyeOffset = _space.EyeHeight / _space.UnitsPerMetre;

        // Pass 1: explicit human firing/ammo-drop shot events.
        foreach (PlayerRecord p in _world)
        {
            if (p.IsSeat || p.State != _space.AliveState)
                continue;
            bool fired = p.Firing != 0
                || (_prevEntities.TryGetValue(p.Id, out EntitySnapshot prev) && prev.Alive && p.Weapon == prev.Weapon && prev.Ammo > 0 && p.Ammo < prev.Ammo);
            if (!fired)
                continue;
            Vector3 pos = BrainPositionOf(p);
            Vector3 eye = pos + new Vector3(0, 0, eyeOffset);
            float yaw = _space.Space.BrainYaw(p.Rot), pitch = _space.Space.BrainPitch(p.Rot), flat = MathF.Cos(pitch);
            Vector3 aim = new(MathF.Cos(yaw) * flat, MathF.Sin(yaw) * flat, MathF.Sin(pitch));
            _events.Add(new EventRecord { Kind = EventKind.Shot, A = p.Id, X = eye.X, Y = eye.Y, Z = eye.Z });
            _recentShots.Add(new ShooterRay(p.Id, p.Team, eye, aim, now));
        }

        // Pass 2: health drops -> Damage, alive -> dead transitions -> Death.
        HashSet<uint> present = [];
        foreach (PlayerRecord p in _world)
        {
            present.Add(p.Id);
            bool alive = p.State == _space.AliveState;
            Vector3 pos = BrainPositionOf(p);
            float yaw = _space.Space.BrainYaw(p.Rot), pitch = _space.Space.BrainPitch(p.Rot);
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
                    _lastDamagedBy.Remove(p.Id);
                    _humanVelocity.Remove(p.Id);
                }
            }
            _prevEntities[p.Id] = new EntitySnapshot(alive, p.Hp, p.HpMax, pos, yaw, pitch, p.Team, p.Weapon, p.Ammo);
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
            float eyeOffset = _space.EyeHeight / _space.UnitsPerMetre;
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
                float yaw = _space.Space.BrainYaw(other.Rot), pitch = _space.Space.BrainPitch(other.Rot), flat = MathF.Cos(pitch);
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
                float lift = _bots.FirstOrDefault(b => b.Lift > 0)?.Lift ?? 0;
                e.X = at.X;
                e.Y = at.Y;
                e.Z = at.Z - lift;
                e.Yaw = _space.Space.BrainYaw(p.Rot);
                // [guess] A game's object rotation may be yaw-only (pitch then reads 0); BrainPitch extracts pitch if present.
                e.Pitch = _space.Space.BrainPitch(p.Rot);
                // A person's stance, where the game reports it and the adapter declares the verb.
                if (alive && _bitCrouch != 0 && p.Crouched != 0)
                    e.Flags |= EntityFlags.Crouched;
                if (!p.IsSeat)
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

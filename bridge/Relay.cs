using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace BotAgent.Bridge;

/// <summary>Relay protocol message types (docs/RELAY-PROTOCOL.md).</summary>
public enum RelayType : ushort
{
    Heartbeat = 1,
    World = 2,
    Peek = 3,
    PeekReply = 4,
    SeatOpen = 5,
    SeatClose = 6,
    SeatReply = 7,
    SeatMoves = 8,
    SeatMessage = 9,
    Log = 10,
    SeatBatch = 11,
    Ack = 12,
}

/// <summary>A seat message to send this tick; a reliable one is resent until the agent acks it, in order per seat.</summary>
public readonly record struct OutMessage(uint Seat, SeatMessage Message, bool Reliable = false);

/// <summary>What the relay has sent since it started (for the bridge's health line).</summary>
public sealed class RelayStats
{
    public long Packets, Batches, Messages, Reliable, Retries, Acks, GaveUp, CloseRetries;
}

/// <summary>One of the game's own error reports, caught by the agent's log hooks (game.json "log" hooks).</summary>
public readonly record struct GameLog(byte Source, uint Caller, uint Frame, string Text);

/// <summary>A seat reply from the agent.</summary>
public readonly record struct SeatReply(uint Request, uint Seat, ushort Status, RelayType Op, byte State, uint Detail);

/// <summary>One bot move: the seat, the position and the rotation quaternion, in game space.</summary>
public readonly record struct SeatMove(uint Seat, float X, float Y, float Z, float Qx, float Qy, float Qz, float Qw);

/// <summary>Bridge-to-agent relay transport abstraction for testing and live play.</summary>
public interface IRelay
{
    uint SeatOpen(string name, byte team);
    uint SeatClose(uint seat);
    void SeatMoves(IReadOnlyList<SeatMove> moves);
    /// <summary>This tick's seat messages: packed into as few batches as fit the agent's buffer.</summary>
    void SendSeatMessages(IReadOnlyList<OutMessage> messages);
    /// <summary>Asks the agent for guest memory (relay type 3); the reply comes as <see cref="PeekReplied"/>. Only
    /// addresses in the game's own data, or pointers just read from it: an unmapped one crashes the game.</summary>
    void Peek(uint addr, ushort len);
    /// <summary>A peek's reply: address, status (0 ok), bytes.</summary>
    event Action<uint, ushort, byte[]>? PeekReplied;
}

/// <summary>
/// The PC end of the relay protocol: one UDP socket the agent sends to, and a local control socket for the
/// tools (peek.py, seat.py, walk.py) that tools/probe.py used to serve. Big-endian, header 'BAGT' v2.
/// <para>Version 2 (2026-12-10): a tick's seat messages go out packed into batches (type 11) that fit the agent's
/// 1024-byte buffer, so 32 bots take a few packets of the 24 the agent reads a frame, not one each. A reliable
/// message (a loadout, a weapon change, a reload) asks for an ack (type 12) and is resent every
/// <see cref="ResendMs"/> until acked, up to <see cref="ResendTries"/> times; only the oldest unacked one per seat
/// is out at a time, so they arrive in order, and the agent runs a repeat only once. Movement is never held back
/// behind them. A seat close is resent until the agent replies.</para>
/// </summary>
public sealed class Relay : IRelay, IDisposable
{
    public const uint Magic = 0x42414754; // 'BAGT'
    public const ushort Version = 2;
    public const int SeatNameMax = 32;
    /// <summary>The agent reads one packet into a 1024-byte buffer (runtime/agent.h, rx).</summary>
    public const int AgentRxMax = 1024;
    public const int MoveHeader = 16, MoveRecord = 32;
    /// <summary>A batch's header (relay header, u16 count, u16 0), and each entry's (u16 length, u16 0, request, seat, u16 ops, u16 flags).</summary>
    public const int BatchHeader = 16, EntryHeader = 16;
    public const ushort FlagReliable = 1;
    public const int ResendMs = 100, ResendTries = 10;

    private readonly UdpClient _socket;
    private readonly UdpClient _control;
    private readonly object _sendGate = new();
    private uint _seq;
    private uint _request;
    private SocketAddress? _agentAddress;
    /// <summary>The batch being filled, reused for every packet (no allocation per tick).</summary>
    private readonly byte[] _packet = new byte[AgentRxMax];
    private int _packetLength, _packetCount;
    private readonly byte[] _scratch = new byte[AgentRxMax];
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private Timer? _resendTimer;
    private bool _versionWarned;

    private sealed class Pending(uint request, uint seat, byte[] ops, int count)
    {
        public readonly uint Request = request, Seat = seat;
        public readonly byte[] Ops = ops;
        public readonly int Count = count;
        public long LastMs = -1;
        public int Tries;
    }

    /// <summary>Reliable messages not yet acked, oldest first, by seat.</summary>
    private readonly Dictionary<uint, Queue<Pending>> _reliable = [];
    /// <summary>Seat closes not yet answered: request → (packet, last sent, tries).</summary>
    private readonly Dictionary<uint, (byte[] Packet, long LastMs, int Tries)> _closes = [];

    public RelayStats Stats { get; } = new();
    private readonly Dictionary<uint, IPEndPoint> _peekClients = [];
    private readonly Dictionary<uint, IPEndPoint> _seatClients = [];

    public IPEndPoint? Agent { get; private set; }

    /// <summary>The UDP port the relay listens on (the agent's packets come here).</summary>
    public int Port => ((IPEndPoint)_socket.Client.LocalEndPoint!).Port;

    public event Action<uint, ReadOnlyMemory<byte>, int, int>? World; // frame, records, count, record size
    public event Action<uint, uint, uint>? Heartbeat; // frame, context, socket error
    public event Action<SeatReply>? SeatReplied;
    public event Action<IReadOnlyList<GameLog>, int>? GameLogs; // reports, and how many the agent dropped
    public event Action<string>? Log;
    public event Action<uint, ushort, byte[]>? PeekReplied;

    public Relay(int port, int controlPort)
    {
        _socket = new UdpClient(new IPEndPoint(IPAddress.Any, port));
        _control = new UdpClient(new IPEndPoint(IPAddress.Loopback, controlPort));
    }

    public void Start()
    {
        new Thread(ReceiveLoop) { IsBackground = true, Name = "relay" }.Start();
        new Thread(ControlLoop) { IsBackground = true, Name = "relay-control" }.Start();
        _resendTimer = new Timer(_ => Resend(), null, ResendMs / 2, ResendMs / 2);
    }

    public void Peek(uint addr, ushort len)
    {
        if (Agent is null)
            return;
        Send(RelayType.Peek, 20, (b, _) =>
        {
            BinaryPrimitives.WriteUInt32BigEndian(b[12..], addr);
            BinaryPrimitives.WriteUInt16BigEndian(b[16..], len);
        });
    }

    /// <summary>Points the relay at an agent before it has heard one (tests and tools).</summary>
    public void SetAgent(IPEndPoint agent)
    {
        lock (_sendGate)
        {
            Agent = agent;
            _agentAddress = agent.Serialize();
        }
    }

    private static void Header(Span<byte> b, RelayType type, uint seq)
    {
        BinaryPrimitives.WriteUInt32BigEndian(b, Magic);
        BinaryPrimitives.WriteUInt16BigEndian(b[4..], Version);
        BinaryPrimitives.WriteUInt16BigEndian(b[6..], (ushort)type);
        BinaryPrimitives.WriteUInt32BigEndian(b[8..], seq);
    }

    private uint Send(RelayType type, int length, Action<Span<byte>, uint> fill)
    {
        lock (_sendGate)
        {
            if (_agentAddress is null)
                return uint.MaxValue;
            Span<byte> b = _scratch.AsSpan(0, length);
            b.Clear();
            uint seq = _seq++;
            Header(b, type, seq);
            fill(b, seq);
            if (type == RelayType.SeatClose)
                _closes[seq] = (b.ToArray(), _clock.ElapsedMilliseconds, 1);
            SendRaw(b);
            return seq;
        }
    }

    /// <summary>Sends a finished packet (under _sendGate).</summary>
    private void SendRaw(ReadOnlySpan<byte> packet)
    {
        try
        {
            _socket.Client.SendTo(packet, SocketFlags.None, _agentAddress!);
            Stats.Packets++;
        }
        catch (SocketException)
        {
        }
    }

    /// <summary>Asks the agent for a seat; the request id is returned (uint.MaxValue with no agent yet). Team 255 = the smaller team.</summary>
    public uint SeatOpen(string name, byte team)
    {
        return Send(RelayType.SeatOpen, 20 + SeatNameMax, (b, seq) =>
        {
            BinaryPrimitives.WriteUInt32BigEndian(b[12..], seq);
            b[16] = team;
            byte[] n = Encoding.Latin1.GetBytes(name);
            n.AsSpan(0, Math.Min(n.Length, SeatNameMax - 1)).CopyTo(b[20..]);
        });
    }

    public uint SeatClose(uint seat)
    {
        lock (_sendGate)
            _reliable.Remove(seat);
        return SendClose(seat);
    }

    private uint SendClose(uint seat) => Send(RelayType.SeatClose, 20, (b, seq) =>
    {
        BinaryPrimitives.WriteUInt32BigEndian(b[12..], seq);
        BinaryPrimitives.WriteUInt32BigEndian(b[16..], seat);
    });

    /// <summary>Sends moves, as many messages as the agent's receive buffer needs.</summary>
    public void SeatMoves(IReadOnlyList<SeatMove> moves)
    {
        int perMessage = (AgentRxMax - MoveHeader) / MoveRecord;
        for (int start = 0; start < moves.Count; start += perMessage)
        {
            int n = Math.Min(perMessage, moves.Count - start);
            int first = start;
            Send(RelayType.SeatMoves, MoveHeader + n * MoveRecord, (b, _) =>
            {
                BinaryPrimitives.WriteUInt16BigEndian(b[12..], (ushort)n);
                for (int i = 0; i < n; i++)
                {
                    SeatMove m = moves[first + i];
                    Span<byte> r = b[(MoveHeader + i * MoveRecord)..];
                    BinaryPrimitives.WriteUInt32BigEndian(r, m.Seat);
                    BinaryPrimitives.WriteSingleBigEndian(r[4..], m.X);
                    BinaryPrimitives.WriteSingleBigEndian(r[8..], m.Y);
                    BinaryPrimitives.WriteSingleBigEndian(r[12..], m.Z);
                    BinaryPrimitives.WriteSingleBigEndian(r[16..], m.Qx);
                    BinaryPrimitives.WriteSingleBigEndian(r[20..], m.Qy);
                    BinaryPrimitives.WriteSingleBigEndian(r[24..], m.Qz);
                    BinaryPrimitives.WriteSingleBigEndian(r[28..], m.Qw);
                }
            });
        }
    }

    /// <summary>
    /// This tick's seat messages, packed into batches (type 11): the unreliable ones now, the reliable ones queued
    /// per seat and sent (with any resends due) in the same packets. The agent answers a failure with a seat reply
    /// carrying the message's request id.
    /// </summary>
    public void SendSeatMessages(IReadOnlyList<OutMessage> messages)
    {
        lock (_sendGate)
        {
            if (_agentAddress is null)
                return;
            for (int i = 0; i < messages.Count; i++) // by index: no enumerator to allocate each tick
            {
                OutMessage m = messages[i];
                if (BatchHeader + EntryHeader + m.Message.Size > AgentRxMax)
                    throw new InvalidOperationException($"seat message of {EntryHeader + m.Message.Size} bytes is over the agent's {AgentRxMax}");
                if (m.Reliable)
                {
                    if (!_reliable.TryGetValue(m.Seat, out Queue<Pending>? queue))
                        _reliable[m.Seat] = queue = new Queue<Pending>();
                    queue.Enqueue(new Pending(NextRequest(), m.Seat, m.Message.Ops.ToArray(), m.Message.Count));
                    Stats.Reliable++;
                }
                else
                    Add(NextRequest(), m.Seat, m.Message.Ops, m.Message.Count, 0);
            }
            AddReliableDue();
            Flush();
        }
    }

    private uint NextRequest() => ++_request == 0 ? ++_request : _request;

    /// <summary>The oldest unacked reliable message of each seat, when it was never sent or its resend is due.</summary>
    private void AddReliableDue()
    {
        long now = _clock.ElapsedMilliseconds;
        List<uint>? empty = null;
        foreach ((uint seat, Queue<Pending> queue) in _reliable)
        {
            if (!queue.TryPeek(out Pending? head))
            {
                (empty ??= []).Add(seat);
                continue;
            }
            if (head.LastMs >= 0 && now - head.LastMs < ResendMs)
                continue;
            if (head.Tries >= ResendTries)
            {
                queue.Dequeue();
                Stats.GaveUp++;
                Log?.Invoke($"seat 0x{seat:x8}: reliable message {head.Request} not acked after {ResendTries} tries; dropped");
                continue;
            }
            if (head.Tries > 0)
                Stats.Retries++;
            head.Tries++;
            head.LastMs = now;
            Add(head.Request, head.Seat, head.Ops, head.Count, FlagReliable);
        }
        if (empty is not null)
            foreach (uint seat in empty)
                _reliable.Remove(seat);
    }

    /// <summary>Puts one entry in the batch being filled, sending it first if the entry does not fit.</summary>
    private void Add(uint request, uint seat, ReadOnlySpan<byte> ops, int count, ushort flags)
    {
        int body = 12 + ops.Length, entry = 4 + ((body + 3) & ~3);
        if (_packetLength + entry > AgentRxMax)
            Flush();
        if (_packetLength == 0)
            _packetLength = BatchHeader;
        Span<byte> e = _packet.AsSpan(_packetLength, entry);
        e.Clear();
        BinaryPrimitives.WriteUInt16BigEndian(e, (ushort)body);
        BinaryPrimitives.WriteUInt32BigEndian(e[4..], request);
        BinaryPrimitives.WriteUInt32BigEndian(e[8..], seat);
        BinaryPrimitives.WriteUInt16BigEndian(e[12..], (ushort)count);
        BinaryPrimitives.WriteUInt16BigEndian(e[14..], flags);
        ops.CopyTo(e[16..]);
        _packetLength += entry;
        _packetCount++;
        Stats.Messages++;
    }

    private void Flush()
    {
        if (_packetCount == 0)
            return;
        Span<byte> p = _packet.AsSpan(0, _packetLength);
        Header(p, RelayType.SeatBatch, _seq++);
        BinaryPrimitives.WriteUInt16BigEndian(p[12..], (ushort)_packetCount);
        BinaryPrimitives.WriteUInt16BigEndian(p[14..], 0);
        SendRaw(p);
        Stats.Batches++;
        _packetLength = _packetCount = 0;
    }

    /// <summary>Between ticks: resends due (reliable messages, seat closes).</summary>
    private void Resend()
    {
        lock (_sendGate)
        {
            if (_agentAddress is null)
                return;
            AddReliableDue();
            Flush();
            long now = _clock.ElapsedMilliseconds;
            foreach ((uint request, (byte[] packet, long last, int tries)) in _closes.ToArray())
            {
                if (now - last < ResendMs)
                    continue;
                if (tries >= ResendTries)
                {
                    _closes.Remove(request);
                    Stats.GaveUp++;
                    continue;
                }
                _closes[request] = (packet, now, tries + 1);
                Stats.CloseRetries++;
                SendRaw(packet);
            }
        }
    }

    /// <summary>The agent acked these requests: each seat's next reliable message may go.</summary>
    private void Acked(ReadOnlySpan<byte> ids, int count)
    {
        lock (_sendGate)
        {
            for (int i = 0; i < count; i++)
            {
                uint id = BinaryPrimitives.ReadUInt32BigEndian(ids[(4 * i)..]);
                Stats.Acks++;
                foreach (Queue<Pending> queue in _reliable.Values)
                    if (queue.TryPeek(out Pending? head) && head.Request == id)
                    {
                        queue.Dequeue();
                        break;
                    }
            }
            AddReliableDue();
            Flush();
        }
    }

    /// <summary>Reliable messages still waiting for an ack (all seats).</summary>
    public int Unacked
    {
        get
        {
            lock (_sendGate)
                return _reliable.Values.Sum(q => q.Count);
        }
    }

    private void ReceiveLoop()
    {
        IPEndPoint from = new(IPAddress.Any, 0);
        while (true)
        {
            byte[] data;
            try
            {
                data = _socket.Receive(ref from);
            }
            catch (SocketException)
            {
                continue; // an ICMP port-unreachable from an earlier send; carry on
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            if (data.Length < 12 || BinaryPrimitives.ReadUInt32BigEndian(data) != Magic)
                continue;
            if (Agent is null || !Agent.Equals(from))
            {
                lock (_sendGate)
                {
                    Agent = new IPEndPoint(from.Address, from.Port);
                    _agentAddress = Agent.Serialize();
                }
                Log?.Invoke($"agent at {Agent}");
            }
            ushort version = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
            if (version != Version && !_versionWarned)
            {
                _versionWarned = true;
                Log?.Invoke($"the agent speaks relay version {version}, this bridge {Version}: rebuild and install the agent patch (tools/build.py)");
            }
            var type = (RelayType)BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
            ReadOnlySpan<byte> d = data;
            switch (type)
            {
                case RelayType.Heartbeat when data.Length >= 24:
                    Heartbeat?.Invoke(BinaryPrimitives.ReadUInt32BigEndian(d[12..]), BinaryPrimitives.ReadUInt32BigEndian(d[16..]),
                        BinaryPrimitives.ReadUInt32BigEndian(d[20..]));
                    break;
                case RelayType.World when data.Length >= 20:
                    {
                        uint frame = BinaryPrimitives.ReadUInt32BigEndian(d[12..]);
                        int count = BinaryPrimitives.ReadUInt16BigEndian(d[16..]);
                        int size = BinaryPrimitives.ReadUInt16BigEndian(d[18..]);
                        if (size > 0 && 20 + count * size <= data.Length)
                            World?.Invoke(frame, data.AsMemory(20, count * size), count, size);
                        break;
                    }
                case RelayType.PeekReply when data.Length >= 20:
                    {
                        uint addr = BinaryPrimitives.ReadUInt32BigEndian(d[12..]);
                        int len = Math.Min((int)BinaryPrimitives.ReadUInt16BigEndian(d[16..]), data.Length - 20);
                        PeekReplied?.Invoke(addr, BinaryPrimitives.ReadUInt16BigEndian(d[18..]), data[20..(20 + len)]);
                        IPEndPoint? client;
                        lock (_peekClients)
                            _peekClients.Remove(addr, out client);
                        if (client is not null)
                            _control.Send(data[12..], data.Length - 12, client); // addr, len, status, bytes: as peek.py reads it
                        break;
                    }
                case RelayType.Log when data.Length >= 16:
                    {
                        int count = BinaryPrimitives.ReadUInt16BigEndian(d[12..]);
                        int dropped = BinaryPrimitives.ReadUInt16BigEndian(d[14..]);
                        List<GameLog> logs = [];
                        int o = 16;
                        for (int i = 0; i < count && o + 12 <= data.Length; i++)
                        {
                            int len = BinaryPrimitives.ReadUInt16BigEndian(d[(o + 2)..]);
                            if (o + 12 + len > data.Length)
                                break;
                            logs.Add(new GameLog(d[o], BinaryPrimitives.ReadUInt32BigEndian(d[(o + 4)..]),
                                BinaryPrimitives.ReadUInt32BigEndian(d[(o + 8)..]), Encoding.Latin1.GetString(d.Slice(o + 12, len))));
                            o += 12 + ((len + 3) & ~3);
                        }
                        GameLogs?.Invoke(logs, dropped);
                        break;
                    }
                case RelayType.Ack when data.Length >= 16:
                    {
                        int count = Math.Min(BinaryPrimitives.ReadUInt16BigEndian(d[12..]), (data.Length - 16) / 4);
                        Acked(d[16..], count);
                        break;
                    }
                case RelayType.SeatReply when data.Length >= 28:
                    {
                        SeatReply r = new(BinaryPrimitives.ReadUInt32BigEndian(d[12..]), BinaryPrimitives.ReadUInt32BigEndian(d[16..]),
                            BinaryPrimitives.ReadUInt16BigEndian(d[20..]), (RelayType)d[22], d[23], BinaryPrimitives.ReadUInt32BigEndian(d[24..]));
                        if (r.Op == RelayType.SeatClose)
                            lock (_sendGate)
                                _closes.Remove(r.Request);
                        IPEndPoint? client;
                        lock (_seatClients)
                            _seatClients.Remove(r.Request, out client);
                        if (client is not null)
                        {
                            byte[] text = Encoding.ASCII.GetBytes($"request {r.Request} {r.Op} seat 0x{r.Seat:x8} status {r.Status} state {r.State} detail {r.Detail}");
                            _control.Send(text, text.Length, client);
                        }
                        SeatReplied?.Invoke(r);
                        break;
                    }
            }
        }
    }

    private void ControlLoop()
    {
        IPEndPoint from = new(IPAddress.Any, 0);
        while (true)
        {
            byte[] data;
            try
            {
                data = _control.Receive(ref from);
            }
            catch (SocketException)
            {
                continue;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            IPEndPoint client = new(from.Address, from.Port);
            string[] parts = Encoding.ASCII.GetString(data).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (Agent is null)
            {
                Reply(client, "ERR no agent seen yet");
                continue;
            }
            try
            {
                if (parts.Length == 3 && parts[0] == "peek")
                {
                    uint addr = Parse(parts[1]);
                    ushort n = (ushort)Parse(parts[2]);
                    lock (_peekClients)
                        _peekClients[addr] = client;
                    Peek(addr, n);
                }
                else if (parts.Length >= 3 && parts[0] == "seat" && parts[1] == "open")
                {
                    uint req = SeatOpen(parts[2], parts.Length > 3 ? (byte)Parse(parts[3]) : (byte)255);
                    lock (_seatClients)
                        _seatClients[req] = client;
                }
                else if (parts.Length >= 3 && parts[0] == "seat" && parts[1] == "close")
                {
                    uint req = SeatClose(Parse(parts[2]));
                    lock (_seatClients)
                        _seatClients[req] = client;
                }
                else if (parts.Length > 1 && parts[0] == "moves" && (parts.Length - 1) % 8 == 0)
                {
                    List<SeatMove> moves = [];
                    for (int i = 1; i < parts.Length; i += 8)
                    {
                        float F(int k) => float.Parse(parts[i + k], System.Globalization.CultureInfo.InvariantCulture);
                        moves.Add(new SeatMove(Parse(parts[i]), F(1), F(2), F(3), F(4), F(5), F(6), F(7)));
                    }
                    SeatMoves(moves);
                }
                else
                    Reply(client, "ERR usage: peek <addr> <len> | seat open <name> [team] | seat close <seat> | moves ...");
            }
            catch (FormatException)
            {
                Reply(client, "ERR bad number");
            }
        }
    }

    private void Reply(IPEndPoint client, string text)
    {
        byte[] b = Encoding.ASCII.GetBytes(text);
        _control.Send(b, b.Length, client);
    }

    private static uint Parse(string s) => s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
        ? Convert.ToUInt32(s[2..], 16) : uint.Parse(s, System.Globalization.CultureInfo.InvariantCulture);

    public void Dispose()
    {
        _resendTimer?.Dispose();
        _socket.Dispose();
        _control.Dispose();
    }
}

using System.Net;
using System.Net.Sockets;
using BotBrain.Protocol;

namespace BotAgent.Bridge.Tests;

/// <summary>Stand-ins for the agent's relay and the brain, shared by the bridge tests.</summary>
internal static class Fakes
{
    internal sealed class FakeRelay : IRelay
    {
        private uint _nextReq = 1;
        private readonly Queue<uint> _seatHandles = new();
        public readonly List<uint> OpenedSeats = [];
        public readonly List<uint> ClosedSeats = [];
        public Match? TargetMatch { get; set; }

        public FakeRelay(params uint[] handlesToGrant)
        {
            foreach (uint h in handlesToGrant)
                _seatHandles.Enqueue(h);
        }

        public uint SeatOpen(string name, byte team)
        {
            uint req = _nextReq++;
            uint seat = _seatHandles.Count > 0 ? _seatHandles.Dequeue() : 0x2000u + req;
            OpenedSeats.Add(seat);
            if (TargetMatch is { } match)
                Task.Run(() => match.OnSeatReply(new SeatReply(req, seat, 0, RelayType.SeatOpen, 0, 0)));
            return req;
        }

        public uint SeatClose(uint seat)
        {
            ClosedSeats.Add(seat);
            return _nextReq++;
        }

        public void SeatMoves(IReadOnlyList<SeatMove> moves) { }
        public readonly List<uint> Peeks = [];
        public event Action<uint, ushort, byte[]>? PeekReplied;
        public void Peek(uint addr, ushort len) { lock (Peeks) Peeks.Add(addr); }
        public void ReplyPeek(uint addr, byte[] data) => PeekReplied?.Invoke(addr, 0, data);
        /// <summary>Seat messages sent, with each one's op bytes (the message is reused by its sender) and whether reliable.</summary>
        public readonly List<(uint Seat, byte[] Ops, bool Reliable)> Messages = [];

        public void SendSeatMessages(IReadOnlyList<OutMessage> messages)
        {
            lock (Messages)
                foreach (OutMessage m in messages)
                    Messages.Add((m.Seat, m.Message.Ops.ToArray(), m.Reliable));
        }
    }

    internal sealed class FakeBrainServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private TcpClient? _client;
        private FrameStream? _frames;
        private Thread? _loop;
        private readonly object _gate = new();

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public List<(MessageType Type, byte[] Payload)> Received { get; } = [];
        public ManualResetEventSlim ByeReceived { get; } = new(false);

        public void Start(int slotsToTake = 1)
        {
            _listener.Start();
            _loop = new Thread(() => Run(slotsToTake)) { IsBackground = true };
            _loop.Start();
        }

        private void Run(int slotsToTake)
        {
            try
            {
                _client = _listener.AcceptTcpClient();
                _client.NoDelay = true;
                _frames = new FrameStream(_client.GetStream());

                while (_frames.Read(out MessageType type, out ReadOnlyMemory<byte> payload))
                {
                    byte[] copy = payload.ToArray();
                    lock (_gate)
                        Received.Add((type, copy));

                    if (type == MessageType.Hello)
                    {
                        _frames.WriteJson(MessageType.Welcome, new Welcome { WorldId = 1, MapLoaded = true });
                    }
                    else if (type == MessageType.Seats)
                    {
                        SeatsMessage req = Json.Decode<SeatsMessage>(copy);
                        foreach (SeatInfo s in req.Slots.Take(slotsToTake))
                            _frames.WriteJson(MessageType.SeatTake, new SeatTake
                            {
                                Slot = s.Slot,
                                Name = $"FakeBot{s.Slot}",
                                AccountId = $"fake-{s.Slot}",
                            });
                    }
                    else if (type == MessageType.Bye)
                    {
                        ByeReceived.Set();
                        break;
                    }
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException)
            {
            }
        }

        public void SendAct(params ActRecord[] actions)
        {
            ActFrame frame = new() { Tick = 1, Count = actions.Length };
            for (int i = 0; i < actions.Length; i++)
                frame.Records[i] = actions[i];
            byte[] buf = new byte[1024];
            int len = frame.Encode(ref buf);
            _frames!.Write(MessageType.Act, buf.AsSpan(0, len));
        }

        public List<(MessageType Type, byte[] Payload)> Snapshot()
        {
            lock (_gate)
                return [.. Received];
        }

        public void Dispose()
        {
            _frames?.Dispose();
            _client?.Dispose();
            _listener.Stop();
            _loop?.Join(1000);
            ByeReceived.Dispose();
        }
    }
}

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace BotAgent.Bridge.Tests;

/// <summary>
/// Relay version 2: a tick's seat messages packed into batches that fit the agent's buffer, reliable one-offs resent
/// until acked and run once, in order, under packet loss, with movement never held back; little allocation per tick;
/// and no track file unless asked for.
/// </summary>
public sealed class BridgeRelayTests
{
    /// <summary>One entry of a batch as the agent reads it (runtime.c handle_seat_batch).</summary>
    private readonly record struct Entry(uint Request, uint Seat, ushort Ops, ushort Flags, byte[] OpBytes);

    private static List<Entry>? DecodeBatch(byte[] d)
    {
        if (d.Length < 16 || BinaryPrimitives.ReadUInt32BigEndian(d) != Relay.Magic || BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(4)) != Relay.Version
            || BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(6)) != (ushort)RelayType.SeatBatch)
            return null;
        int count = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(12)), o = 16;
        List<Entry> list = [];
        for (int i = 0; i < count; i++)
        {
            int n = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(o));
            int body = o + 4;
            Assert.True(body + n <= d.Length, "an entry runs past the packet");
            list.Add(new Entry(BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(body)), BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(body + 4)),
                BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(body + 8)), BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(body + 10)),
                d.AsSpan(body + 12, n - 12).ToArray()));
            o = body + ((n + 3) & ~3);
        }
        return list;
    }

    /// <summary>A player update about the size of GCI's: a few dozen ops.</summary>
    private static SeatMessage Update(uint marker)
    {
        SeatMessage m = new SeatMessage().Bits(100, 8).Bits(marker, 32);
        m.Floats(1, 2, 3).Floats(4, 5, 6).Bits(0, 1).Bits(0, 1).Bits(0, 1).Bits(0, 8);
        return m;
    }

    private static (Relay Relay, UdpClient Agent) Pair()
    {
        Relay relay = new(0, 0);
        UdpClient agent = new(new IPEndPoint(IPAddress.Loopback, 0));
        relay.SetAgent(new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)agent.Client.LocalEndPoint!).Port));
        return (relay, agent);
    }

    [Fact]
    public void Thirty_two_bots_updates_pack_into_a_few_packets_that_fit_the_agent()
    {
        (Relay relay, UdpClient agent) = Pair();
        using (relay)
        using (agent)
        {
            List<OutMessage> tick = [.. Enumerable.Range(0, 32).Select(i => new OutMessage(0x1000u + (uint)i, Update((uint)i)))];
            relay.SendSeatMessages(tick);
            List<byte[]> packets = [];
            agent.Client.ReceiveTimeout = 500;
            IPEndPoint from = new(IPAddress.Any, 0);
            try
            {
                while (true)
                    packets.Add(agent.Receive(ref from));
            }
            catch (SocketException)
            {
            }
            // As few packets as the bytes need: each full but the last.
            int bytes = tick.Sum(m => 4 + ((12 + m.Message.Size + 3) & ~3));
            Assert.Equal((int)Math.Ceiling(bytes / (double)(Relay.AgentRxMax - Relay.BatchHeader)), packets.Count);
            Assert.All(packets, p => Assert.True(p.Length <= Relay.AgentRxMax, $"a packet of {p.Length} bytes"));
            List<Entry> entries = [.. packets.SelectMany(p => DecodeBatch(p)!)];
            Assert.Equal(32, entries.Count);
            for (int i = 0; i < 32; i++)
            {
                Assert.Equal(0x1000u + (uint)i, entries[i].Seat);
                Assert.Equal(tick[i].Message.Count, entries[i].Ops);
                Assert.Equal(tick[i].Message.Ops.ToArray(), entries[i].OpBytes);
                Assert.Equal(0, entries[i].Flags);
            }
        }
    }

    [Fact]
    public void Thirty_two_gci_player_updates_take_a_handful_of_the_agents_24_reads_a_frame()
    {
        GameSpace space = new("/home/euler/Documents/projects/BotAgent/games/gci");
        (Relay relay, UdpClient agent) = Pair();
        using (relay)
        using (agent)
        {
            foreach (bool animation in new[] { false, true })
            {
                List<OutMessage> tick = [.. Enumerable.Range(0, 32).Select(i =>
                {
                    SeatMessage m = new();
                    BotAgent.Bridge.Adapters.GciPlayerUpdate.Build(m, space, new(1, 2, 3), new(0, 0, 0), System.Numerics.Quaternion.Identity,
                        animation ? [.. space.AnimLayers.Select(l => new BotAgent.Bridge.Adapters.AnimPlay(l.Tracker, l.WeightSet, l.Still, true))] : null);
                    return new OutMessage(0x4000u + (uint)i, m);
                })];
                long before = relay.Stats.Batches;
                relay.SendSeatMessages(tick);
                long packets = relay.Stats.Batches - before;
                // Every tick with animation changes for all 32 is the worst case; one each was 32 packets before batching.
                Assert.True(packets <= 12, $"{packets} packets for 32 updates of {tick[0].Message.Size} op bytes (animation {animation})");
                Console.WriteLine($"GCI player update: {tick[0].Message.Size} op bytes (animation {animation}); 32 bots in {packets} packets");
            }
        }
    }

    [Fact]
    public void Reliable_messages_all_arrive_once_in_order_under_15_percent_loss_and_movement_keeps_flowing()
    {
        (Relay relay, UdpClient agent) = Pair();
        relay.Start();
        Random rng = new(15);
        Dictionary<uint, List<uint>> delivered = [];
        HashSet<uint> seen = [];
        int moves = 0;
        using CancellationTokenSource stop = new();
        IPEndPoint bridge = new(IPAddress.Loopback, relay.Port);
        // The agent: drops 15% of what comes in and of its acks; acks reliable entries, runs a repeat once.
        Thread agentThread = new(() =>
        {
            IPEndPoint from = new(IPAddress.Any, 0);
            agent.Client.ReceiveTimeout = 100;
            uint seq = 0;
            while (!stop.IsCancellationRequested)
            {
                byte[] d;
                try
                {
                    d = agent.Receive(ref from);
                }
                catch (SocketException)
                {
                    continue;
                }
                if (rng.NextDouble() < 0.15 || DecodeBatch(d) is not { } entries)
                    continue;
                List<uint> acks = [];
                foreach (Entry e in entries)
                {
                    uint marker = BinaryPrimitives.ReadUInt32BigEndian(e.OpBytes.AsSpan(12));
                    if ((e.Flags & Relay.FlagReliable) == 0)
                    {
                        Interlocked.Increment(ref moves);
                        continue;
                    }
                    acks.Add(e.Request);
                    if (!seen.Add(e.Request))
                        continue;
                    lock (delivered)
                    {
                        if (!delivered.TryGetValue(e.Seat, out List<uint>? list))
                            delivered[e.Seat] = list = [];
                        list.Add(marker);
                    }
                }
                if (acks.Count == 0 || rng.NextDouble() < 0.15)
                    continue;
                byte[] ack = new byte[16 + 4 * acks.Count];
                BinaryPrimitives.WriteUInt32BigEndian(ack, Relay.Magic);
                BinaryPrimitives.WriteUInt16BigEndian(ack.AsSpan(4), Relay.Version);
                BinaryPrimitives.WriteUInt16BigEndian(ack.AsSpan(6), (ushort)RelayType.Ack);
                BinaryPrimitives.WriteUInt32BigEndian(ack.AsSpan(8), seq++);
                BinaryPrimitives.WriteUInt16BigEndian(ack.AsSpan(12), (ushort)acks.Count);
                for (int i = 0; i < acks.Count; i++)
                    BinaryPrimitives.WriteUInt32BigEndian(ack.AsSpan(16 + 4 * i), acks[i]);
                agent.Send(ack, ack.Length, bridge);
            }
        }) { IsBackground = true };
        agentThread.Start();
        try
        {
            uint[] seats = [0x2001, 0x2002, 0x2003];
            int ticks = 0;
            Stopwatch clock = Stopwatch.StartNew();
            // 60 ticks (2 s at 30 Hz): every seat moves every tick; each seat's 10 one-offs go in the first ten ticks.
            for (; ticks < 60; ticks++)
            {
                List<OutMessage> tick = [.. seats.Select(s => new OutMessage(s, Update(0xFFFF0000u | (uint)ticks)))];
                if (ticks < 10)
                    tick.AddRange(seats.Select(s => new OutMessage(s, Update(s * 100 + (uint)ticks), Reliable: true)));
                relay.SendSeatMessages(tick);
                Thread.Sleep(33);
            }
            Assert.True(SpinWait.SpinUntil(() => relay.Unacked == 0, 10000), $"{relay.Unacked} reliable messages still unacked");
            stop.Cancel();
            agentThread.Join(1000);
            foreach (uint s in seats)
            {
                List<uint> got = delivered[s];
                Assert.Equal([.. Enumerable.Range(0, 10).Select(i => s * 100 + (uint)i)], got); // each once, in order
            }
            Assert.Equal(0, relay.Stats.GaveUp);
            Assert.True(relay.Stats.Retries > 0, "15% loss should have needed some resends");
            // Movement went out every tick whatever the one-offs did: about 85% of 180 arrived.
            Assert.InRange(moves, 120, 180);
        }
        finally
        {
            stop.Cancel();
            relay.Dispose();
            agent.Dispose();
        }
    }

    [Fact]
    public void Sending_a_tick_allocates_almost_nothing()
    {
        (Relay relay, UdpClient agent) = Pair();
        using (relay)
        using (agent)
        {
            List<OutMessage> tick = [.. Enumerable.Range(0, 32).Select(i => new OutMessage(0x3000u + (uint)i, Update((uint)i)))];
            for (int i = 0; i < 50; i++)
                relay.SendSeatMessages(tick); // warm up
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++)
                relay.SendSeatMessages(tick);
            long perTick = (GC.GetAllocatedBytesForCurrentThread() - before) / 200;
            Assert.True(perTick < 512, $"{perTick} bytes allocated a tick");
        }
    }

    [Fact]
    public void The_bridge_writes_no_track_file_unless_asked()
    {
        string dir = Path.Combine(Path.GetTempPath(), "bridge-track-" + Guid.NewGuid().ToString("N"));
        string maps = Path.Combine(dir, "maps"), outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(maps);
        Directory.CreateDirectory(outDir);
        try
        {
            string map = Directory.GetFiles("/home/euler/Documents/projects/medius-testserver/maps", "gci_25thfloor_tdm-*.bbmap").First();
            File.CreateSymbolicLink(Path.Combine(maps, Path.GetFileName(map)), map);
            string dll = Path.Combine(AppContext.BaseDirectory, "BotAgent.Bridge.dll");
            ProcessStartInfo start = new("dotnet")
            {
                ArgumentList = { dll, "--game", "/home/euler/Documents/projects/BotAgent/games/gci", "--maps", maps, "--bots", "0",
                    "--port", "31452", "--control", "31453", "--out", outDir, "--health-every", "0" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using Process bridge = Process.Start(start)!;
            string? line;
            bool up = false;
            while ((line = bridge.StandardOutput.ReadLine()) is not null)
                if (line.Contains("relay on UDP"))
                {
                    up = true;
                    break;
                }
            bridge.Kill();
            bridge.WaitForExit(5000);
            Assert.True(up, "the bridge did not start: " + bridge.StandardError.ReadToEnd());
            Assert.Empty(Directory.GetFiles(dir, "*.csv", SearchOption.AllDirectories));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

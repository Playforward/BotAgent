using System.Buffers.Binary;
using System.Text;

namespace BotAgent.Bridge;

/// <summary>
/// A game message for a seat, as the relay's seat message (type 9) carries it: a list of write operations the agent
/// runs against the engine's own message writer, then delivers to the server as if the seat's client sent it
/// (docs/PROPOSAL-SEAT-MESSAGES.md). Each operation is padded to 4 bytes. Big-endian.
/// </summary>
public sealed class SeatMessage
{
    private const byte OpBits = 1, OpData = 2, OpWrite = 3, OpAnim = 4, OpValue = 5, OpStruct = 6, OpField = 7, OpText = 8, OpSet = 9, OpMove = 10;
    /// <summary>Flags of <see cref="Move"/> (runtime/agent.h MOVE_*).</summary>
    public const byte MoveAirborne = 1, MoveGroundBit = 2, MoveCrouched = 4, MovePlace = 8;
    /// <summary>Most bytes one set operation writes (runtime/agent.h MSG_SET_MAX).</summary>
    public const int SetMax = 64;
    /// <summary>Source bit 15: the seat's own client data rather than the host player's.</summary>
    public const ushort SourceSeat = 0x8000;
    /// <summary>Longest text the agent takes (runtime/agent.h MSG_TEXT_MAX).</summary>
    public const int TextMax = 256;
    private readonly List<byte> _ops = [];

    public int Count { get; private set; }
    public int Size => _ops.Count;
    public ReadOnlySpan<byte> Ops => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_ops);

    public void Clear()
    {
        _ops.Clear();
        Count = 0;
    }

    private void Head(byte op, byte n, ushort arg)
    {
        _ops.Add(op);
        _ops.Add(n);
        _ops.Add((byte)(arg >> 8));
        _ops.Add((byte)arg);
        Count++;
    }

    private void Word(uint v)
    {
        _ops.Add((byte)(v >> 24));
        _ops.Add((byte)(v >> 16));
        _ops.Add((byte)(v >> 8));
        _ops.Add((byte)v);
    }

    /// <summary>The low <paramref name="bits"/> bits of <paramref name="value"/> (engine WriteBits).</summary>
    public SeatMessage Bits(uint value, int bits)
    {
        Head(OpBits, (byte)bits, 0);
        Word(value);
        return this;
    }

    /// <summary>Raw bytes (engine WriteData), e.g. floats in the game's byte order (big-endian).</summary>
    public SeatMessage Data(ReadOnlySpan<byte> bytes, int bits)
    {
        Head(OpData, 0, (ushort)bits);
        _ops.AddRange(bytes[..((bits + 7) / 8)]);
        while (_ops.Count % 4 != 0)
            _ops.Add(0);
        return this;
    }

    public SeatMessage Floats(params float[] values)
    {
        Span<byte> b = stackalloc byte[values.Length * 4];
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteSingleBigEndian(b[(4 * i)..], values[i]);
        return Data(b, values.Length * 32);
    }

    /// <summary>
    /// Position and velocity (raw, 96 bits each) as the agent's host-physics mover resolves them (runtime/mover.c,
    /// added 2026-12-17): from where the host has the seat's body, by <paramref name="velocity"/> (game units/s) over
    /// <paramref name="dt"/> s, against the host's own physics world. Without a mover in the agent (or no world yet) it
    /// writes <paramref name="fallback"/> and the velocity as given, like two <see cref="Floats"/>. With
    /// <see cref="MoveGroundBit"/> it then writes one bit: on the ground.
    /// </summary>
    public SeatMessage Move(System.Numerics.Vector3 fallback, System.Numerics.Vector3 velocity, float dt, byte flags)
    {
        Head(OpMove, flags, 0);
        foreach (float v in (ReadOnlySpan<float>)[fallback.X, fallback.Y, fallback.Z, velocity.X, velocity.Y, velocity.Z, dt])
            Word(BitConverter.SingleToUInt32Bits(v));
        return this;
    }

    /// <summary>One of the engine writer's own methods (game.json "messages" writer_methods index) on up to four floats.</summary>
    public SeatMessage Write(int method, params float[] values)
    {
        Head(OpWrite, (byte)method, 0);
        for (int i = 0; i < 4; i++)
            Word(i < values.Length ? BitConverter.SingleToUInt32Bits(values[i]) : 0);
        return this;
    }

    /// <summary>An animation's index on the seat's own model, looked up by name in the host.</summary>
    public SeatMessage Anim(string name, int bits)
    {
        Head(OpAnim, (byte)bits, 0);
        _ops.AddRange(Encoding.ASCII.GetBytes(name));
        _ops.Add(0);
        while (_ops.Count % 4 != 0)
            _ops.Add(0);
        return this;
    }

    /// <summary>Game data already in the host (the host player's client data at <paramref name="source"/>, or the
    /// seat's own with <see cref="SourceSeat"/>), written by the game's own serializer (game.json "messages"
    /// serializers index): the bridge needs no knowledge of its format.</summary>
    public SeatMessage Struct(int serializer, ushort source)
    {
        Head(OpStruct, (byte)serializer, source);
        return this;
    }

    /// <summary>The low <paramref name="bits"/> bits of a client data field (u8 up to 8 bits, u16 up to 16, else u32).</summary>
    public SeatMessage Field(int bits, ushort source)
    {
        Head(OpField, (byte)bits, source);
        return this;
    }

    /// <summary>Text through one of the engine writer's string methods (game.json writer_methods index), already
    /// encoded in the game's form (8-bit, or 16-bit big-endian); the agent ends it.</summary>
    public SeatMessage Text(int method, ReadOnlySpan<byte> text)
    {
        if (text.Length > TextMax)
            text = text[..TextMax];
        Head(OpText, (byte)method, (ushort)Math.Max(text.Length, 1));
        _ops.AddRange(text);
        if (text.Length == 0)
            _ops.Add(0);
        while (_ops.Count % 4 != 0)
            _ops.Add(0);
        return this;
    }

    /// <summary>
    /// Bytes into the seat's own client data at <paramref name="source"/> (which must carry <see cref="SourceSeat"/>:
    /// the agent never writes the host player's), for the operations after it to serialize with the game's own code.
    /// Writes nothing to the message (relay op 9, approved 2026-12-15 for bots' own loadouts).
    /// </summary>
    public SeatMessage Set(ushort source, ReadOnlySpan<byte> bytes)
    {
        if ((source & SourceSeat) == 0)
            throw new ArgumentException("a set writes only the seat's own client data (seat+..)", nameof(source));
        if (bytes.Length is < 1 or > SetMax)
            throw new ArgumentOutOfRangeException(nameof(bytes), $"1..{SetMax} bytes");
        Head(OpSet, 0, source);
        _ops.Add((byte)(bytes.Length >> 8));
        _ops.Add((byte)bytes.Length);
        _ops.Add(0);
        _ops.Add(0);
        _ops.AddRange(bytes);
        while (_ops.Count % 4 != 0)
            _ops.Add(0);
        return this;
    }

    /// <summary>A value from the seat's own game data (games/&lt;game&gt; seat_value index).</summary>
    public SeatMessage Value(int index, int bits)
    {
        Head(OpValue, (byte)bits, (ushort)index);
        return this;
    }
}

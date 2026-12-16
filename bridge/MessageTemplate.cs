using System.Numerics;
using System.Text;
using System.Text.Json;

namespace BotAgent.Bridge;

/// <summary>
/// A client message as game.json "bridge" "messages" lists it: the seat message operations (relay type 9), with
/// per-bot values filled in when it is built. The bridge itself knows nothing of the message's format; the game data
/// says what to write, and the struct / field operations copy whatever the game already holds (the agent runs the
/// game's own serializers). Ops:
/// <list type="bullet">
/// <item>["bits", value, n]: value may be "{var}" (an unsigned number);</item>
/// <item>["value", seat value index, n] (games/&lt;game&gt; seat_value);</item>
/// <item>["struct", serializer name, source], ["field", n, source]: source "host+0x.." or "seat+0x..";</item>
/// <item>["text", writer method name, text]: text may hold "{var}"s; encoded by the method's "chars" (8, or 16-bit
/// big-endian);</item>
/// <item>["floats", "{var}"]: a vector as raw floats (96 bits);</item>
/// <item>["set", source, "{var}"]: the bytes (a byte[]) into the seat's own client data (source "seat+0x.." only), for a
/// later struct / field op to serialize; nothing is written to the message.</item>
/// </list>
/// </summary>
public sealed class MessageTemplate
{
    private abstract record Op;
    private sealed record BitsOp(string Value, int N) : Op;
    private sealed record ValueOp(int Index, int N) : Op;
    private sealed record StructOp(int Serializer, ushort Source) : Op;
    private sealed record FieldOp(int N, ushort Source) : Op;
    private sealed record TextOp(int Method, bool Wide, string Text) : Op;
    private sealed record FloatsOp(string Var) : Op;
    private sealed record SetOp(ushort Source, string Var) : Op;

    private readonly List<Op> _ops = [];
    public string Name { get; }

    public MessageTemplate(string name, JsonElement ops, GameSpace space)
    {
        Name = name;
        foreach (JsonElement o in ops.EnumerateArray())
        {
            string kind = o[0].GetString()!;
            _ops.Add(kind switch
            {
                "bits" => new BitsOp(o[1].ValueKind == JsonValueKind.String ? o[1].GetString()! : o[1].GetUInt32().ToString(), o[2].GetInt32()),
                "value" => new ValueOp(o[1].GetInt32(), o[2].GetInt32()),
                "struct" => new StructOp(space.Serializer(o[1].GetString()!), Source(o[2].GetString()!)),
                "field" => new FieldOp(o[1].GetInt32(), Source(o[2].GetString()!)),
                "text" => new TextOp(space.WriterMethod(o[1].GetString()!), space.WriterChars(o[1].GetString()!) == 16, o[2].GetString()!),
                "floats" => new FloatsOp(o[1].GetString()!),
                "set" => Source(o[1].GetString()!) is var src && (src & SeatMessage.SourceSeat) != 0 ? new SetOp(src, o[2].GetString()!)
                    : throw new InvalidDataException($"game.json message {name}: a set writes only seat+.."),
                _ => throw new InvalidDataException($"game.json message {name}: unknown op \"{kind}\""),
            });
        }
    }

    private static ushort Source(string s)
    {
        string[] part = s.Split('+');
        int offset = Convert.ToInt32(part[1].StartsWith("0x") ? part[1][2..] : part[1], part[1].StartsWith("0x") ? 16 : 10);
        if (offset is < 0 or >= SeatMessage.SourceSeat)
            throw new InvalidDataException($"message source {s}: offset out of range");
        return part[0] switch
        {
            "host" => (ushort)offset,
            "seat" => (ushort)(offset | SeatMessage.SourceSeat),
            _ => throw new InvalidDataException($"message source {s}: host+.. or seat+.."),
        };
    }

    /// <summary>Writes the message into <paramref name="m"/>; <paramref name="vars"/> gives each "{var}" (uint, string or Vector3).</summary>
    public void Build(SeatMessage m, IReadOnlyDictionary<string, object> vars)
    {
        m.Clear();
        foreach (Op op in _ops)
            switch (op)
            {
                case BitsOp b:
                    m.Bits(b.Value.StartsWith('{') ? Convert.ToUInt32(Var(vars, b.Value)) : uint.Parse(b.Value), b.N);
                    break;
                case ValueOp v:
                    m.Value(v.Index, v.N);
                    break;
                case StructOp s:
                    m.Struct(s.Serializer, s.Source);
                    break;
                case FieldOp f:
                    m.Field(f.N, f.Source);
                    break;
                case TextOp t:
                    string text = Fill(t.Text, vars);
                    m.Text(t.Method, t.Wide ? Encoding.BigEndianUnicode.GetBytes(text) : Encoding.ASCII.GetBytes(text));
                    break;
                case FloatsOp f:
                    Vector3 v3 = (Vector3)Var(vars, f.Var);
                    m.Floats(v3.X, v3.Y, v3.Z);
                    break;
                case SetOp s:
                    m.Set(s.Source, (byte[])Var(vars, s.Var));
                    break;
            }
    }

    private object Var(IReadOnlyDictionary<string, object> vars, string name) =>
        vars.TryGetValue(name.Trim('{', '}'), out object? v) ? v : throw new InvalidDataException($"message {Name}: no value for {name}");

    private string Fill(string text, IReadOnlyDictionary<string, object> vars)
    {
        foreach ((string k, object v) in vars)
            if (v is string s)
                text = text.Replace("{" + k + "}", s);
        return text;
    }
}

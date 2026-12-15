namespace BotAgent.Bridge.Adapters;

/// <summary>The game adapters the bridge knows, by the name <c>--adapter</c> or game.json bridge "adapter" gives.</summary>
public static class GameAdapters
{
    private static readonly Dictionary<string, Func<IGameAdapter>> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gci"] = () => new GciAdapter(),
    };

    public static IEnumerable<string> Names => Known.Keys;

    /// <summary>A new adapter for one match; null for a name the bridge does not know.</summary>
    public static IGameAdapter? Create(string name) => Known.TryGetValue(name, out Func<IGameAdapter>? make) ? make() : null;
}

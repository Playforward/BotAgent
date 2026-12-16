using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotAgent.Bridge;

/// <summary>
/// What the generic match (<see cref="Match"/>) offers a game adapter: the game's layout, the map, the world as the
/// agent last reported it, a clock, and ways to send a bot's client messages and to report what the brain must hear.
/// </summary>
public interface IBridgeHost
{
    GameSpace Space { get; }
    Profile Profile { get; }
    GridMap Map { get; }
    /// <summary>The players the agent reported last (game space).</summary>
    IReadOnlyList<PlayerRecord> World { get; }
    /// <summary>Milliseconds on the match's clock.</summary>
    long NowMs { get; }
    Random Random { get; }
    /// <summary>The bit of an action in the manifest's foot_shooter actions (0 when the adapter does not declare it).</summary>
    uint BitOf(string action);
    /// <summary>
    /// Sends a client message for the bot's seat this tick. A reliable one (a loadout, a weapon change, a reload:
    /// one-offs the game must not miss) is resent until the agent acks it, in order with the seat's other reliable
    /// ones; leave movement and shots unreliable.
    /// </summary>
    void Send(BridgeBot bot, SeatMessage message, bool reliable = false);
    /// <summary>Offers the brain a choice for a bot (a loadout, a spawn); its answer reaches <see cref="IGameAdapter.OnChoiceReply"/>.</summary>
    void SendChoice(ChoiceMessage choice);
    /// <summary>
    /// Tells the brain one seat's soldier as the game keeps it (custom loadouts, spec 5.4; only for a game whose
    /// manifest has loadout rules); its answer reaches <see cref="IGameAdapter.OnLoadoutUpdate"/>.
    /// </summary>
    void SendLoadoutState(LoadoutStateMessage state);
    /// <summary>A bot fired: the brain hears the shot and a hit is put down to it (brain space; aim a unit vector).</summary>
    void Shot(BridgeBot bot, PlayerRecord player, Vector3 eye, Vector3 aim);
    void Log(string text);
    /// <summary>
    /// Reads guest memory through the agent (relay peek); <paramref name="reply"/> gets the bytes (under the match's
    /// lock), or nothing if the agent refuses or the reply is lost. Only addresses in the game's own data, or pointers
    /// just read from it: an unmapped address crashes the game.
    /// </summary>
    void Peek(uint addr, ushort len, Action<byte[]> reply);
}

/// <summary>
/// A game's part of the bridge: everything the generic match does not know about one game. The match seats bots,
/// walks them on the map with BotBrain's motor, feeds the brain the world and synthesizes damage and deaths; the
/// adapter declares the game's actions and teams, and turns each bot's tick into that game's messages.
/// One adapter instance serves one match.
/// </summary>
public interface IGameAdapter
{
    /// <summary>The adapter's name, as <c>--adapter</c> and game.json bridge "adapter" give it.</summary>
    string Name { get; }

    /// <summary>The foot_shooter actions in bit order (ActRecord.Held bit n is the n-th). "sprint" is the motor's.</summary>
    IReadOnlyList<string> Actions { get; }

    /// <summary>The game's team ids and which pairs are hostile (the people already in the match given).</summary>
    TeamsSpec Teams(IReadOnlyList<PlayerRecord> world);

    /// <summary>The item id the brain is told a player holds.</summary>
    ushort HeldItem(PlayerRecord player);

    /// <summary>Once, before the manifest goes to the brain: the game's own additions (items, modes, capabilities).</summary>
    void BuildManifest(Manifest manifest);

    /// <summary>The match is starting: the services the adapter uses for the rest of it.</summary>
    void Attach(IBridgeHost host);

    /// <summary>The brain took a seat (identity: name, party, clan tag).</summary>
    void OnSeatTaken(BridgeBot bot, SeatTake take);

    /// <summary>The brain answered a CHOICE the adapter offered.</summary>
    void OnChoiceReply(BridgeBot bot, ChoiceReply reply);

    /// <summary>The brain's loadouts for a bot (what it buys, wears and builds), answering <see cref="IBridgeHost.SendLoadoutState"/>.</summary>
    void OnLoadoutUpdate(BridgeBot bot, LoadoutUpdateMessage update)
    {
    }

    /// <summary>
    /// Each observation, after the players: the game's other entities the brain should see (e.g. resupply points as
    /// <see cref="EntityKind.Pickup"/>s). Append to <c>frame.Entities</c> at <c>frame.EntityCount</c>, growing it if full.
    /// </summary>
    void FillEntities(ObserveFrame frame)
    {
    }

    /// <summary>Each tick the bot's seat has a record in the world, alive or not (loadout, weapon, identity packets).</summary>
    void OnRecord(BridgeBot bot, PlayerRecord player);

    /// <summary>The bot came alive where the game put it (the match has set its body there).</summary>
    void OnPlaced(BridgeBot bot);

    /// <summary>The game moved a living bot somewhere it was not sent; <paramref name="onFloor"/>: a floor was found under it.</summary>
    void OnCorrected(BridgeBot bot, bool onFloor);

    /// <summary>Before walking: a flight under way or starting (a jump, a launch pad). True when the adapter moved the bot.</summary>
    bool Traverse(BridgeBot bot, Vector2 wanted, Vector2 target);

    /// <summary>After walking on the navigation mesh (e.g. stepping on a launch pad).</summary>
    void AfterWalk(BridgeBot bot);

    /// <summary>
    /// The bot's movement as the game's own message; false to have the match send a seat move (a memory write) instead.
    /// <paramref name="game"/> and <paramref name="rotation"/> are in game space.
    /// </summary>
    bool EncodeMovement(BridgeBot bot, Vector3 game, Quaternion rotation);

    /// <summary>The bot's actions this tick (shooting, reloading, stance packets), after it moved.</summary>
    void EncodeActions(BridgeBot bot, PlayerRecord player, Vector3 game);

    /// <summary>The bot's seat is closing.</summary>
    void OnSeatClosed(BridgeBot bot);
}

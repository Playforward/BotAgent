using BotBrain.BodyKit;
using BotBrain.Protocol;

namespace BotAgent.Bridge;

/// <summary>
/// A game's numbers from its BotBrain profile (the sandbox's <c>--profile</c> format, written from the game's own
/// data, e.g. RE-Work/gci/tools/sandboxprofile.py): how a player turns and runs, and the guns, as the manifest
/// declares them. Only the parts a body needs are read.
/// </summary>
public sealed class Profile
{
    public sealed class GunSpec
    {
        public ItemSheet Item { get; set; } = new();
        public string Label { get; set; } = "";
    }

    public string Game { get; set; } = "";
    public LookSpec Look { get; set; } = new();
    public MoveSpec Move { get; set; } = new();
    public List<GunSpec> Guns { get; set; } = [];

    public FootMotorConfig ToFootMotorConfig() => FootMotorConfig.FromSpecs(Move, Look);

    public static Profile Load(string path)
    {
        GameProfile gp = GameProfile.Load(path);
        return new Profile
        {
            Game = gp.Game,
            Look = gp.Look,
            Move = gp.Move,
            Guns = [.. gp.Guns.Select(g => new GunSpec { Item = g.Item, Label = g.Label })],
        };
    }
}

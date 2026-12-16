using System.Numerics;

namespace BotAgent.Bridge.Adapters;

/// <summary>
/// Gotham City Impostors' player update (client message 100), as a real console writes it each tick
/// (sender 0xa0b214; host reader 0x87b498, RE-Work/gci/NOTES.md "Client messages"):
/// <list type="bullet">
/// <item>u8 100, u32 time (the host's clock in ms, LTServer +0x244; the host drops an update older than the bot's last
/// teleport), u8 flags (8 rotation, 16 animation,
/// 32 position; 1 and 4 not used here);</item>
/// <item>rotation (host 0x8550c4): compressed rotation, 1 bit (no extra aim angle), compressed view position;</item>
/// <item>animation (host 0x84fd10, console 0xa3bca8 / 0xa38bc8): u8 tracker count, per tracker u8 id, u32 weight set
/// (the body-part mask, game.json; all ones leaves none), 1 bit has animation, u16 animation index, u16 animation-tree node id (game.json anims; the
/// host keeps it at tracker +0x48, and 0 = none left the bots in the bind pose on consoles [guess]), 1 bit has time
/// (0: start the animation over when it changes), 1 bit looping, 1 bit has rate (0: 1.0); then u8 tracker id the host
/// reads the current animation from (0xff, the main one);</item>
/// <item>position (host 0x87adf0, console 0xac837c): u8 movement code (the seat's own, read in the host), position and
/// velocity as raw floats (96 bits each), 3 bits, u8 (0). The 3 bits (console writer 0xac837c, host reader 0x87adf0,
/// NOTES.md "Client messages", static 2026-12-10): A on ground (host player +0x29e: set clears the fall bookkeeping,
/// clear starts a fall from the current height), sent while the bot is not in a flight (since 2026-12-15; it was
/// always 0, so the host had every bot falling); B crouched [static guess: the bridge sends it only when the adapter
/// says the bot is crouched, which needs game.json bridge "crouch" "enabled"]; C 0 [unknown]; the u8 0 [unknown].</item>
/// </list>
/// </summary>
public static class GciPlayerUpdate
{
    public const int MessageId = 100;
    private const int FlagRotation = 8, FlagAnimation = 16, FlagPosition = 32;
    private const int MovementCodeValue = 0, ServerTimeValue = 1; // games/gci/seat.c seat_value indexes

    public static void Build(SeatMessage m, GameSpace space, Vector3 pos, Vector3 vel, Quaternion rot, bool moving, bool reloading, bool airborne, bool rising, bool animation,
        bool crouched = false)
    {
        int vector = space.WriterMethod("comp_vector"), rotation = space.WriterMethod("comp_rotation");
        m.Clear();
        // Time: the host's own clock, read in the host (an update older than the bot's last teleport is dropped).
        m.Bits(MessageId, 8).Value(ServerTimeValue, 32).Bits((uint)(FlagRotation | (animation ? FlagAnimation : 0) | FlagPosition), 8);

        // Rotation: the facing, and the view (eye) position.
        m.Write(rotation, rot.X, rot.Y, rot.Z, rot.W).Bits(0, 1).Write(vector, pos.X, pos.Y + space.EyeHeight, pos.Z);

        // Animation: the networked layers, by name; the host looks the index up on the bot's own model. Only when it
        // changes, as the console does (0xa0b214 sets flag 16 only then): the host's animation bookkeeping runs on
        // each one, and every tick for 11 bots coincided with the host running out of memory [guess].
        if (!animation)
            goto position;
        m.Bits((uint)space.AnimLayers.Count, 8);
        foreach (AnimLayer layer in space.AnimLayers)
        {
            // Reloading: the layer's reload animation, once (not looping), where it has one.
            // In the air (a launch pad's flight): the layer's air animation, where it has one.
            // Crouched: the layer's crouch animation (moving: its crouch_moving, else the crouch one), where it has one.
            bool once = reloading && layer.Reload is not null;
            AnimState state = once ? layer.Reload!.Value
                : airborne && rising && layer.AirUp is { } up ? up
                : airborne && layer.Air is { } air ? air
                : crouched && moving && (layer.CrouchMoving ?? layer.Crouch) is { } crouchMove ? crouchMove
                : crouched && !moving && layer.Crouch is { } crouch ? crouch
                : moving ? layer.Moving : layer.Still;
            m.Bits(layer.Tracker, 8).Bits(layer.WeightSet, 32).Bits(1, 1).Anim(state.Name, 16).Bits(state.Node, 16)
                .Bits(0, 1).Bits(once ? 0u : 1u, 1).Bits(0, 1);
        }
        m.Bits(0xff, 8);

    position:
        // Position; then on ground (A), crouched (B), C, u8.
        m.Value(MovementCodeValue, 8).Floats(pos.X, pos.Y, pos.Z).Floats(vel.X, vel.Y, vel.Z)
            .Bits(airborne ? 0u : 1u, 1).Bits(crouched && !airborne ? 1u : 0u, 1).Bits(0, 1).Bits(0, 8);
    }
}

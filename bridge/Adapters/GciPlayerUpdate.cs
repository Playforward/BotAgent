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
/// (then u32 time ms: 0 starts it over; without one a playing animation goes on), 1 bit looping, 1 bit has rate (0: 1.0); then u8 tracker id the host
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

    /// <param name="anims">What each networked tracker plays (<see cref="GciAnimator"/>), null to leave them.</param>
    /// <param name="dt">The bridge's tick, s: with game.json bridge "mover", the time the host's mover moves the bot by
    /// <paramref name="vel"/>.</param>
    /// <param name="inFlight">In a flight the bridge runs (a jump, a launch: its vertical speed stands); with the mover,
    /// a fall is the host's own (gravity in the agent), not the bridge's.</param>
    /// <param name="place">With the mover: put the body at <paramref name="pos"/> (a put-back), not move it.</param>
    public static void Build(SeatMessage m, GameSpace space, Vector3 pos, Vector3 vel, Quaternion rot, IReadOnlyList<AnimPlay>? anims, bool airborne = false,
        bool crouched = false, float dt = 0, bool inFlight = false, bool place = false)
    {
        int vector = space.WriterMethod("comp_vector"), rotation = space.WriterMethod("comp_rotation");
        m.Clear();
        // Time: the host's own clock, read in the host (an update older than the bot's last teleport is dropped).
        m.Bits(MessageId, 8).Value(ServerTimeValue, 32).Bits((uint)(FlagRotation | (anims is null ? 0 : FlagAnimation) | FlagPosition), 8);

        // Rotation: the facing, and the view (eye) position.
        m.Write(rotation, rot.X, rot.Y, rot.Z, rot.W).Bits(0, 1).Write(vector, pos.X, pos.Y + space.EyeHeight, pos.Z);

        // Animation: the networked trackers, by name; the host looks the index up on the bot's own model. Not every tick:
        // the host's animation bookkeeping runs on each one, and every tick for 11 bots coincided with the host running
        // out of memory [guess].
        if (anims is not null)
        {
            m.Bits((uint)anims.Count, 8);
            foreach (AnimPlay a in anims)
            {
                m.Bits(a.Tracker, 8).Bits(a.WeightSet, 32).Bits(1, 1).Anim(a.State.Name, 16).Bits(a.State.Node, 16);
                // A time (0) starts it over; without one the host leaves an animation already playing as it is.
                if (a.Restart)
                    m.Bits(1, 1).Bits(0, 32);
                else
                    m.Bits(0, 1);
                m.Bits(a.Loop ? 1u : 0u, 1).Bits(0, 1);
            }
            m.Bits(0xff, 8);
        }

        // Position; then on ground (A), crouched (B), C, u8.
        m.Value(MovementCodeValue, 8);
        if (space.Mover && dt > 0)
        {
            // The host's mover writes position, velocity and A from where the host has the body (op 10); pos is only
            // the fallback for an agent without one.
            byte flags = (byte)(SeatMessage.MoveGroundBit | (inFlight ? SeatMessage.MoveAirborne : 0)
                | (crouched && !inFlight ? SeatMessage.MoveCrouched : 0) | (place ? SeatMessage.MovePlace : 0));
            m.Move(pos, vel, dt, flags).Bits(crouched && !inFlight ? 1u : 0u, 1).Bits(0, 1).Bits(0, 8);
            return;
        }
        m.Floats(pos.X, pos.Y, pos.Z).Floats(vel.X, vel.Y, vel.Z)
            .Bits(airborne ? 0u : 1u, 1).Bits(crouched && !airborne ? 1u : 0u, 1).Bits(0, 1).Bits(0, 8);
    }
}

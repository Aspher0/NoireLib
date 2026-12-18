using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;

namespace NoireLib.Helpers;

/// <summary>The speeds a mounted, flying or diving character moves at, as the client works them out.</summary>
public static class MountSpeedHelper
{
    // PlayerState + 0x7A4: the server's mounted run speed on the ground. sub_141830940 and sub_141839BE0 take it over the
    // mount's MoveControl GroundSpeed when positive; PlayerState.ReadPacket (0x140BE1FEE) is its only writer found.
    // ClientStructs names no field there.
    private const int MountedRunSpeedOffset = 0x7A4;

    /// <summary>
    /// The flight speed table (0x1422DC4C0) EnterFlying copies for every flight, and EnterDiving for a mounted dive:
    /// the gains while running and walking, then the run and walk speeds, before the speed multiplier.
    /// </summary>
    public static readonly (float RunGain, float WalkGain, float Run, float Walk) Flight = (30f, 24f, 20f, 9f);

    /// <summary>The unmounted dive table (0x1422DC4B0) EnterDiving copies when no mount is ridden.</summary>
    public static readonly (float RunGain, float WalkGain, float Run, float Walk) UnmountedDive = (30f, 24f, 6f, 2.4f);

    /// <summary>
    /// A mount's own ground speeds, its <c>Mount.MoveControl</c> row: <c>GroundSpeed</c> (+8), the forward walk (+12) and
    /// the running gain (+0). Zeros for an unknown mount.
    /// </summary>
    /// <param name="mount">The Mount row.</param>
    /// <returns>The run and walk speeds and the running gain.</returns>
    public static (float Run, float Walk, float RunGain) GroundSpeedsOf(uint mount)
    {
        if (mount == 0 || !ExcelSheetHelper.TryGetRow<Mount>(mount, out var row) || row is not { } found || found.MoveControl.ValueNullable is not { } move)
            return (0f, 0f, 0f);

        return (move.GroundSpeed, move.RpWalkTurnSpeed, move.Acceleration);
    }

    /// <summary>The server's mounted run speed on the ground, zero when it sets none and the mount's own row applies.</summary>
    /// <returns>The speed before the multiplier.</returns>
    public static unsafe float ReadMountedRunSpeedOverride()
    {
        if (!CharacterHelper.IsStateReady)
            return 0f;

        var state = PlayerState.Instance();
        return state == null ? 0f : *(float*)((byte*)state + MountedRunSpeedOffset);
    }

    /// <summary>
    /// The run speed the ridden mount moves at on the ground before the multiplier (sub_141830940): the server's override
    /// when positive, else the mount's own row. Zero when not mounted.
    /// </summary>
    /// <returns>The speed.</returns>
    public static unsafe float ReadMountedRunSpeed()
    {
        if (!CharacterHelper.IsPlayerLoaded)
            return 0f;

        var control = Control.Instance();
        var player = control == null ? null : control->LocalPlayer;
        if (player == null || player->Mount.MountId == 0)
            return 0f;

        var own = ReadMountedRunSpeedOverride();
        return own > 0f ? own : GroundSpeedsOf(player->Mount.MountId).Run;
    }

    /// <summary>
    /// The speed a flight or a mounted dive runs at now: the table's 20 times the speed multiplier, which is the only
    /// per-character input LocalFlightStep (sub_141833290 0x141834350) reads. Any zone or mount bonus in flight reaches the
    /// client through the multiplier, a status or the server's override at TerritoryInfo + 0x34.
    /// </summary>
    /// <returns>The speed, per second.</returns>
    public static float ReadFlightRunSpeed() => Flight.Run * MovementSpeedHelper.ReadSpeedMultiplier();
}

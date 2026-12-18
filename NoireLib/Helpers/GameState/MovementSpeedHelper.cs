using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using StatusRow = Lumina.Excel.Sheets.Status;

namespace NoireLib.Helpers;

/// <summary>The local player's movement speed as the client works it out: the speed percentage and the capped ground speed.</summary>
public static class MovementSpeedHelper
{
    /// <summary>The Status sheet's <c>ParamEffect</c> of a movement speed bonus such as Sprint or Peloton, its parameter the bonus.</summary>
    public const byte MovementSpeedParamEffect = 18;

    // The Rogue trait the bonus falls back to with no speed status up.
    private const uint FleetOfFootTrait = 93;

    // A status that holds every bonus back to 100.
    private const uint NoBonusStatus = 416;

    // The two casts the body moves slowly during, ActionManager.IsMovingSlowlyWhileCasting.
    private const uint SlowCastA = 29391;
    private const uint SlowCastB = 29402;

    /// <summary>
    /// How long the frame the client moves bodies by lasts, in seconds: the game's own <c>Framework.FrameDeltaTime</c>. Dalamud's
    /// update delta is rounded to the millisecond and drifts from it, enough to shift a jump's take-off by a frame.
    /// </summary>
    /// <returns>The frame time, 0 before the framework exists.</returns>
    public static unsafe float ReadFrameSeconds()
    {
        var framework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance();
        return framework == null ? 0f : framework->FrameDeltaTime;
    }

    /// <summary>
    /// The local player's speed percentage, <c>RepresentationContainer.CalculateMovementSpeedMultiplier</c> times 100. Allocates
    /// nothing, so it can be read every frame.
    /// </summary>
    /// <returns>The percentage, 100 with no player loaded.</returns>
    public static int ReadSpeedPercent()
    {
        Span<MovementSpeedStatus> statuses = stackalloc MovementSpeedStatus[MaxStatuses];
        return ReadInto(statuses, out var count, out var scalars) ? Percent(statuses[..count], scalars) : 100;
    }

    /// <summary>
    /// Reads everything the local player's speed percentage is worked out from, so it can be worked out again for another set
    /// of statuses, a status run out or one still to come.
    /// </summary>
    /// <returns>The factors, or null with no player loaded.</returns>
    public static MovementSpeedFactors? ReadFactors()
    {
        Span<MovementSpeedStatus> statuses = stackalloc MovementSpeedStatus[MaxStatuses];
        if (!ReadInto(statuses, out var count, out var scalars))
            return null;

        return new MovementSpeedFactors
        {
            Statuses = statuses[..count].ToArray(),
            Mounted = scalars.Mounted,
            Carrying = scalars.Carrying,
            TransformationBonus = scalars.Shape,
            TraitBonus = scalars.Trait,
            SlowCast = scalars.SlowCast,
        };
    }

    /// <summary>
    /// The speed percentage the client works out from a set of factors, <c>RepresentationContainer.CalculateMovementSpeedMultiplier</c>
    /// (0x1408D6E40) over <c>StatusManager.CalculateMovementSpeedModifier</c> (0x1408A8910) times 100.
    /// </summary>
    /// <param name="factors">The factors, as <see cref="ReadFactors"/> reads them or with statuses added or taken away.</param>
    /// <returns>The percentage, never below zero.</returns>
    public static int PercentOf(MovementSpeedFactors factors)
    {
        ArgumentNullException.ThrowIfNull(factors);
        var list = factors.Statuses;
        Span<MovementSpeedStatus> statuses = list.Count <= MaxStatuses ? stackalloc MovementSpeedStatus[list.Count] : new MovementSpeedStatus[list.Count];
        for (var i = 0; i < list.Count; i++)
            statuses[i] = list[i];

        return Percent(statuses, new Scalars(factors.Mounted, factors.Carrying, factors.TransformationBonus, factors.TraitBonus, factors.SlowCast));
    }

    // StatusManager.Status holds 60; a projection's own lists stay under this.
    private const int MaxStatuses = 64;

    // Everything but the statuses the rule reads.
    private readonly record struct Scalars(bool Mounted, bool Carrying, int? Shape, short? Trait, bool SlowCast);

    // The local player's statuses into a buffer, and the rest of what the rule reads; false with no player loaded.
    private static unsafe bool ReadInto(Span<MovementSpeedStatus> into, out int count, out Scalars scalars)
    {
        count = 0;
        scalars = default;
        if (!CharacterHelper.IsPlayerLoaded)
            return false;

        var control = Control.Instance();
        var player = control == null ? null : control->LocalPlayer;
        if (player == null)
            return false;

        var manager = &player->StatusManager;
        for (var i = 0; i < manager->NumValidStatuses && count < into.Length; i++)
        {
            var status = manager->Status[i];
            if (status.StatusId == 0)
                continue;

            var effect = ExcelSheetHelper.TryGetRow<StatusRow>(status.StatusId, out var row) && row is { } sheet ? sheet.ParamEffect : (byte)0;
            into[count++] = new MovementSpeedStatus(status.StatusId, (short)status.Param, effect, status.RemainingTime);
        }

        int? shapeBonus = null;
        if (player->TransformationId != 0 && ExcelSheetHelper.TryGetRow<Transformation>((ushort)player->TransformationId, out var shape)
            && shape is { } form && form.Unknown0 is not (0 or 4 or 5 or 6))
        {
            shapeBonus = form.Unknown4;
        }

        short? traitBonus = !InPvP() && TraitUnlocked(FleetOfFootTrait, out var trait) ? trait : null;
        var cast = player->GetCastInfo();
        var spell = cast == null ? 0u : ActionManager.GetSpellIdForAction((ActionType)cast->ActionType, cast->ActionId);
        scalars = new Scalars(player->Mount.MountId != 0, player->Mode == CharacterModes.Carrying, shapeBonus, traitBonus, spell is SlowCastA or SlowCastB);
        return true;
    }

    private static int Percent(ReadOnlySpan<MovementSpeedStatus> statuses, in Scalars scalars)
    {
        var percent = StatusPercent(statuses, scalars);
        if (percent > 100)
        {
            foreach (var status in statuses)
            {
                if (status.StatusId == NoBonusStatus)
                {
                    percent = 100;
                    break;
                }
            }
        }

        if (scalars.SlowCast)
            percent -= 50;

        // TerritoryInfo +0x34, set by ActorControl 27, replaces the percentage with 100 times itself; ClientStructs names no field there.
        return Math.Max(0, percent);
    }

    /// <summary>The local player's speed multiplier, <see cref="ReadSpeedPercent"/> over 100.</summary>
    /// <returns>The multiplier, 1 with no player loaded.</returns>
    public static float ReadSpeedMultiplier() => ReadSpeedPercent() / 100f;

    /// <summary>The ground speed the client ramps toward for a direction class, <c>Character.MoveController</c> + 500.</summary>
    /// <param name="move">The <c>MoveControl</c> row in force.</param>
    /// <param name="runSpeed">The controller's run speed, the row's ground speed on foot.</param>
    /// <param name="directionClass">1 to 4 ahead and turning, 5 and 6 strafing, 7 backpedalling, 0 standing.</param>
    /// <param name="walking">Whether the walk toggle is on.</param>
    /// <param name="multiplier">The speed multiplier, <see cref="ReadSpeedMultiplier"/>.</param>
    /// <returns>The capped speed, zero for a class outside 1 to 7.</returns>
    public static float MaxGroundSpeed(MoveControl move, float runSpeed, int directionClass, bool walking, float multiplier)
    {
        var column = directionClass switch
        {
            7 => move.BackpedalSpeed,
            >= 1 and <= 4 => walking ? move.RpWalkTurnSpeed : runSpeed,
            5 or 6 => walking ? move.RpWalkStrafeSpeed : runSpeed,
            _ => 0f,
        };

        return column * multiplier;
    }

    // StatusManager.CalculateMovementSpeedModifier: 100 less the slowing statuses, plus the largest speed bonus (on foot only, or the
    // Rogue trait with none up), less the largest ParamEffect 38 penalty. Carrying keeps no bonus.
    private static int StatusPercent(ReadOnlySpan<MovementSpeedStatus> statuses, in Scalars scalars)
    {
        var mounted = scalars.Mounted;
        var carrying = scalars.Carrying;
        var percent = 100;
        var bonus = 0;
        var found = false;
        var penalty = 0;
        foreach (var status in statuses)
        {
            var param = status.Param;
            switch (status.ParamEffect)
            {
                case 1:
                    percent -= param;
                    break;
                case MovementSpeedParamEffect:
                    if (!mounted)
                        Raise(ref bonus, ref found, param);

                    break;
                case 24:
                    percent -= (byte)param;
                    break;
                case 37:
                    if (!carrying)
                        percent += param;

                    break;
                case 38:
                    penalty = Math.Max(penalty, param);
                    break;
                default:
                    if (status.StatusId is 1640 or 2322)
                        Raise(ref bonus, ref found, param);
                    else if (status.StatusId is 3162 or 3180 && !mounted)
                        Raise(ref bonus, ref found, 50);

                    break;
            }
        }

        if (!mounted)
        {
            if (scalars.Shape is { } shape)
                bonus = shape;
            else if (!found && scalars.Trait is { } trait)
                bonus = trait;
        }

        return (carrying ? percent : percent + bonus) - penalty;
    }

    // The first bonus met sets it, each later one only raises it.
    private static void Raise(ref int bonus, ref bool found, int value)
    {
        bonus = found ? Math.Max(bonus, value) : value;
        found = true;
    }

    // Character.IsInPvP: the territory's BattalionMode is 4 or 5. Its duel test in territory 250 reads PvPDuelManager fields
    // ClientStructs does not name.
    private static unsafe bool InPvP()
    {
        var game = GameMain.Instance();
        if (game == null)
            return false;

        var territory = game->CurrentTerritoryTypeId != 0 ? game->CurrentTerritoryTypeId : game->TransitionTerritoryTypeId;
        return ExcelSheetHelper.TryGetRow<TerritoryType>(territory, out var row) && row is { } found && found.BattalionMode is 4 or 5;
    }

    // PlayerState.IsTraitUnlocked for the current class and its synced level. Its ContentsReplay branch, which reads the idle
    // camera's target, is left out.
    private static unsafe bool TraitUnlocked(uint traitId, out short value)
    {
        value = 0;
        var state = PlayerState.Instance();
        var ui = UIState.Instance();
        if (state == null || ui == null || !ExcelSheetHelper.TryGetRow<Trait>(traitId, out var row) || row is not { } trait)
            return false;

        // The client reads the category at byte 15, Lumina's Unknown_70; Lumina's ClassJobCategory column is byte 17.
        var category = (uint)trait.Unknown_70;
        var job = (uint)state->CurrentClassJobId;
        if (category == 0 || !ExcelSheetHelper.TryGetRow<ClassJob>(job, out var jobRow) || jobRow is not { } classJob
            || !ClassJobHelper.CategoryIncludes(category, job) || state->GetClassJobLevel((int)job, true) < trait.Level)
        {
            return false;
        }

        value = trait.Value;
        var quest = trait.Quest.RowId;
        if (classJob.ClassJobCategory.RowId is 30 or 31)
        {
            if (GameMain.IsInPvPArea())
                return false;

            return quest == 0 || InTerritoryUse(31) || ui->IsUnlockLinkUnlockedOrQuestCompleted(quest, 0, true);
        }

        if (quest == 0)
            return true;

        return quest >= 0x10000
            ? ui->IsUnlockLinkUnlocked(245) || QuestManager.IsQuestComplete(quest)
            : ui->IsUnlockLinkUnlocked(quest);
    }

    private static unsafe bool InTerritoryUse(uint use)
    {
        var game = GameMain.Instance();
        return game != null && ExcelSheetHelper.TryGetRow<TerritoryType>(game->CurrentTerritoryTypeId, out var row) && row is { } found
            && found.TerritoryIntendedUse.RowId == use;
    }
}

/// <summary>One status on the local player as the speed rule reads it.</summary>
/// <param name="StatusId">The Status row.</param>
/// <param name="Param">The status's parameter, which the server sends: the percentage a speed bonus adds.</param>
/// <param name="ParamEffect">The Status sheet's <c>ParamEffect</c>, <see cref="MovementSpeedHelper.MovementSpeedParamEffect"/> for a speed bonus.</param>
/// <param name="RemainingSeconds">
/// The status's remaining time as the client counts it down (<c>StatusManager.Update</c> 0x1408A45F0 takes the frame time off
/// and stops at zero). Zero is a status with no end the client knows of: one with no timer, or one run out whose removal the
/// server has not sent yet.
/// </param>
public readonly record struct MovementSpeedStatus(uint StatusId, short Param, byte ParamEffect, float RemainingSeconds);

/// <summary>Everything the client works the local player's speed percentage out from, <see cref="MovementSpeedHelper.PercentOf"/>.</summary>
public sealed record MovementSpeedFactors
{
    /// <summary>The player's statuses, every one of them.</summary>
    public IReadOnlyList<MovementSpeedStatus> Statuses { get; init; } = [];

    /// <summary>Whether the player is mounted, which keeps the ParamEffect 18 bonuses, the transformation and the trait out.</summary>
    public bool Mounted { get; init; }

    /// <summary>Whether the player carries something, <c>CharacterModes.Carrying</c>, which keeps every bonus out.</summary>
    public bool Carrying { get; init; }

    /// <summary>The bonus a transformation replaces every other one with, the Transformation row's own, or null.</summary>
    public int? TransformationBonus { get; init; }

    /// <summary>The Rogue trait's bonus when the class has it and the zone is not PvP, taken with no speed status up; null otherwise.</summary>
    public short? TraitBonus { get; init; }

    /// <summary>Whether one of the two casts the body moves slowly during is being cast, which takes 50 off.</summary>
    public bool SlowCast { get; init; }

    /// <summary>Whether a status is among <see cref="Statuses"/>.</summary>
    /// <param name="statusId">The Status row.</param>
    /// <returns>Whether it is up.</returns>
    public bool Has(uint statusId)
    {
        foreach (var status in Statuses)
        {
            if (status.StatusId == statusId)
                return true;
        }

        return false;
    }
}

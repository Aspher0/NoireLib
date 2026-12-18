using Lumina;
using Lumina.Excel.Sheets;
using NoireLib.Animations.PapFormat.Tmb;
using System.IO;

namespace NoireLib.Helpers;

/// <summary>
/// How long the client's movement transitions play, read from the game's files: the timelines the client starts on a
/// take-off, a landing, a dive and a surfacing, and the mount summon's cast. The client's movement does not wait on them;
/// they are how long each transition shows.
/// </summary>
public static class TransitionTimeHelper
{
    /// <summary>ActionTimeline row 4051, <c>flying_mount/takeoff</c>, which TryStartFlying (sub_14183A3F0) plays.</summary>
    public const uint TakeOffTimeline = 4051;

    /// <summary>ActionTimeline row 4050, <c>flying_mount/landing</c>, which a flight's landing plays (sub_14180C2E0).</summary>
    public const uint LandingTimeline = 4050;

    /// <summary>ActionTimeline row 4982 (0x1376), <c>normal/swim_dive_start</c>, which TryDiveIn (sub_141838D70) plays.</summary>
    public const uint DiveTimeline = 4982;

    /// <summary>ActionTimeline row 4984 (0x1378), <c>normal/swim_rise_start</c>, which TrySurface (sub_141838FA0 0x1418391F1) plays.</summary>
    public const uint SurfaceTimeline = 4984;

    /// <summary>
    /// The Action row a mount's summon casts: ActionManager.GetSpellIdForAction (0x1408DF7A8) maps every mount to it, and
    /// GetAdjustedCastTime (0x1408DE20C) leaves its cast unscaled for its ActionCategory 5.
    /// </summary>
    public const uint MountSummonAction = 4;

    /// <summary>The frames per second a timeline's TMDH length counts in.</summary>
    public const float TimelineFramesPerSecond = 30f;

    /// <summary>How long an ActionTimeline row plays: the TMDH length of <c>chara/action/{Key}.tmb</c> over 30.</summary>
    /// <param name="game">The game's data.</param>
    /// <param name="row">The ActionTimeline row.</param>
    /// <returns>The length in seconds, or null when the row or its file cannot be read.</returns>
    public static float? TimelineSeconds(GameData game, uint row)
    {
        var sheet = game.GetExcelSheet<ActionTimeline>();
        if (sheet == null || !sheet.TryGetRow(row, out var timeline))
            return null;

        var key = timeline.Key.ExtractText();
        if (string.IsNullOrEmpty(key) || game.GetFile($"chara/action/{key}.tmb") is not { } file)
            return null;

        using var reader = new BinaryReader(new MemoryStream(file.Data));
        return new TmbFile(reader).HeaderTmdh.GetLength() / TimelineFramesPerSecond;
    }

    /// <summary>How long a mount's summon casts: the <see cref="MountSummonAction"/> row's <c>Cast100ms</c>.</summary>
    /// <param name="game">The game's data.</param>
    /// <returns>The cast in seconds, or null when the row cannot be read.</returns>
    public static float? MountSummonSeconds(GameData game)
    {
        var sheet = game.GetExcelSheet<Action>();
        return sheet != null && sheet.TryGetRow(MountSummonAction, out var action) ? action.Cast100ms / 10f : null;
    }
}

using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;

namespace NoireLib.Helpers;

public static unsafe partial class HousingHelper
{
    // The game's own formats for the scene a furnishing spawns, keyed by the sheet's model key.
    private const string IndoorScenePath = "bgcommon/hou/indoor/general/{0:D4}/asset/fun_b0_m{0:D4}.sgb";
    private const string OutdoorScenePath = "bgcommon/hou/outdoor/general/{0:D4}/asset/gar_b0_m{0:D4}.sgb";

    /// <summary>Reads every housing item the game can place, with the scene file each one spawns, sorted by name.</summary>
    /// <param name="outdoor">True for yard items (HousingYardObject), false for interior furnishings (HousingFurniture).</param>
    /// <returns>The items whose scene file exists in the archives. Empty when the sheet is missing.</returns>
    public static IReadOnlyList<HousingFurnishing> ReadFurnishings(bool outdoor)
    {
        return SafeExecutor.ExecuteSafely(() =>
        {
            var items = new List<HousingFurnishing>();
            if (outdoor)
            {
                var sheet = ExcelSheetHelper.GetSheet<HousingYardObject>();
                if (sheet != null)
                {
                    foreach (var row in sheet)
                        AddFurnishing(items, row.Item.RowId, row.ModelKey, OutdoorScenePath, outdoor: true);
                }
            }
            else
            {
                var sheet = ExcelSheetHelper.GetSheet<HousingFurniture>();
                if (sheet != null)
                {
                    foreach (var row in sheet)
                        AddFurnishing(items, row.Item.RowId, row.ModelKey, IndoorScenePath, outdoor: false);
                }
            }

            items.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCulture));
            return (IReadOnlyList<HousingFurnishing>)items;
        }, Array.Empty<HousingFurnishing>()) ?? Array.Empty<HousingFurnishing>();
    }

    private static void AddFurnishing(List<HousingFurnishing> into, uint itemId, ushort modelKey, string format, bool outdoor)
    {
        if (itemId == 0 || modelKey == 0 || !ExcelSheetHelper.TryGetRow<Item>(itemId, out var item) || item is not { } row)
            return;

        var name = row.Name.ExtractText();
        var path = string.Format(System.Globalization.CultureInfo.InvariantCulture, format, modelKey);
        if (name.Length == 0 || !NoireService.DataManager.FileExists(path))
            return;

        into.Add(new HousingFurnishing(itemId, name, modelKey, path, outdoor));
    }
}

using System.Collections.Generic;
using Server.Items;

namespace Server.Misc;

/// <summary>Keeps portals that came after the shard's era out of its world.</summary>
public static class EraPortals
{
    // The portals TelGen and Decorate would put in every world, with the era each came in: Khaldun (Publish 7, October
    // 2000), Felucca's dungeon shortcuts and star room (Publish 16, July 2002) and the 2005 map strip (Heartwood etc.).
    private static readonly (Rectangle2D Area, Expansion Era)[] _portalEras =
    {
        (new(5381, 1284, 247, 225), Expansion.UOR),
        (new(5443, 2325, 1, 1), Expansion.LBR), (new(5996, 2367, 1, 1), Expansion.LBR), (new(6053, 2407, 1, 1), Expansion.LBR),
        (new(6080, 2340, 1, 1), Expansion.LBR), (new(5503, 3971, 1, 1), Expansion.LBR), (new(5731, 3420, 1, 1), Expansion.LBR),
        (new(5265, 683, 1, 1), Expansion.LBR), (new(5265, 669, 1, 1), Expansion.LBR), (new(5506, 814, 1, 1), Expansion.LBR),
        (new(5506, 817, 1, 1), Expansion.LBR), (new(5145, 973, 1, 1), Expansion.LBR), (new(5140, 973, 1, 1), Expansion.LBR),
        (new(5682, 1440, 1, 1), Expansion.LBR), (new(5682, 1437, 1, 1), Expansion.LBR), (new(5360, 1540, 1, 1), Expansion.LBR),
        (new(5356, 1540, 1, 1), Expansion.LBR), (new(5140, 1773, 1, 1), Expansion.LBR), (new(5172, 1589, 1, 1), Expansion.LBR),
        (new(6144, 0, 1024, 4096), Expansion.ML)
    };

    /// <summary>Whether a teleporter between these two places came after this shard's era.</summary>
    public static bool IsLater(Point3D from, Point3D to)
    {
        foreach (var (area, era) in _portalEras)
        {
            if (era > Core.Expansion && (area.Contains(from) || area.Contains(to)))
            {
                return true;
            }
        }

        return false;
    }

    // The Static is Heartwood's visible entrance in the Yew woods, placed by Decorate
    public static bool IsLater(Item item) =>
        item is Teleporter teleporter
            ? IsLater(teleporter.Location, teleporter.PointDest)
            : !Core.ML && item is Static { ItemID: 0x3967, X: 535, Y: 992 };

    public static void Configure() => CommandSystem.Register("EraPortals", AccessLevel.Developer, OnCommand);

    // For worlds built before TelGen and Decorate left later portals out (the panel's button)
    private static void OnCommand(CommandEventArgs e) =>
        e.Mobile.SendMessage($"EraPortals: removed {RemoveLater()} later-era portals.");

    public static int RemoveLater()
    {
        var doomed = new List<Item>();
        foreach (var item in World.Items.Values)
        {
            if (item.Parent == null && (item.Map == Map.Felucca || item.Map == Map.Trammel) && IsLater(item))
            {
                doomed.Add(item);
            }
        }

        foreach (var item in doomed)
        {
            item.Delete();
        }

        return doomed.Count;
    }
}

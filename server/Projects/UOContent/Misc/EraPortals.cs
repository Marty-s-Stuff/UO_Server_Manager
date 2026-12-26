using System.Collections.Generic;
using Server.Items;

namespace Server.Misc;

/// <summary>Keeps portals and decoration that came after the shard's era out of its world.</summary>
public static class EraPortals
{
    private static readonly Rectangle2D _khaldun = new(5381, 1284, 247, 225);

    // The portals TelGen and Decorate would put in every world, with the era each came in: Khaldun (Publish 7, October
    // 2000), Felucca's dungeon shortcuts and star room (Publish 16, July 2002) and the 2005 map strip (Heartwood etc.).
    private static readonly (Rectangle2D Area, Expansion Era)[] _portalEras =
    {
        (_khaldun, Expansion.UOR),
        (new(5443, 2325, 1, 1), Expansion.LBR), (new(5996, 2367, 1, 1), Expansion.LBR), (new(6053, 2407, 1, 1), Expansion.LBR),
        (new(6080, 2340, 1, 1), Expansion.LBR), (new(5503, 3971, 1, 1), Expansion.LBR), (new(5731, 3420, 1, 1), Expansion.LBR),
        (new(5265, 683, 1, 1), Expansion.LBR), (new(5265, 669, 1, 1), Expansion.LBR), (new(5506, 814, 1, 1), Expansion.LBR),
        (new(5506, 817, 1, 1), Expansion.LBR), (new(5145, 973, 1, 1), Expansion.LBR), (new(5140, 973, 1, 1), Expansion.LBR),
        (new(5682, 1440, 1, 1), Expansion.LBR), (new(5682, 1437, 1, 1), Expansion.LBR), (new(5360, 1540, 1, 1), Expansion.LBR),
        (new(5356, 1540, 1, 1), Expansion.LBR), (new(5140, 1773, 1, 1), Expansion.LBR), (new(5172, 1589, 1, 1), Expansion.LBR),
        (new(6144, 0, 1024, 4096), Expansion.ML)
    };

    // Decoration files (Data/Decoration/*/<name>.cfg) of places and quests that came later: Khaldun October 2000, the
    // champions and star room July 2002, the quests during 2002, Heartwood 2005. Every other file is for all eras.
    private static readonly Dictionary<string, Expansion> _decorationEras = new()
    {
        ["khaldun"] = Expansion.UOR, ["khaldun entrance"] = Expansion.UOR,
        ["_champion teleporters"] = Expansion.LBR, ["_star room"] = Expansion.LBR,
        ["solen matriarch quest"] = Expansion.LBR, ["study of solen quest"] = Expansion.LBR,
        ["ambitious solen queen quest"] = Expansion.LBR, ["witch apprentice quest"] = Expansion.LBR,
        ["uzeraan turmoil quest"] = Expansion.LBR, ["collector quest"] = Expansion.LBR,
        ["emino's undertaking quest"] = Expansion.SE, ["haochi's trials quest"] = Expansion.SE,
        ["heartwood"] = Expansion.ML
    };

    /// <summary>Whether a decoration file, by its name, holds a place or quest from after this shard's era.</summary>
    public static bool IsLaterDecoration(string file) =>
        _decorationEras.TryGetValue(file, out var era) && era > Core.Expansion ||
        // In the maps of client 6.0 and later old Haven lies in ruins: its furniture would stand in the open
        !Core.ML && !TileMatrix.Pre6000ClientSupport && file is ("haven" or "_haven additions");

    // Mondain's Legacy's places outside the strip, by map id: Twisted Weald, Bedlam, the Citadel, the Labyrinth and its door
    private static readonly (int MapId, Rectangle2D Area)[] _legacyAreas =
    [
        (2, new(2130, 1160, 105, 115)), (3, new(60, 1600, 155, 105)), (3, new(60, 1850, 140, 145)),
        (3, new(250, 1780, 240, 210)), (3, new(1735, 985, 12, 10))
    ];

    private static readonly Rectangle2D _seaMarket = new(4529, 2297, 47, 113);

    private static bool IsLegacyArea(Map map, Point3D p)
    {
        foreach (var (mapId, area) in _legacyAreas)
        {
            if (map?.MapID == mapId && area.Contains(p))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The places added in 2005: the map strip with Heartwood, Sanctuary, Prism of Light, and those above. The Sea Market came in 2010.</summary>
    public static bool IsLaterArea(Item item) =>
        !Core.HS && _seaMarket.Contains(item.Location) && (item.Map == Map.Felucca || item.Map == Map.Trammel) || !Core.ML && (item.X >= 6144 && (item.Map == Map.Felucca || item.Map == Map.Trammel) || IsLegacyArea(item.Map, item.Location));

    /// <summary>Whether a teleporter between these two places, on this map, came after this shard's era.</summary>
    public static bool IsLater(Map map, Point3D from, Point3D to)
    {
        // Khaldun opened on Felucca only
        if (!Core.ML && map == Map.Trammel && (_khaldun.Contains(from) || _khaldun.Contains(to)))
        {
            return true;
        }

        if (!Core.ML && (IsLegacyArea(map, from) || IsLegacyArea(map, to)))
        {
            return true;
        }

        foreach (var (area, era) in _portalEras)
        {
            if (era > Core.Expansion && (area.Contains(from) || area.Contains(to)))
            {
                return true;
            }
        }

        return false;
    }

    // The Static is Heartwood's visible entrance in the Yew woods, placed by Decorate. The moongates are those of the
    // star room, Buccaneer's Den (March 2001) and New Haven (2007); MoonGen leaves the last two out itself.
    public static bool IsLater(Item item) =>
        item switch
        {
            Teleporter teleporter                      => IsLater(teleporter.Map, teleporter.Location, teleporter.PointDest),
            Static { ItemID: 0x3967, X: 535, Y: 992 }  => !Core.ML,
            PublicMoongate { X: 3450, Y: 2677 }        => EraPacks.Before(Expansion.ML),
            PublicMoongate { X: 2711, Y: 2234 }        => EraPacks.BeforeThirdDawn,
            PublicMoongate { X: 5153, Y: 1760 }        => EraPacks.Before(Expansion.LBR),
            _                                          => false
        };

    public static void Configure() => CommandSystem.Register("EraPortals", AccessLevel.Developer, OnCommand);

    // For worlds built before TelGen and Decorate left later portals out (the panel's button)
    private static void OnCommand(CommandEventArgs e) =>
        e.Mobile.SendMessage($"EraPortals: removed {RemoveLater()} later-era portals.");

    public static int RemoveLater()
    {
        var doomed = new List<Item>();
        foreach (var item in World.Items.Values)
        {
            if (item.Parent == null && IsLater(item))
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

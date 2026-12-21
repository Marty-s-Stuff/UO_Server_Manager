using System;
using System.Collections.Generic;
using System.Text.Json;
using Server.Accounting;
using Server.Misc;

namespace Server.ClaudeUO;

/// <summary>
/// The shard's part of the public My UO page (/myuo on the sign-up site): a character's paperdoll, looked up by
/// name over the control channel. Staff characters never show; offline characters do, in the
/// gear they logged out in.
/// </summary>
public static class MyUO
{
    private const int MaxMatches = 5;

    /// <summary>Control "paperdoll &lt;name&gt;" (game thread): exact name matches first, then names starting with it.</summary>
    public static string Paperdoll(string name)
    {
        name = name.Trim();
        var exact = new List<Mobile>();
        var partial = new List<Mobile>();
        if (name.Length > 0)
        {
            // accounts, not World.Mobiles: a few characters each instead of every creature in the world
            foreach (var account in Accounts.GetAccounts())
            {
                if (account is not Account a || a.AccessLevel > AccessLevel.Player)
                {
                    continue;
                }

                for (var i = 0; i < a.Length; i++)
                {
                    var m = a[i];
                    if (m == null || m.Deleted || m.AccessLevel > AccessLevel.Player || m.Name == null)
                    {
                        continue;
                    }

                    if (m.Name.InsensitiveEquals(name))
                    {
                        exact.Add(m);
                    }
                    else if (m.Name.InsensitiveStartsWith(name))
                    {
                        partial.Add(m);
                    }
                }
            }
        }

        exact.AddRange(partial);
        var found = new List<object>();
        for (var i = 0; i < exact.Count && i < MaxMatches; i++)
        {
            found.Add(Describe(exact[i]));
        }

        return JsonSerializer.Serialize(found);
    }

    private static object Describe(Mobile m)
    {
        var items = new List<object>();
        AddWorn(items, 0x0B, m.HairItemID, m.HairHue);       // hair and beard aren't items in ModernUO
        AddWorn(items, 0x10, m.FacialHairItemID, m.FacialHairHue);

        foreach (var item in m.Items)
        {
            var layer = (int)item.Layer;
            // paperdoll layers only: no backpack (0x15), mount, bank or shop layers
            if (layer is >= 1 and <= 0x18 and not 0x15)
            {
                AddWorn(items, layer, item.ItemID, item.Hue);
            }
        }

        return new
        {
            name = m.Name,
            title = Titles.ComputeTitle(m, m), // the paperdoll's own text, titles included
            female = m.Female,
            hue = m.Hue,
            online = m.NetState != null,
            items
        };
    }

    // The page turns the item ID into its paperdoll picture (art/equip.json, exported from the client files the way the
    // client picks it); ModernUO's ItemData.Animation is a different tiledata field, so it can't be used for that.
    private static void AddWorn(List<object> items, int layer, int itemId, int hue)
    {
        if (itemId > 0)
        {
            items.Add(new { layer, id = itemId, hue });
        }
    }
}

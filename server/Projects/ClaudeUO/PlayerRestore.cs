using System;
using System.Collections.Generic;
using System.IO;
using Server.Accounting;
using Server.Items;

namespace Server.ClaudeUO;

/// <summary>
/// Restore one player from a backup without rolling back the world. Export runs in the host's throwaway copy of the
/// backup (VerifyMode with "claudeuo.exportCharacter"): it writes what the character wore and carried and their bank,
/// each item as its own saved bytes, plus their stats and skills. Import runs in the live shard (control channel
/// "restoreplayer"): every item gets a new serial, links inside the package follow the new serials, and everything
/// lands in one bag in the character's bank. Nothing they have now is touched.
/// </summary>
public static class PlayerRestore
{
    private const int Version = 1;

    // Where a top-level item was in the backup; nested items are written as Inside.
    private enum Place : byte
    {
        Inside,
        Worn,
        Backpack,
        Bank
    }

    /// <summary>Must run on the game loop. "Name", or "Name@account" when two characters share the name.</summary>
    public static string Export(string who, string file)
    {
        var mobile = Find(who);
        var items = new List<(Item Item, Place Place)>();
        var pack = mobile.Backpack;
        var bank = mobile.FindBankNoCreate();
        foreach (var item in mobile.Items)
        {
            if (item != pack && item != bank && item.Layer != Layer.Mount && !item.IsVirtualItem)
            {
                Collect(item, Place.Worn, items);
            }
        }

        foreach (var item in pack?.Items ?? [])
        {
            Collect(item, Place.Backpack, items);
        }

        foreach (var item in bank?.Items ?? [])
        {
            Collect(item, Place.Bank, items);
        }

        var writer = new BufferWriter(true);
        writer.Write(Version);
        writer.Write(mobile.Serial);
        writer.Write(pack?.Serial ?? Serial.Zero);
        writer.Write(bank?.Serial ?? Serial.Zero);
        writer.Write(mobile.RawStr);
        writer.Write(mobile.RawDex);
        writer.Write(mobile.RawInt);
        writer.Write(mobile.Fame);
        writer.Write(mobile.Karma);
        writer.Write(mobile.Skills.Length);
        for (var i = 0; i < mobile.Skills.Length; i++)
        {
            writer.Write(mobile.Skills[i].BaseFixedPoint);
        }

        writer.Write(items.Count);
        foreach (var (item, place) in items)
        {
            var body = new BufferWriter(true);
            item.Serialize(body);
            writer.Write(item.Serial);
            writer.Write(item.GetType());
            writer.Write((byte)place);
            writer.Write((int)body.Position);
            writer.Write(body.Buffer.AsSpan(0, (int)body.Position));
        }

        File.WriteAllBytes(file, writer.Buffer.AsSpan(0, (int)writer.Position).ToArray());
        return $"{mobile.Name}: {items.Count} items";
    }

    private static void Collect(Item item, Place place, List<(Item, Place)> items)
    {
        items.Add((item, place));
        foreach (var child in item.Items)
        {
            Collect(child, Place.Inside, items);
        }
    }

    // Accounts, not World.Mobiles: a few characters each instead of every creature in the world.
    private static Mobile Find(string who)
    {
        var at = who.LastIndexOf('@');
        var name = (at > 0 ? who[..at] : who).Trim();
        var accountName = at > 0 ? who[(at + 1)..].Trim() : null;
        var found = new List<Mobile>();
        foreach (var account in Accounts.GetAccounts())
        {
            if (accountName != null && !account.Username.InsensitiveEquals(accountName))
            {
                continue;
            }

            for (var i = 0; i < account.Length; i++)
            {
                if (account[i] is { Deleted: false, Player: true } m && m.Name.InsensitiveEquals(name))
                {
                    found.Add(m);
                }
            }
        }

        return found.Count switch
        {
            1 => found[0],
            0 => throw new InvalidOperationException($"no character named {name} in that backup"),
            _ => throw new InvalidOperationException(
                $"{found.Count} characters are named {name}; type it as {name}@<account> ({string.Join(", ", found.ConvertAll(m => m.Account?.Username))})")
        };
    }

    /// <summary>
    /// Must run on the game loop. Puts a package from Export into a new bag in its character's bank; with skills, also
    /// sets their stats, fame, karma and skills back. All or nothing: a package that doesn't read leaves no items behind.
    /// </summary>
    public static string Import(string file, string label, bool skills)
    {
        BufferReader reader;
        try
        {
            reader = new BufferReader(File.ReadAllBytes(file));
        }
        catch (IOException e)
        {
            return $"error the package can't be read: {e.Message}";
        }

        if (reader.ReadInt() != Version)
        {
            return "error the package is from another version";
        }

        if (World.FindMobile(reader.ReadSerial()) is not { Deleted: false } mobile)
        {
            return "error that character no longer exists on this shard";
        }

        var oldPack = reader.ReadSerial();
        var oldBank = reader.ReadSerial();
        int str = reader.ReadInt(), dex = reader.ReadInt(), intel = reader.ReadInt(), fame = reader.ReadInt(), karma = reader.ReadInt();
        var skillValues = new int[reader.ReadInt()];
        for (var i = 0; i < skillValues.Length; i++)
        {
            skillValues[i] = reader.ReadInt();
        }

        // Every item first gets its new serial, so links between them can follow it while they read their data.
        // Backpack and bank items read a throwaway bag as their parent, not the live character: some items (clothing's
        // stat bonuses) act on a Mobile parent while they load. A missing pack or bank was saved as Serial.Zero, which
        // stands for "nobody" everywhere else, so it is never mapped.
        var count = reader.ReadInt();
        var entries = new List<(Item Item, Place Place, byte[] Data)>(count);
        var holding = new Bag();
        var serials = new Dictionary<Serial, Serial>();
        foreach (var old in new[] { oldPack, oldBank })
        {
            if (old != Serial.Zero)
            {
                serials[old] = holding.Serial;
            }
        }

        try
        {
            for (var i = 0; i < count; i++)
            {
                var old = reader.ReadSerial();
                var type = reader.ReadType() ?? throw new InvalidDataException("an item's type is not in this build");
                var place = (Place)reader.ReadByte();
                var data = new byte[reader.ReadInt()];
                reader.Read(data);

                var item = (Item)Activator.CreateInstance(type, World.NewItem)!;
                World.AddEntity(item);
                serials[old] = item.Serial;
                entries.Add((item, place, data));
            }

            foreach (var (item, _, data) in entries)
            {
                var itemReader = new RenumberingReader(data, serials);
                item.Deserialize(itemReader);

                // A worn item loads as worn by the character, without being in its item list. Listed at once, any later
                // move or delete (also on failure below) goes through Mobile.RemoveItem, whose OnRemoved takes back
                // whatever it applied while loading (clothing's stat bonuses).
                if (item.Parent == mobile)
                {
                    mobile.Items.Add(item);
                }

                if (itemReader.Position != data.Length)
                {
                    throw new InvalidDataException($"{item.GetType().Name} read {itemReader.Position} of its {data.Length} bytes");
                }
            }
        }
        catch (Exception e)
        {
            foreach (var (item, _, _) in entries)
            {
                item.Delete();
            }

            holding.Delete();
            // Deleting listed worn items took their weight off totals they were never added to.
            mobile.UpdateTotals();
            return $"error the package didn't read, so nothing was restored: {e.Message}";
        }

        // AddItem moves each top-level item into the bag, which also carries its contents to the bag's map.
        var bag = new Bag { Name = $"Restored from backup {label}" };
        var worn = new Bag { Name = "What they wore" };
        bag.DropItem(worn);
        foreach (var (item, place, _) in entries)
        {
            item.ClearProperties();
            if (place == Place.Inside)
            {
                continue;
            }

            item.UpdateTotals();
            (place == Place.Worn ? worn : bag).DropItem(item);
        }

        holding.Delete();
        mobile.UpdateTotals();
        mobile.BankBox.DropItem(bag);
        if (skills)
        {
            mobile.RawStr = str;
            mobile.RawDex = dex;
            mobile.RawInt = intel;
            mobile.Fame = fame;
            mobile.Karma = karma;
            for (var i = 0; i < skillValues.Length && i < mobile.Skills.Length; i++)
            {
                mobile.Skills[i].BaseFixedPoint = skillValues[i];
            }
        }

        return $"ok restored {count} items to {mobile.Name}'s bank{(skills ? ", with their stats and skills" : "")}";
    }

    // Reads an item's saved data with every serial of the package swapped for its new one; any other serial (the
    // character, a house its key opens) is left as it was.
    private sealed class RenumberingReader(byte[] data, Dictionary<Serial, Serial> serials) : BufferReader(data), IGenericReader
    {
        public new Serial ReadSerial()
        {
            var serial = base.ReadSerial();
            return serials.TryGetValue(serial, out var renumbered) ? renumbered : serial;
        }
    }
}

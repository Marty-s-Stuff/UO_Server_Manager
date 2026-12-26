namespace Server;

/// <summary>
/// Opt-in "era packs" for a shard: Authentic plays like The Second Age (1999); Qol adds small conveniences on top;
/// Period plays like the shard's own era did, Renaissance or later. Set in the shard's modernuo.json; off unless switched on.
/// </summary>
public static class EraPacks
{
    public static readonly bool Authentic = ServerConfiguration.GetSetting("claudeuo.eraPack.authentic", false);

    // Needs Authentic: the conveniences extend its old-style menus and rules.
    public static readonly bool Qol = Authentic && ServerConfiguration.GetSetting("claudeuo.eraPack.qol", false);

    // Plays like the last calm state of the shard's own era. Not together with the 1999 rules.
    private static readonly bool _period =
        ServerConfiguration.GetSetting("claudeuo.eraPack.period", false) && !Authentic && Core.UOR;

    // 1 February 2001 (Publish 10)
    public static bool Renaissance => _period && !Core.UOTD;

    // 30 November 2001 (Publish 14)
    public static bool ThirdDawn => _period && Core.UOTD && !Core.LBR;

    /// <summary>Whether a pack leaves out what came with this expansion or during its years.</summary>
    /// <remarks>Authentic can be on whatever the shard's era, so what came after Age of Shadows also looks at the era.</remarks>
    public static bool Before(Expansion era) =>
        Authentic && era <= Expansion.AOS || (Authentic || _period) && Core.Expansion < era;

    /// <summary>For rules ModernUO doesn't have by itself: whether the period pack adds what came with this expansion.</summary>
    public static bool From(Expansion era) => _period && Core.Expansion >= era;

    public static bool Any => Authentic || _period;

    public static bool BeforeThirdDawn => Before(Expansion.UOTD);

    // Pet slots came with Publish 16, July 2002. The 1999 rules keep them, as their shards always had them.
    public static bool NoPetSlots => _period && !Core.LBR;

    // Felucca spawn files Authentic leaves out: areas opened after The Second Age (their creatures and bosses are not
    // 1999), and files whose spawners SecondAge.json already places in the same spots with the same creatures.
    private static readonly System.Collections.Generic.HashSet<string> _skippedFeluccaSpawnFiles =
        new(System.StringComparer.OrdinalIgnoreCase)
        {
            "Khaldun", "PrismOfLight", "Sanctuary", "PalaceOfParoxysmus", "BlightedGrove", "SolenHive", "PaintedCaves",
            "Wrong", // Juka and golems; the 1999 humanoids are in t2a/felucca/Wrong.json
            "BritainSewer", "Covetous", "Deceit", "Despise", "Destard", "Fire", "Hythloth", "Ice", "LostLands",
            "OrcCaves", "Reagents", "SeaLife", "Shame", "TerathanKeep", "TrinsicPassage"
        };

    /// <summary>
    /// The GenerateSpawners paths for the shared Felucca spawn files. With Authentic on, the later-era and
    /// duplicated files are left out, and the files with their 1999 replacements are added.
    /// </summary>
    public static System.Collections.Generic.IEnumerable<string> SharedFeluccaSpawnPaths()
    {
        if (!Authentic)
        {
            yield return "Data/Spawns/shared/felucca/**.json";
            if (!Core.LBR)
            {
                yield return "Data/Spawns/t2a/felucca/**.json"; // Wrong before the Juka; same ids, so it replaces theirs
            }

            yield break;
        }

        foreach (var file in System.IO.Directory.GetFiles(System.IO.Path.Combine(Core.BaseDirectory, "Data/Spawns/shared/felucca"), "*.json"))
        {
            var name = System.IO.Path.GetFileNameWithoutExtension(file);
            if (!_skippedFeluccaSpawnFiles.Contains(name))
            {
                yield return $"Data/Spawns/shared/felucca/{name}.json";
            }
        }

        yield return "Data/Spawns/t2a/SecondAge.json";
        yield return "Data/Spawns/t2a/felucca/**.json";
    }
}

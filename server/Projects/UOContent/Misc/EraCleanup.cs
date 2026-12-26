using System;
using System.Collections.Generic;
using Server.Engines.Spawners;
using Server.Maps;
using Server.Mobiles;

namespace Server.Misc;

// Takes later eras' creatures and NPCs off the spawners, and things off maps the era doesn't have. The Spawners
// button runs it on shards with an era pack; each name goes only where the shard's era is before its own.
public static class EraCleanup
{
    private static readonly Dictionary<string, Expansion> _eras = Build(
        // Khaldun, October 2000
        (Expansion.UOR, "Cursed GrimmochDrummel KhaldunSummoner KhaldunZealot LysanderGathenwale MorgBergen SpectralArmour TavaraSewel"),
        // During 2001: hair stylists (March), Savage Empire (May), special orcs and golems (first listed in October)
        (Expansion.UOTD, "CustomHairstylist Savage SavageRider SavageShaman OrcBomber OrcBrute orcscout Golem GolemController GargoyleDestroyer GargoyleEnforcer"),
        // During 2002: Juka, plague and bog creatures, solens, the Harrower and the quests' own people
        (Expansion.LBR, "JukaLord JukaMage JukaWarrior PlagueBeast PlagueBeastLord PlagueSpawn BogThing Bogling WhippingVine SwampDragon HordeMinion AntLion Beetle"),
        (Expansion.LBR, "BlackSolenInfiltratorQueen BlackSolenInfiltratorWarrior BlackSolenQueen BlackSolenWarrior BlackSolenWorker BlackSolenMatriarch BlackAmbitiousSolenQueen"),
        (Expansion.LBR, "RedSolenInfiltratorQueen RedSolenInfiltratorWarrior RedSolenQueen RedSolenWarrior RedSolenWorker RedSolenMatriarch RedAmbitiousSolenQueen Naturalist"),
        (Expansion.LBR, "HarrowerTentacles Grizelda Blackheart Uzeraan MansionGuard Schmendrick SchmendrickApprenticeCorpse"),
        (Expansion.LBR, "ElwoodMcCarrin AlbertaGiacco GabrielPiete Impresario TomasONeerlan"),
        // Absent from the October 2001 creature list, there in June 2002
        (Expansion.LBR, "MeerWarrior MeerMage MeerCaptain MeerEternal"),
        // No arrival date found, only that they were not there before: the sea horse was art without a creature in December 2002
        (Expansion.AOS, "SeaHorse Beekeeper"),
        // Likewise "art only" in the list of 13 December 2002
        (Expansion.AOS, "ArcaneDaemon ChaosDaemon Moloch Doppleganger Quagmire"),
        // Mondain's Legacy, 2005: its dungeons' creatures and Heartwood's elves
        (Expansion.ML, "Troglodyte Grobu Lurg CrystalDaemon CrystalHydra CrystalLatticeSeeker CrystalSeaSerpent CrystalVortex CrystalWisp Protector UnfrozenMummy"),
        (Expansion.ML, "Chiikkaha MougGuur Szavetra InterredGrizzle Putrefier Abscess Coil InsaneDryad Saliva Tangle Thrasher"),
        (Expansion.ML, "Alelle Daelas athialon Olaeni aneen Bolaevin Aluniol Rebinil abbein taellia vicaie mallew jothan alethanian Tyeelor")
    );

    private static Dictionary<string, Expansion> Build(params (Expansion Era, string Names)[] groups)
    {
        var eras = new Dictionary<string, Expansion>(StringComparer.OrdinalIgnoreCase);
        foreach (var (era, names) in groups)
        {
            foreach (var name in names.Split(' '))
            {
                eras.Add(name, era);
            }
        }

        return eras;
    }

    // The Authentic pack plays like 1999 whatever expansion the shard has
    private static bool IsLater(string name) =>
        _eras.TryGetValue(name, out var era) && era > (EraPacks.Authentic ? Expansion.T2A : Core.Expansion);

    public static void Configure() => CommandSystem.Register("EraCleanup", AccessLevel.Developer, OnCommand);

    private static void OnCommand(CommandEventArgs e)
    {
        // Copied first: deleting while walking World.Items would break the loop
        var spawners = new List<BaseSpawner>();
        foreach (var item in World.Items.Values)
        {
            if (item is BaseSpawner spawner)
            {
                spawners.Add(spawner);
            }
        }

        int entries = 0, emptied = 0;

        foreach (var spawner in spawners)
        {
            if (EraPortals.IsLaterArea(spawner))
            {
                spawner.Delete();
                emptied++;
                continue;
            }

            var removed = false;

            for (var i = spawner.Entries.Count - 1; i >= 0; i--)
            {
                if (IsLater(spawner.Entries[i].SpawnedName))
                {
                    spawner.RemoveEntry(spawner.Entries[i]);
                    entries++;
                    removed = true;
                }
            }

            if (removed && spawner.Entries.Count == 0)
            {
                spawner.Delete(); // also deletes what it spawned
                emptied++;
            }
        }

        // A shard built or moved from a fuller world can still hold decoration, spawners and NPCs on maps its era does not have.
        var offMap = 0;
        if (EraPacks.Authentic)
        {
            var maps = ExpansionInfo.CoreExpansion.MapSelectionFlags;
            var doomed = new List<IEntity>();

            foreach (var item in World.Items.Values)
            {
                if (item.Parent == null && item.Map != null && item.Map != Map.Internal &&
                    (!maps.Includes(item.Map.ToSelectionFlag()) || EraPortals.IsLater(item)))
                {
                    doomed.Add(item);
                }
            }

            foreach (var mobile in World.Mobiles.Values)
            {
                if (!mobile.Player && mobile is not BaseCreature { Controlled: true } && mobile.Map != null &&
                    mobile.Map != Map.Internal && !maps.Includes(mobile.Map.ToSelectionFlag()))
                {
                    doomed.Add(mobile);
                }
            }

            foreach (var entity in doomed)
            {
                if (!entity.Deleted)
                {
                    entity.Delete();
                    offMap++;
                }
            }
        }

        e.Mobile.SendMessage(
            $"EraCleanup: removed {entries} later-era entries, {emptied} spawners left empty or in later-era places and {offMap} later-era portals or things on maps this era does not have."
        );
    }
}

using ModernUO.Serialization;

namespace Server.Engines.CannedEvil;

/// <summary>A champion outside Felucca: always ready, not part of Felucca's rotation, and no way to the star room.</summary>
[SerializationGenerator(0)]
public partial class FacetChampionSpawn : ChampionSpawn
{
    [Constructible]
    public FacetChampionSpawn()
    {
    }

    public override bool HasStarRoomGate => false;
    public override bool AlwaysActive => true;
}

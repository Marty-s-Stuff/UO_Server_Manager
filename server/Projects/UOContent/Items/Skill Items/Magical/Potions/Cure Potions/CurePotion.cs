using ModernUO.Serialization;

namespace Server.Items;

[SerializationGenerator(0, false)]
public partial class CurePotion : BaseCurePotion
{
    private static readonly CureLevelInfo[] _oldLevelInfo =
    {
        new(Poison.Lesser, 1.00),  // 100% chance to cure lesser poison
        new(Poison.Regular, 0.75), //  75% chance to cure regular poison
        new(Poison.Greater, 0.50), //  50% chance to cure greater poison
        new(Poison.Deadly, 0.15)   //  15% chance to cure deadly poison
    };

    private static readonly CureLevelInfo[] _aosLevelInfo =
    {
        new(Poison.Lesser, 1.00),
        new(Poison.Regular, 0.95),
        new(Poison.Greater, 0.75),
        new(Poison.Deadly, 0.50),
        new(Poison.Lethal, 0.25)
    };

    // March 2012
    private static readonly CureLevelInfo[] _hsLevelInfo =
    {
        new(Poison.Lesser, 1.00),
        new(Poison.Regular, 0.95),
        new(Poison.Greater, 0.45),
        new(Poison.Deadly, 0.25),
        new(Poison.Lethal, 0.15)
    };

    [Constructible]
    public CurePotion() : base(PotionEffect.Cure)
    {
    }

    public override CureLevelInfo[] LevelInfo =>
        EraPacks.From(Expansion.HS) ? _hsLevelInfo : Core.AOS ? _aosLevelInfo : _oldLevelInfo;
}

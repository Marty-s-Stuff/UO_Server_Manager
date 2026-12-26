namespace Server.Systems.FeatureFlags;

/// <summary>
/// Static boolean flags for UOContent hot paths.
/// Values are synced by FeatureFlagManager when flags change.
/// </summary>
public static class ContentFeatureFlags
{
    public static bool VendorPurchase { get; set; } = true;
    public static bool VendorSell { get; set; } = true;
    public static bool PlayerVendors { get; set; } = true;
    public static bool HousePlacement { get; set; } = true;
    public static bool BoatPlacement { get; set; } = true;
    // Bulk order deeds came in late 2001, after both era packs, so they keep them off whatever the flag file says.
    private static bool _bulkOrders = true;
    public static bool BulkOrders { get => _bulkOrders && !EraPacks.BeforeThirdDawn; set => _bulkOrders = value; }
    // 1999 players had to use Detect Hidden themselves; no source dates passive detection, so Authentic keeps it off.
    private static bool _passiveDetectHidden = true;
    public static bool PassiveDetectHidden { get => _passiveDetectHidden && !EraPacks.Authentic; set => _passiveDetectHidden = value; }
    public static bool YoungPlayerSystem { get; set; } = true;
    public static bool BitmapPathfindingCache { get; set; } = true;
}

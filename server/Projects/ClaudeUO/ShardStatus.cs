using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Server.Accounting;
using Server.Network;

namespace Server.ClaudeUO;

/// <summary>
/// The health and status report behind the control channel's "status" command. Built on the game loop
/// (it reads NetState and World), then handed back to the channel thread as a finished JSON line.
/// </summary>
public static class ShardStatus
{
    private static DateTime? _lastSave;

    public static void Configure()
    {
        EventSink.WorldSave += () => _lastSave = Core.Now;
    }

    public static void Initialize()
    {
        // Before this run's first save, the newest save on disk is the last save.
        if (Directory.Exists(World.SavePath))
        {
            _lastSave = Directory.GetLastWriteTimeUtc(World.SavePath);
        }
    }

    internal sealed record Report(
        [property: JsonPropertyName("serverName")] string ServerName,
        [property: JsonPropertyName("expansion")] string Expansion,
        [property: JsonPropertyName("uptimeSeconds")] long UptimeSeconds,
        [property: JsonPropertyName("playersOnline")] int PlayersOnline,
        [property: JsonPropertyName("staffOnline")] int StaffOnline,
        [property: JsonPropertyName("connections")] int Connections,
        [property: JsonPropertyName("accounts")] int Accounts,
        [property: JsonPropertyName("items")] int Items,
        [property: JsonPropertyName("mobiles")] int Mobiles,
        [property: JsonPropertyName("worldState")] string WorldState,
        [property: JsonPropertyName("lastSaveUtc")] DateTime? LastSaveUtc,
        [property: JsonPropertyName("managedMemoryMB")] long ManagedMemoryMB,
        [property: JsonPropertyName("online")] List<string> Online
    );

    /// <summary>Must run on the game loop.</summary>
    internal static string Build()
    {
        int players = 0, staff = 0;
        var online = new List<string>();
        foreach (var ns in NetState.Instances)
        {
            if (ns.Mobile == null)
            {
                continue;
            }

            players++;
            online.Add($"{ns.Account?.Username ?? "?"} ({ns.Mobile.Name})");
            if (ns.Mobile.AccessLevel > AccessLevel.Player)
            {
                staff++;
            }
        }

        var report = new Report(
            ServerConfiguration.GetSetting("serverListing.serverName", "ModernUO"),
            Core.Expansion.ToString(),
            Core.Uptime / 1000,
            players,
            staff,
            NetState.Instances.Count,
            Accounting.Accounts.Count,
            World.Items.Count,
            World.Mobiles.Count,
            World.WorldState.ToString(),
            _lastSave,
            GC.GetTotalMemory(false) / (1024 * 1024),
            online
        );

        return JsonSerializer.Serialize(report);
    }
}

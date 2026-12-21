using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Server.Accounting;
using Server.Commands;

namespace Server.ClaudeUO;

/// <summary>
/// The shard's part of the web world map. The login server's sign-up site serves the map;
/// the shard only makes the one-time codes behind [Map and tells the site where an account's character is,
/// both over the control channel.
/// </summary>
public static class WorldMap
{
    // code -> account, for one minute: [Map opens the map already signed in
    private static readonly ConcurrentDictionary<string, (string Name, DateTime Expires)> _codes = new();

    public static void Configure() => CommandSystem.Register("Map", AccessLevel.Player, Map_OnCommand);

    [Usage("Map")]
    [Description("Opens the world map in your browser, already signed in.")]
    private static void Map_OnCommand(CommandEventArgs e)
    {
        // The host writes the address at launch from the login server's sign-up site
        var site = ServerConfiguration.GetSetting("claudeuo.mapUrl", "");
        if (site.Length == 0 || e.Mobile.Account is not Account a)
        {
            e.Mobile.SendMessage("The world map isn't set up on this shard.");
            return;
        }

        foreach (var (c, s) in _codes)
        {
            if (s.Expires < DateTime.UtcNow)
            {
                _codes.TryRemove(c, out _);
            }
        }

        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        _codes[code] = (a.Username, DateTime.UtcNow.AddMinutes(1));
        // after "#" so the code never travels in a request line or lands in a log
        e.Mobile.LaunchBrowser($"{site}#c={code}");
    }

    /// <summary>Control "mapcode &lt;code&gt;": the account a code was made for. A code works once, expired or not.</summary>
    public static string Redeem(string code) =>
        _codes.TryRemove(code.Trim(), out var c) && c.Expires > DateTime.UtcNow ? $"ok {c.Name}" : "error no such code";

    /// <summary>
    /// Control "mappos &lt;account&gt;" (game thread): where the account's character is while it plays, and the name
    /// other players know it by (for public pins).
    /// </summary>
    public static string Position(string account)
    {
        if (Accounts.GetAccount(account.Trim()) is not Account a)
        {
            return "{\"none\":true}";
        }

        Mobile first = null;
        for (var i = 0; i < a.Length; i++)
        {
            var m = a[i];
            if (m?.NetState != null && m.Map != null && m.Map != Map.Internal)
            {
                return JsonSerializer.Serialize(new { x = m.X, y = m.Y, name = m.Name });
            }

            first ??= m;
        }

        return JsonSerializer.Serialize(new { offline = true, name = first?.Name ?? "" });
    }
}

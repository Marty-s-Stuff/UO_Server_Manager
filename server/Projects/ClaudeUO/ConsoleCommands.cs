using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Server.Commands;
using Server.Logging;
using Server.Maps;
using Server.Targeting;

namespace Server.ClaudeUO;

/// <summary>
/// "[command" typed in the host's console or the panel runs here as a hidden Owner-level character, so staff can
/// build the world and run commands without logging in. The character is never added to the world (never saved,
/// nobody can see it); what commands send it comes back through Mobile.NoClientMessage and goes to the server log,
/// which the host's console and the panel show.
/// </summary>
public static class ConsoleCommands
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(ConsoleCommands));

    // Long enough for [Decorate or a full spawner import, which hold the game loop while they run.
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    private static Mobile _staff;
    private static List<string> _replies;

    public static void Initialize()
    {
#if !NO_CLIENT_MESSAGE_HOOK
        Mobile.NoClientMessage = OnNoClientMessage;
#endif
        CommandSystem.Register("EraSpawners", AccessLevel.Developer, EraSpawners_OnCommand);
    }

    /// <summary>
    /// Imports the spawners that fit this shard's era and maps: the same files ModernUO's admin window
    /// (AdminGump.GenerateSpawners, private there) imports, as one command the console and the panel can run.
    /// </summary>
    [Usage("EraSpawners")]
    [Description("Imports the spawners for this shard's era and maps, like the admin window's Spawners button.")]
    private static void EraSpawners_OnCommand(CommandEventArgs e)
    {
        var folder = Core.SA ? "post-uoml" : "uoml";
        var maps = ExpansionInfo.CoreExpansion.MapSelectionFlags;
        if (Core.SA && maps.Includes(MapSelectionFlags.TerMur))
        {
            Import(e.Mobile, "post-uoml", "termur");
        }

        foreach (var (flag, map) in new[]
                 {
                     (MapSelectionFlags.Malas, "malas"), (MapSelectionFlags.Tokuno, "tokuno"), (MapSelectionFlags.Ilshenar, "ilshenar"),
                     (MapSelectionFlags.Trammel, "trammel"), (MapSelectionFlags.Felucca, "felucca")
                 })
        {
            if (maps.Includes(flag))
            {
                Import(e.Mobile, folder, map);
            }
        }

#if !PLAIN_MODERNUO
        // The files hold every era's creatures and NPCs.
        if (EraPacks.Any)
        {
            CommandSystem.Handle(e.Mobile, $"{CommandSystem.Prefix}EraCleanup");
        }
#endif
    }

    private static void Import(Mobile from, string folder, string map)
    {
        CommandSystem.Handle(from, $"{CommandSystem.Prefix}GenerateSpawners Data/Spawns/{folder}/{map}/**.json");

#if PLAIN_MODERNUO
        CommandSystem.Handle(from, $"{CommandSystem.Prefix}GenerateSpawners Data/Spawns/shared/{map}/**.json");
#else
        if (map != "felucca")
        {
            CommandSystem.Handle(from, $"{CommandSystem.Prefix}GenerateSpawners Data/Spawns/shared/{map}/**.json");
            if (map == "trammel" && !Core.LBR)
            {
                CommandSystem.Handle(from, $"{CommandSystem.Prefix}GenerateSpawners Data/Spawns/t2a/trammel/**.json");
            }

            // The uoml files know Haven as it was before April 2007; the same ids, so these replace that island's spawners
            if (map == "trammel" && Core.ML && !Core.SA && !TileMatrix.Pre6000ClientSupport)
            {
                CommandSystem.Handle(from, $"{CommandSystem.Prefix}GenerateSpawners Data/Spawns/ml/trammel/**.json");
            }

            return;
        }

        foreach (var path in EraPacks.SharedFeluccaSpawnPaths())
        {
            CommandSystem.Handle(from, $"{CommandSystem.Prefix}GenerateSpawners {path}");
        }
#endif
    }

    /// <summary>"[command args" from the control channel thread. Waits for the loop to run it.</summary>
    public static string Run(string text)
    {
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Core.LoopContext.Post(() => reply.SetResult(RunOnLoop(text)));
        return reply.Task.Wait(Timeout) ? reply.Task.Result : "error still running after 10 minutes; see the console";
    }

    private static string RunOnLoop(string text)
    {
        if (_staff == null)
        {
            // Serial.MinusOne: never a world serial, so it can't collide with or be found as a real mobile.
            _staff = new Mobile(Serial.MinusOne) { Name = "Console", AccessLevel = AccessLevel.Owner };
            _staff.DefaultMobileInit();
        }

        logger.Information("Console: {Command}", text);
        _replies = [];
        try
        {
            CommandSystem.Handle(_staff, text);

            // A command that wants a target would wait for a click that can never come.
            if (_staff.Target != null)
            {
                Target.Cancel(_staff);
                return "error that command needs you to click a target; use it in game";
            }

            return _replies.Count == 0 ? "ok done" : $"ok {string.Join(" | ", _replies)}";
        }
        catch (Exception e)
        {
            logger.Error(e, "Console: {Command} failed", text);
            return $"error {e.Message}";
        }
        finally
        {
            _replies = null;
        }
    }

#if !NO_CLIENT_MESSAGE_HOOK
    // Any client-less mobile's messages come here; only the console character's are wanted.
    // (A shard added from its own ModernUO build may lack the hook: commands still run, without their replies.)
    private static void OnNoClientMessage(Mobile m, int number, ReadOnlySpan<char> text)
    {
        if (m != _staff || _replies == null)
        {
            return;
        }

        var line = number == 0 ? text.ToString() : Localized(number, text.ToString());
        _replies.Add(line);
        logger.Information("Console: {Reply}", line);
    }
#endif

    // Fills a cliloc's ~1_NAME~ slots with its tab-separated arguments ("#123" = another cliloc).
    private static string Localized(int number, string args)
    {
        var parts = args.Split('\t');
        var text = Localization.GetText(number) ?? $"#{number} {args}";
        return Regex.Replace(text, @"~(\d+)_[^~]*~", match =>
        {
            var i = int.Parse(match.Groups[1].Value) - 1;
            var arg = i < parts.Length ? parts[i] : "";
            return arg.StartsWith('#') && int.TryParse(arg.AsSpan(1), out var n) ? Localization.GetText(n) ?? arg : arg;
        });
    }
}

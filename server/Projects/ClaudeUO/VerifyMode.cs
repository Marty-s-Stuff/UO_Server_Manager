using System;
using System.IO;
using Server.Logging;

namespace Server.ClaudeUO;

/// <summary>
/// Save check: with "claudeuo.verifyOnly" set, the server loads the world, writes Configuration/claudeuo-verify.result
/// and exits at once, before any port opens and without saving. The host runs this on a throwaway copy of a backup;
/// a save that can't load crashes or exits non-zero instead, so a broken backup is flagged before it's needed.
/// </summary>
public static class VerifyMode
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(VerifyMode));

    // Priority 0: before TestAccounts and AccountPrompt, so nothing is added to the world being checked.
    [CallPriority(0)]
    public static void Initialize()
    {
        if (!ServerConfiguration.GetSetting("claudeuo.verifyOnly", false))
        {
            return;
        }

        var items = World.Items.Count;
        var mobiles = World.Mobiles.Count;
        var accounts = Accounting.Accounts.Count;
        File.WriteAllText(
            Path.Join(Core.BaseDirectory, "Configuration", "claudeuo-verify.result"),
            $$"""{"items":{{items}},"mobiles":{{mobiles}},"accounts":{{accounts}}}"""
        );

        logger.Information("Verify only: world loaded ({Items} items, {Mobiles} mobiles, {Accounts} accounts)", items, mobiles, accounts);
        Environment.Exit(0);
    }
}

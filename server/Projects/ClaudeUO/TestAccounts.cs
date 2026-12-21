using System.IO;
using System.Text.Json.Serialization;
using Server.Accounting;
using Server.Json;
using Server.Logging;

namespace Server.ClaudeUO;

/// <summary>
/// Creates the test accounts listed in Configuration/claudeuo-test-accounts.json if they don't exist yet.
/// It never changes an existing account, so a typo can't downgrade or re-password a real one.
/// The file holds plain-text test passwords and is local only (excluded from git).
/// </summary>
public static class TestAccounts
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(TestAccounts));

    private const string FilePath = "Configuration/claudeuo-test-accounts.json";

    internal sealed class TestAccount
    {
        [JsonPropertyName("username")]
        public string Username { get; set; }

        [JsonPropertyName("password")]
        public string Password { get; set; }

        [JsonPropertyName("accessLevel")]
        public AccessLevel AccessLevel { get; set; } = AccessLevel.Player;
    }

    // Accounts are loaded with the world, so this has to run in Initialize (post-World). It runs before
    // AccountPrompt (default priority) so a seeded shard never stops at the "create owner account?" console prompt.
    [CallPriority(1)]
    public static void Initialize()
    {
        var accounts = JsonConfig.Deserialize<TestAccount[]>(Path.Join(Core.BaseDirectory, FilePath));
        if (accounts == null)
        {
            return;
        }

        foreach (var test in accounts)
        {
            if (string.IsNullOrWhiteSpace(test.Username) || string.IsNullOrEmpty(test.Password) ||
                Accounts.GetAccount(test.Username) != null)
            {
                continue;
            }

            _ = new Account(test.Username, test.Password) { AccessLevel = test.AccessLevel };
            logger.Information("ClaudeUO test account created: {Username} ({AccessLevel})", test.Username, test.AccessLevel);
        }
    }
}

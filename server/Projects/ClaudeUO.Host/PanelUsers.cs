using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClaudeUO.Host;

/// <summary>
/// The panel's own accounts (panel-users.json next to panel.json): the owner, made by setup or panel-password, and
/// staff they invite by email, each with the parts of the panel they may change. Everyone signed in can look; only
/// changes are checked. Owners can do everything and can't be removed by staff.
/// </summary>
public static partial class PanelUsers
{
    public static readonly (string Key, string Label)[] Permissions =
    [
        ("shards", "Start, stop, restart and save shards"),
        ("console", "Console commands (they run as an Owner in the game)"),
        ("players", "Kick and ban players; player accounts and invites"),
        ("backups", "Back up and restore worlds, players and accounts"),
        ("settings", "Settings, new shards, updates and the login server"),
        ("staff", "Invite and manage panel staff (only with the permissions they have themselves)")
    ];

    public sealed class User
    {
        public string Username { get; set; } = "";
        public string Email { get; set; } = "";
        public string Hash { get; set; } = "";
        public string Salt { get; set; } = "";
        public int Iterations { get; set; } = 600_000;
        public bool Owner { get; set; }
        public List<string> Permissions { get; set; } = [];
    }

    public sealed class Invite
    {
        // Only a hash of the link's token is kept, so this file alone can't be used to join.
        public string TokenHash { get; set; } = "";
        public string Email { get; set; } = "";
        public List<string> Permissions { get; set; } = [];
        public DateTime ExpiresUtc { get; set; }
        public string InvitedBy { get; set; } = "";
    }

    private sealed class Store
    {
        public List<User> Users { get; set; } = [];
        public List<Invite> Invites { get; set; } = [];
    }

    public const int InviteDays = 7;
    private const int MaxFails = 5;
    private static readonly TimeSpan LockFor = TimeSpan.FromMinutes(15);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly object Writing = new();
    private static readonly ConcurrentDictionary<string, (int Fails, DateTime Since)> _fails = new(StringComparer.OrdinalIgnoreCase);

    private static string FilePath(string root) => Path.Join(root, "panel-users.json");

    private static Store Load(string root) =>
        File.Exists(FilePath(root)) ? JsonSerializer.Deserialize<Store>(File.ReadAllText(FilePath(root)), Json) ?? new() : new();

    private static void Change(string root, Action<Store> change)
    {
        lock (Writing)
        {
            var store = Load(root);
            change(store);
            store.Invites.RemoveAll(i => i.ExpiresUtc < DateTime.UtcNow);
            File.WriteAllText(FilePath(root), JsonSerializer.Serialize(store, Json));
        }
    }

    public static bool Any(string root) => Load(root).Users.Count > 0;

    public static User? Find(string root, string username) =>
        Load(root).Users.FirstOrDefault(u => u.Username.Equals(username, StringComparison.OrdinalIgnoreCase));

    public static List<User> All(string root) => Load(root).Users;

    public static List<Invite> Invites(string root) => Load(root).Invites.Where(i => i.ExpiresUtc > DateTime.UtcNow).ToList();

    public static bool Can(User user, string? permission) => permission == null || user.Owner || user.Permissions.Contains(permission);

    /// <summary>Panels from before accounts had one password: it becomes the owner "owner", so the update locks nobody out.</summary>
    public static void Migrate(string root, string? hash, string? salt, int iterations)
    {
        if (hash != null && salt != null && !Any(root))
        {
            Change(root, s => s.Users.Add(new User { Username = "owner", Hash = hash, Salt = salt, Iterations = iterations, Owner = true }));
        }
    }

    /// <summary>The user, or null with the reason: wrong name or password, or locked after too many tries.</summary>
    public static User? SignIn(string root, string username, string password, out string? refusal)
    {
        refusal = "wrong";
        if (_fails.TryGetValue(username, out var f) && f.Fails >= MaxFails && DateTime.UtcNow - f.Since < LockFor)
        {
            refusal = "locked";
            return null;
        }

        var user = Find(root, username);
        if (user == null || !Matches(user, password))
        {
            // Counted for names that don't exist too, so the lock doesn't tell which names do.
            _fails.AddOrUpdate(username, _ => (1, DateTime.UtcNow), (_, old) => DateTime.UtcNow - old.Since < LockFor ? (old.Fails + 1, old.Since) : (1, DateTime.UtcNow));
            return null;
        }

        _fails.TryRemove(username, out _);
        refusal = null;
        return user;
    }

    private static bool Matches(User user, string password) =>
        CryptographicOperations.FixedTimeEquals(Panel.Hash(password, Convert.FromBase64String(user.Salt), user.Iterations), Convert.FromBase64String(user.Hash));

    private static void SetHash(User user, string password)
    {
        if (password.Length < 10)
        {
            throw new HostException("a panel password needs at least 10 characters");
        }

        var salt = RandomNumberGenerator.GetBytes(16);
        user.Iterations = 600_000;
        user.Salt = Convert.ToBase64String(salt);
        user.Hash = Convert.ToBase64String(Panel.Hash(password, salt, user.Iterations));
    }

    private static string CheckName(string username)
    {
        username = username.Trim();
        if (!NameRule().IsMatch(username))
        {
            throw new HostException("a username is 3-32 letters, digits, dots, dashes or underscores");
        }

        return username;
    }

    [GeneratedRegex("^[A-Za-z0-9._-]{3,32}$")]
    private static partial Regex NameRule();

    /// <summary>
    /// For setup and panel-password: makes the owner, or gives an existing account a new password and Owner. Returns
    /// the other owners, whose passwords still work, so a reset under a new name doesn't leave an old one open unseen.
    /// </summary>
    public static List<string> SetOwner(string root, string username, string password)
    {
        username = CheckName(username);
        Change(root, s =>
        {
            var user = s.Users.FirstOrDefault(u => u.Username.Equals(username, StringComparison.OrdinalIgnoreCase));
            if (user == null)
            {
                s.Users.Add(user = new User { Username = username });
            }

            SetHash(user, password);
            user.Owner = true;
        });
        return All(root).Where(u => u.Owner && !u.Username.Equals(username, StringComparison.OrdinalIgnoreCase)).Select(u => u.Username).ToList();
    }

    /// <summary>Your own password (current one needed), or someone else's by staff managers (never an owner's unless you are one).</summary>
    public static void SetPassword(string root, User actor, string username, string? current, string password) =>
        Change(root, s =>
        {
            var user = Target(s, actor, username);
            if (user.Username == actor.Username && (current == null || !Matches(user, current)))
            {
                throw new HostException("your current password is wrong");
            }

            SetHash(user, password);
        });

    public static void SetPermissions(string root, User actor, string username, List<string> permissions)
    {
        if (!Can(actor, "staff"))
        {
            throw new HostException("you need the staff permission");
        }

        Change(root, s => Target(s, actor, username).Permissions = Granted(actor, permissions));
    }

    public static void Remove(string root, User actor, string username) =>
        Change(root, s =>
        {
            var user = Target(s, actor, username);
            if (user.Username == actor.Username)
            {
                throw new HostException("you can't remove yourself");
            }

            s.Users.Remove(user);
        });

    // Staff managers change staff who can do no more than they can; only an owner changes an owner.
    private static User Target(Store s, User actor, string username)
    {
        var user = s.Users.FirstOrDefault(u => u.Username.Equals(username, StringComparison.OrdinalIgnoreCase)) ?? throw new HostException($"no panel account {username}");
        if (user.Username != actor.Username && (!Can(actor, "staff") || user.Owner && !actor.Owner || !actor.Owner && user.Permissions.Except(actor.Permissions).Any()))
        {
            throw new HostException(user.Owner ? "only an owner can change an owner" : "you can only change staff whose permissions you have yourself");
        }

        return user;
    }

    private static List<string> Valid(List<string> permissions) => permissions.Where(p => Permissions.Any(k => k.Key == p)).Distinct().ToList();

    // Nobody hands out more than they have, or "staff" would be the same as owner.
    private static List<string> Granted(User actor, List<string> permissions)
    {
        var valid = Valid(permissions);
        if (!actor.Owner && valid.Except(actor.Permissions).Any())
        {
            throw new HostException("you can only give permissions you have yourself");
        }

        return valid;
    }

    /// <summary>Starts an invite and returns the token for its link. A new invite to the same address replaces the old one.</summary>
    public static string StartInvite(string root, User actor, string email, List<string> permissions)
    {
        email = email.Trim();
        if (!MimeKit.MailboxAddress.TryParse(email, out _))
        {
            throw new HostException($"not an email address: {email}");
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        Change(root, s =>
        {
            s.Invites.RemoveAll(i => i.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
            s.Invites.Add(new Invite { TokenHash = TokenHash(token), Email = email, Permissions = Granted(actor, permissions), ExpiresUtc = DateTime.UtcNow.AddDays(InviteDays), InvitedBy = actor.Username });
        });
        return token;
    }

    public static void CancelInvite(string root, string email) =>
        Change(root, s => s.Invites.RemoveAll(i => i.Email.Equals(email, StringComparison.OrdinalIgnoreCase)));

    public static Invite? FindInvite(string root, string token) =>
        Invites(root).FirstOrDefault(i => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(i.TokenHash), Encoding.ASCII.GetBytes(TokenHash(token))));

    /// <summary>Turns an invite into an account with the name and password the new staff member chose; the link then stops working.</summary>
    public static User Join(string root, string token, string username, string password)
    {
        username = CheckName(username);
        User? made = null;
        Change(root, s =>
        {
            var invite = s.Invites.FirstOrDefault(i => i.TokenHash == TokenHash(token) && i.ExpiresUtc > DateTime.UtcNow) ?? throw new HostException("this invite link has expired or was already used");
            if (s.Users.Any(u => u.Username.Equals(username, StringComparison.OrdinalIgnoreCase)))
            {
                throw new HostException($"the username {username} is taken");
            }

            made = new User { Username = username, Email = invite.Email, Permissions = invite.Permissions };
            SetHash(made, password);
            s.Users.Add(made);
            s.Invites.Remove(invite);
        });
        return made!;
    }

    private static string TokenHash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>
    /// The permission a panel request needs, or null when anyone signed in may make it (looking, and their own
    /// password). An unknown change needs settings, so a new route is never open to everyone by accident.
    /// </summary>
    public static string? Needed(string method, string path)
    {
        if (path.StartsWith("/api/staff", StringComparison.Ordinal))
        {
            return method == "GET" || path == "/api/staff/password" ? null : "staff";
        }

        if (method == "GET")
        {
            return null;
        }

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts switch
        {
            ["api", "shards", _, "kick"] => "players",
            ["api", "shards", _, "command"] => "console",
            ["api", "shards", _, "backup"] or ["api", "shards", _, "backups", ..] => "backups",
            ["api", "shards", _, "start" or "stop" or "restart" or "save"] => "shards",
            ["api", "login", "add" or "change" or "remove" or "invite" or "cancel-invite"] => "players",
            ["api", "login", "backup" or "restore-backup"] => "backups",
            _ => "settings"
        };
    }
}

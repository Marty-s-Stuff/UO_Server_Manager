using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace ClaudeUO.Host;

/// <summary>
/// Invites: an email with a one-time code, sent from the operator's own (throwaway) mailbox. The friend opens the
/// login server's sign-up page, types the code and picks a name and password; the account gets the invite's level.
/// </summary>
public static class Invites
{
    // Gmail needs 2-Step Verification on the sending account and an app password, not the account's own password.
    public sealed record MailSettings(string Host = "smtp.gmail.com", int Port = 587, string From = "", string Password = "", int InviteDays = 7);
    public sealed record Invite(string Code, string Email, string AccessLevel, DateTime SentUtc, DateTime ExpiresUtc, string? UsedBy);
    // An account asked for while RequestAccounts is on. The account already exists, banned, so its name is held and
    // its password is only ever stored hashed; approving unbans it, denying removes it.
    public sealed record Request(string Token, string Username, string Email, DateTime SentUtc);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly Lock InvitesLock = new();

    // No 0/O or 1/I/L, so a code read off a phone is typed right.
    private const string CodeLetters = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    // The app password is kept as text here (ClaudeUO has no secret store yet): login\ is outside git, and the
    // panel never sends it back to the page.
    private static string MailFile(string root) => Path.Join(LoginServer.Folder(root), "mail.json");
    private static string InvitesFile(string root) => Path.Join(LoginServer.Folder(root), "invites.json");
    private static string RequestsFile(string root) => Path.Join(LoginServer.Folder(root), "requests.json");

    public static MailSettings LoadMail(string root) =>
        File.Exists(MailFile(root)) ? JsonSerializer.Deserialize<MailSettings>(File.ReadAllText(MailFile(root)), Json)! : new MailSettings();

    /// <summary>Saves the sending mailbox. A null or empty password keeps the saved one.</summary>
    public static void SaveMail(string root, string from, string? password, int inviteDays)
    {
        if (!MailboxAddress.TryParse(from, out _))
        {
            throw new HostException($"not an email address: {from}");
        }

        if (inviteDays is < 1 or > 365)
        {
            throw new HostException("invites last 1-365 days");
        }

        var old = LoadMail(root);
        Directory.CreateDirectory(LoginServer.Folder(root));
        File.WriteAllText(MailFile(root), JsonSerializer.Serialize(
            old with { From = from, Password = string.IsNullOrEmpty(password) ? old.Password : password.Replace(" ", ""), InviteDays = inviteDays }, Json));
    }

    public static List<Invite> Load(string root) =>
        File.Exists(InvitesFile(root)) ? JsonSerializer.Deserialize<List<Invite>>(File.ReadAllText(InvitesFile(root)), Json) ?? [] : [];

    private static void Save(string root, List<Invite> invites)
    {
        Directory.CreateDirectory(LoginServer.Folder(root));
        File.WriteAllText(InvitesFile(root), JsonSerializer.Serialize(invites, Json));
    }

    /// <summary>Makes an invite and emails it. If the email can't be sent, the invite is not kept.</summary>
    public static void Send(string root, string email, string level)
    {
        if (!MailboxAddress.TryParse(email, out _))
        {
            throw new HostException($"not an email address: {email}");
        }

        if (!LoginServer.Levels.Contains(level))
        {
            throw new HostException($"unknown access level {level}");
        }

        var mail = LoadMail(root);
        var code = string.Concat(Enumerable.Range(0, 8).Select(_ => CodeLetters[RandomNumberGenerator.GetInt32(CodeLetters.Length)]));
        var invite = new Invite(code, email, level, DateTime.UtcNow, DateTime.UtcNow.AddDays(mail.InviteDays), null);
        var settings = LoginServer.LoadSettings(root);
        var (subject, body) = InviteText(invite, PageUrl(settings), settings.FriendsAddress, settings.Port);
        Mail(mail, email, subject, body);

        lock (InvitesLock)
        {
            var invites = Load(root);
            invites.Add(invite);
            Save(root, invites);
        }
    }

    // The sign-up page's address in emails: the proxy's when one is set, else the login server's own.
    private static string PageUrl(LoginServer.Settings settings) =>
        settings.SignupUrl.Length > 0 ? settings.SignupUrl.TrimEnd('/') : $"http://{settings.FriendsAddress}:{settings.SignupPort}";

    internal static void Mail(MailSettings mail, string to, string subject, string body)
    {
        if (mail.From.Length == 0 || mail.Password.Length == 0)
        {
            throw new HostException("set the sending address and its app password first");
        }

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(mail.From));
        message.To.Add(MailboxAddress.Parse(to));
        message.Subject = subject;
        message.Body = new TextPart("plain") { Text = body };

        try
        {
            using var smtp = new SmtpClient();
            smtp.Timeout = 20000;
            smtp.Connect(mail.Host, mail.Port, SecureSocketOptions.StartTls);
            smtp.Authenticate(mail.From, mail.Password);
            smtp.Send(new SendRequest(message));
            smtp.Disconnect(true);
        }
        catch (Exception e) when (e is AuthenticationException)
        {
            throw new HostException("the mailbox refused the sign-in: check the address and that the password is a Gmail app password");
        }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or SmtpCommandException or SmtpProtocolException or TimeoutException)
        {
            throw new HostException($"the email was not sent: {e.Message}");
        }
    }

    public static void Cancel(string root, string code)
    {
        lock (InvitesLock)
        {
            var invites = Load(root);
            if (invites.RemoveAll(i => i.Code == code && i.UsedBy == null) == 0)
            {
                throw new HostException("no open invite with that code");
            }

            Save(root, invites);
        }
    }

    /// <summary>
    /// The sign-up page: makes a Player account, or with an invite code spends the code on an account at the invite's
    /// level. InviteOnly refuses sign-ups without a code. Returns null when made, else what to tell them.
    /// </summary>
    public static string? SignUp(string root, string code, string username, string password, string email)
    {
        if (!MailboxAddress.TryParse(email.Trim(), out _))
        {
            return "That email address doesn't look right.";
        }

        lock (InvitesLock)
        {
            var invites = Load(root);
            var i = -1;
            if (code.Trim().Length > 0)
            {
                i = invites.FindIndex(x => x.Code.Equals(code.Trim(), StringComparison.OrdinalIgnoreCase));
                if (i < 0 || invites[i].UsedBy != null || invites[i].ExpiresUtc < DateTime.UtcNow)
                {
                    return "That invite code isn't valid (it may be used already, or too old).";
                }
            }
            else if (LoginServer.LoadSettings(root).InviteOnly)
            {
                return "You need an invite code to make an account here.";
            }

            try
            {
                LoginServer.SetAccount(root, username, password, i >= 0 ? invites[i].AccessLevel : "Player", false, true, email.Trim());
            }
            catch (HostException e)
            {
                return $"Not made: {e.Message}.";
            }

            if (i >= 0)
            {
                invites[i] = invites[i] with { UsedBy = username };
                Save(root, invites);
            }

            return null;
        }
    }

    public static List<Request> LoadRequests(string root) =>
        File.Exists(RequestsFile(root)) ? JsonSerializer.Deserialize<List<Request>>(File.ReadAllText(RequestsFile(root)), Json) ?? [] : [];

    private static void SaveRequests(string root, List<Request> requests)
    {
        Directory.CreateDirectory(LoginServer.Folder(root));
        File.WriteAllText(RequestsFile(root), JsonSerializer.Serialize(requests, Json));
    }

    /// <summary>
    /// The sign-up page while RequestAccounts is on: holds the account (banned) and emails the operator links to
    /// approve or deny it. Returns null when sent, else what to tell them.
    /// </summary>
    public static string? RequestAccount(string root, string username, string password, string email)
    {
        if (!MailboxAddress.TryParse(email.Trim(), out _))
        {
            return "That email address doesn't look right.";
        }

        var settings = LoginServer.LoadSettings(root);
        var mail = LoadMail(root);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var link = $"{PageUrl(settings)}/request?token={token}";

        lock (InvitesLock)
        {
            try
            {
                LoginServer.SetAccount(root, username, password, "Player", true, true, email.Trim());
            }
            catch (HostException e)
            {
                return $"Not sent: {e.Message}.";
            }

            var body = $"""
                {username} asked for an account on your UO shard.
                Their email: {email.Trim()}

                Approve: {link}&answer=approve
                Deny:    {link}&answer=deny
                """;
            try
            {
                Mail(mail, settings.ApproverEmail.Length > 0 ? settings.ApproverEmail : mail.From, $"Account request: {username}", body);
            }
            catch (HostException)
            {
                LoginServer.RemoveAccount(root, username);
                return "The request couldn't be sent just now. Try again later.";
            }

            var requests = LoadRequests(root);
            requests.Add(new Request(token, username, email.Trim(), DateTime.UtcNow));
            SaveRequests(root, requests);
            return null;
        }
    }

    /// <summary>The open request a link points to, for the confirm page; null when answered or unknown.</summary>
    public static Request? FindRequest(string root, string token) => LoadRequests(root).Find(r => r.Token == token);

    /// <summary>Approves or denies a request and emails the person the answer. Returns what to show the operator.</summary>
    public static string Answer(string root, string token, bool approve)
    {
        Request? request;
        lock (InvitesLock)
        {
            var requests = LoadRequests(root);
            request = requests.Find(r => r.Token == token);
            if (request == null)
            {
                return "That request was already answered, or doesn't exist.";
            }

            requests.Remove(request);
            SaveRequests(root, requests);

            try
            {
                if (approve)
                {
                    LoginServer.SetAccount(root, request.Username, null, null, false, false);
                }
                else
                {
                    LoginServer.RemoveAccount(root, request.Username);
                }
            }
            catch (HostException e)
            {
                return $"Nothing changed: {e.Message}.";
            }
        }

        var (subject, body) = approve
            ? ("Your UO account is ready", $"Your account {request.Username} on our UO shard was approved. Log in with it in your UO client.")
            : ("Your UO account request", $"Your request for the account {request.Username} on our UO shard wasn't approved.");
        try
        {
            Mail(LoadMail(root), request.Email, subject, body);
        }
        catch (HostException e)
        {
            return $"{(approve ? "Approved" : "Denied")} {request.Username}, but the email to them failed: {e.Message}";
        }

        return $"{(approve ? "Approved" : "Denied")} {request.Username}. They've been emailed.";
    }

    /// <summary>The email an open invite went to, to fill in the sign-up form; empty when the code isn't open.</summary>
    public static string InviteEmail(string root, string code) =>
        Load(root).Find(x => x.Code.Equals(code.Trim(), StringComparison.OrdinalIgnoreCase) && x.UsedBy == null && x.ExpiresUtc > DateTime.UtcNow)?.Email ?? "";

    // Lost-password links: token -> account. Kept in memory only, so a login server restart voids open links.
    private static readonly ConcurrentDictionary<string, (string Username, DateTime Expires)> Resets = new();

    /// <summary>
    /// Emails a one-hour reset link to the account found by name or email. Says nothing about whether one was found,
    /// so the page can't be used to learn account names; returns the account it mailed (for the log), or null.
    /// </summary>
    public static string? RequestReset(string root, string nameOrEmail)
    {
        var key = nameOrEmail.Trim();
        var used = Load(root);
        // Friends who signed up before emails were asked for still have the address their invite went to.
        var account = LoginServer.LoadAccounts(root)
            .Select(a => (a.Username, Email: a.Email.Length > 0 ? a.Email : used.Find(x => a.Username.Equals(x.UsedBy, StringComparison.OrdinalIgnoreCase))?.Email ?? ""))
            .FirstOrDefault(a => a.Email.Length > 0 && (a.Username.Equals(key, StringComparison.OrdinalIgnoreCase) || a.Email.Equals(key, StringComparison.OrdinalIgnoreCase)));
        if (account.Username == null)
        {
            return null;
        }

        foreach (var (old, r) in Resets)
        {
            if (r.Expires < DateTime.UtcNow)
            {
                Resets.TryRemove(old, out _);
            }
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        Resets[token] = (account.Username, DateTime.UtcNow.AddHours(1));
        var body = $"""
            Someone asked to reset the password of your UO account {account.Username}.

            Pick a new one here (the link works once, for an hour): {PageUrl(LoginServer.LoadSettings(root))}/reset?token={token}

            If it wasn't you, ignore this email: your password stays as it is.
            """;
        Mail(LoadMail(root), account.Email, "Reset your UO password", body);
        return account.Username;
    }

    /// <summary>The reset page: spends the token on a new password. Returns null when changed, else what to tell them.</summary>
    public static string? ResetPassword(string root, string token, string password)
    {
        if (!Resets.TryGetValue(token, out var reset) || reset.Expires < DateTime.UtcNow)
        {
            return "That reset link isn't valid any more. Ask for a new one.";
        }

        try
        {
            LoginServer.SetAccount(root, reset.Username, password, null, null, false);
        }
        catch (HostException e)
        {
            return $"Not changed: {e.Message}.";
        }

        Resets.TryRemove(token, out _);
        return null;
    }

    // The email a friend gets. Plain text, so any mail app shows it the same; the link carries the code.
    private static (string Subject, string Body) InviteText(Invite invite, string page, string address, int gamePort)
    {
        var body = $"""
            You're invited to play on our Ultima Online shard.

            1. Make your account: {page}/?code={invite.Code}
            2. In your UO client, connect to {address}, port {gamePort}, and log in with that account.

            The code works once, until {invite.ExpiresUtc.ToLocalTime():MMMM d, h:mm tt}.
            """;
        return ("You're invited to our UO shard", body);
    }
}

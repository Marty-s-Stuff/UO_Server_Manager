using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace ClaudeUO.Host;

/// <summary>
/// The public sign-up page (open to all; an invite code is optional, unless InviteOnly needs one; RequestAccounts makes
/// it ask the operator first). Run by the login server, on its address and sign-up port,
/// so friends can reach it wherever they can reach the game. It serves the sign-up form, the lost-password pages
/// (reset.html, opened from the client's login screen) and the files in login\downloads (the client zip the
/// installer fetches), nothing else.
/// </summary>
public static class Signup
{
    // 10 tries per address per 10 minutes, so invite codes can't be guessed from the page.
    private static readonly ConcurrentDictionary<string, (int Tries, DateTime Since)> Tries = new();

    // Cloudflare's edge ranges (https://www.cloudflare.com/ips/, 2026-12-19).
    private static readonly IPNetwork[] Cloudflare = Array.ConvertAll<string, IPNetwork>(
        [
            "173.245.48.0/20", "103.21.244.0/22", "103.22.200.0/22", "103.31.4.0/22", "141.101.64.0/18", "108.162.192.0/18",
            "190.93.240.0/20", "188.114.96.0/20", "197.234.240.0/22", "198.41.128.0/17", "162.158.0.0/15", "104.16.0.0/13",
            "104.24.0.0/14", "172.64.0.0/13", "131.0.72.0/22", "2400:cb00::/32", "2606:4700::/32", "2803:f800::/32",
            "2405:b500::/32", "2405:8100::/32", "2a06:98c0::/29", "2c0f:f248::/32"
        ],
        IPNetwork.Parse);

    /// <summary>
    /// Who is signing up, for the try limit. Behind Cloudflare every visitor arrives from a Cloudflare address and the
    /// real one is in CF-Connecting-IP; that header is believed only from Cloudflare, since anyone can reach the port
    /// directly and send it.
    /// </summary>
    public static string Visitor(IPAddress? remote, string? cloudflareHeader)
    {
        if (remote == null)
        {
            return "?";
        }

        remote = remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote;
        return Array.Exists(Cloudflare, n => n.Contains(remote)) && IPAddress.TryParse(cloudflareHeader, out var real)
            ? real.ToString()
            : remote.ToString();
    }

    public static Task Start(string root, LoginServer.Settings settings, Action<string> log)
    {
        var signupPage = File.ReadAllText(Path.Join(AppContext.BaseDirectory, "wwwroot", "signup.html"));
        var resetPage = File.ReadAllText(Path.Join(AppContext.BaseDirectory, "wwwroot", "reset.html"));
        var requestPage = File.ReadAllText(Path.Join(AppContext.BaseDirectory, "wwwroot", "request.html"));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls($"http://{settings.Address}:{settings.SignupPort}");
        var app = builder.Build();

        // Every form counts against the visitor's tries, and so does an invite code in the address (it fills in the
        // invite's email, which would otherwise tell a guesser which codes are open).
        bool TooMany(HttpContext context)
        {
            var who = Visitor(context.Connection.RemoteIpAddress, context.Request.Headers["CF-Connecting-IP"].ToString());
            var t = Tries.TryGetValue(who, out var old) && DateTime.UtcNow - old.Since < TimeSpan.FromMinutes(10) ? old : (0, DateTime.UtcNow);
            Tries[who] = (t.Item1 + 1, t.Item2);
            return t.Item1 >= 10;
        }

        app.MapGet("/", (HttpContext context, string? code) =>
        {
            var page = Form(root, signupPage, context.Request.Query.ContainsKey("code"));
            var email = code == null || TooMany(context) ? "" : Invites.InviteEmail(root, code);
            return Results.Content(page.Replace("{{message}}", "").Replace("{{email}}", WebUtility.HtmlEncode(email)), "text/html");
        });
        app.MapGet("/lost", () => Reset(resetPage, "lost", "", null, false));
        app.MapPost("/lost", async (HttpContext context) =>
        {
            if (TooMany(context))
            {
                return Reset(resetPage, "lost", "", "Too many tries. Wait ten minutes and try again.", false);
            }

            var form = await context.Request.ReadFormAsync();
            try
            {
                var who = Invites.RequestReset(root, form["who"].ToString());
                if (who != null)
                {
                    log($"password reset link sent for {who}");
                }
            }
            catch (HostException e)
            {
                // Same answer as a success, so a failed email doesn't tell the visitor that the account exists.
                log($"password reset email not sent: {e.Message}");
            }

            return Reset(resetPage, "lost", "", "If that account has an email, a reset link is on its way. It works for an hour.", true);
        });
        app.MapGet("/reset", (string? token) => Reset(resetPage, "reset", token ?? "", null, false));
        app.MapPost("/reset", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync();
            var token = form["token"].ToString();
            if (TooMany(context))
            {
                return Reset(resetPage, "reset", token, "Too many tries. Wait ten minutes and try again.", false);
            }

            if (form["password"] != form["password2"])
            {
                return Reset(resetPage, "reset", token, "The two passwords don't match.", false);
            }

            var problem = Invites.ResetPassword(root, token, form["password"].ToString());
            if (problem != null)
            {
                return Reset(resetPage, "reset", token, problem, false);
            }

            log("a password was reset by email link");
            return Reset(resetPage, "done", "", "Your password is changed. Log in with it in your UO client.", true);
        });
        app.MapGet("/downloads/{name}", (string name) =>
        {
            // A bare file name only: anything with a path in it could reach outside the folder
            var file = Path.Join(LoginServer.Folder(root), "downloads", name);
            return name == Path.GetFileName(name) && name is not ("." or "..") && File.Exists(file)
                ? Results.File(file, "application/octet-stream", name)
                : Results.NotFound();
        });
        app.MapPost("/", async (HttpContext context) =>
        {
            var page = Form(root, signupPage, context.Request.Query.ContainsKey("code"));
            var form = await context.Request.ReadFormAsync();
            var email = form["email"].ToString();
            if (TooMany(context))
            {
                return Page(page, "Too many tries. Wait ten minutes and try again.", false, email);
            }

            var name = form["name"].ToString();
            if (form["password"] != form["password2"])
            {
                return Page(page, "The two passwords don't match.", false, email);
            }

            // An invite code skips the request: the operator already chose that person.
            var code = form["code"].ToString();
            var request = code.Trim().Length == 0 && LoginServer.LoadSettings(root) is { RequestAccounts: true, InviteOnly: false };
            var problem = request
                ? Invites.RequestAccount(root, name, form["password"].ToString(), email)
                : Invites.SignUp(root, code, name, form["password"].ToString(), email);
            if (problem != null)
            {
                return Page(page, problem, false, email);
            }

            if (request)
            {
                log($"{name} asked for an account");
                return Page(page, $"Request sent for {name}. You'll get an email when it's approved.", true, email);
            }

            log(code.Trim().Length > 0 ? $"{name} signed up with an invite" : $"{name} signed up");
            return Page(page, $"Account {name} is ready. Log in with it in your UO client.", true, email);
        });

        // The approve and deny links in a request email open a confirm page rather than acting at once, so a mail
        // scanner that follows links can't answer a request.
        app.MapGet("/request", (string? token, string? answer) =>
        {
            var found = token == null ? null : Invites.FindRequest(root, token);
            if (found == null)
            {
                return Answered(requestPage, "That request was already answered, or doesn't exist.");
            }

            var approve = answer != "deny";
            return Results.Content(requestPage.Replace("{{message}}", "").Replace("{{form}}", $"""
                <div class="sub">{WebUtility.HtmlEncode(found.Username)} ({WebUtility.HtmlEncode(found.Email)}) asked for an account.</div>
                <input type="hidden" name="token" value="{WebUtility.HtmlEncode(found.Token)}">
                <input type="hidden" name="answer" value="{(approve ? "approve" : "deny")}">
                <button type="submit" class="{(approve ? "" : "no")}">{(approve ? "Approve" : "Deny")} {WebUtility.HtmlEncode(found.Username)}</button>
                """), "text/html");
        });
        app.MapPost("/request", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync();
            var approve = form["answer"] == "approve";
            var message = Invites.Answer(root, form["token"].ToString(), approve);
            log(message);
            return Answered(requestPage, message);
        });

        WorldMap.Map(app, root, TooMany);
        MyUO.Map(app, root);
        return app.RunAsync();
    }

    private static string Message(string message, bool ok) => $"<p class=\"{(ok ? "ok" : "bad")}\">{WebUtility.HtmlEncode(message)}</p>";

    private const string CodeBox = """<label>Invite code <small>(from your invite email)</small><input name="code" id="code" maxlength="20" required autocomplete="off"></label>""";

    // The sign-up page for the way accounts are made right now, read each time so a change in the panel shows at once.
    // The invite code box is only there for invites: when they're the only way in, or when an invite link was opened.
    public static string Form(string root, string page, bool inviteLink)
    {
        var settings = LoginServer.LoadSettings(root);
        var (title, note, button) = settings switch
        {
            _ when inviteLink => ("Use your invite", "Pick the name and password you'll log in with.", "Make my account"),
            { InviteOnly: true } => ("Use your invite", "You need an invite code to make an account here. It's in your invite email.", "Make my account"),
            { RequestAccounts: true } => ("Ask for an account", "Pick the name and password you'll log in with. You'll get an email when your account is approved.", "Send my request"),
            { AutoCreateAccounts: true } => ("Make your account", "Pick the name and password you'll log in with. You can also skip this page: type a new name and password in the game and the account is made there.", "Make my account"),
            _ => ("Make your account", "Pick the name and password you'll log in with.", "Make my account")
        };
        return page.Replace("{{title}}", title).Replace("{{note}}", note).Replace("{{button}}", button)
            .Replace("{{code}}", settings.InviteOnly || inviteLink ? CodeBox : "");
    }

    // The typed email goes back into the form, so a mistake elsewhere doesn't make them retype it.
    private static IResult Page(string page, string message, bool ok, string email) =>
        Results.Content(page.Replace("{{message}}", Message(message, ok)).Replace("{{email}}", WebUtility.HtmlEncode(email)), "text/html");

    private static IResult Answered(string page, string message) =>
        Results.Content(page.Replace("{{message}}", $"<p>{WebUtility.HtmlEncode(message)}</p>").Replace("{{form}}", ""), "text/html");

    // reset.html shows one of its parts by the body's class: lost (ask for a link), reset (new password), done.
    private static IResult Reset(string page, string mode, string token, string? message, bool ok) =>
        Results.Content(page.Replace("{{mode}}", mode).Replace("{{token}}", WebUtility.HtmlEncode(token))
            .Replace("{{message}}", message == null ? "" : Message(message, ok)), "text/html");
}

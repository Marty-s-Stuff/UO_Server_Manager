using System;
using System.Net.Http;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace ClaudeUO.Host;

/// <summary>
/// Step 8: the web panel. The owner only, this PC only: it listens on 127.0.0.1 and has one password
/// (PBKDF2 hash in &lt;root&gt;/panel.json).
/// </summary>
public static class Panel
{
    private const string Cookie = "claudeuo_session";

    // Actions must send this header; a page on another site can't add it to a form post (CSRF guard,
    // on top of the SameSite=Strict cookie).
    private const string ActionHeader = "X-ClaudeUO";

    private static readonly ConcurrentDictionary<string, (string User, DateTime Expires)> _sessions = new();

    private sealed class PanelConfig
    {
        public int Port { get; set; } = 8793;
        public string? PasswordHash { get; set; }
        public string? Salt { get; set; }
        public int Iterations { get; set; } = 600_000;
    }

    private static string ConfigPath(string root) => Path.Join(root, "panel.json");

    private static PanelConfig LoadConfig(string root) =>
        File.Exists(ConfigPath(root)) ? JsonSerializer.Deserialize<PanelConfig>(File.ReadAllText(ConfigPath(root))) ?? new() : new();

    public static void SetPort(string root, int port)
    {
        var config = LoadConfig(root);
        config.Port = port;
        File.WriteAllText(ConfigPath(root), JsonSerializer.Serialize(config));
    }

    // Either kind: panel accounts, or the single password from before them, which becomes "owner" at the panel's next start.
    public static bool HasPassword(string root) => PanelUsers.Any(root) || LoadConfig(root).PasswordHash != null;

    /// <summary>Setup's and panel-password's: the owner's panel username and password (staff are invited from the panel).</summary>
    public static int SetPassword(string root)
    {
        var config = LoadConfig(root);
        PanelUsers.Migrate(root, config.PasswordHash, config.Salt, config.Iterations);
        Console.Write("Owner's panel username (Enter = owner): ");
        var name = Console.ReadLine()?.Trim() is { Length: > 0 } typed ? typed : "owner";
        Console.Write("New panel password (10 or more characters): ");
        var first = Console.ReadLine() ?? "";
        Console.Write("Again: ");
        if (first != Console.ReadLine())
        {
            throw new HostException("the passwords didn't match");
        }

        var others = PanelUsers.SetOwner(root, name, first);
        if (others.Count > 0)
        {
            Console.WriteLine($"Other owner accounts still sign in with their own passwords: {string.Join(", ", others)}. Remove them on the panel's Staff page if they shouldn't.");
        }

        Console.WriteLine($"Panel owner {name} saved. Start the panel with: uosm panel (then open http://127.0.0.1:{config.Port}/)");
        return 0;
    }

    public static byte[] Hash(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);


    public static int Run(string root)
    {
        var config = LoadConfig(root);
        PanelUsers.Migrate(root, config.PasswordHash, config.Salt, config.Iterations);
        if (!PanelUsers.Any(root))
        {
            throw new HostException("set the panel owner's password first: uosm panel-password");
        }

        var web = Path.Join(AppContext.BaseDirectory, "wwwroot");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        // This PC only: never bound to another address.
        builder.WebHost.UseUrls($"http://127.0.0.1:{config.Port}");
        var app = builder.Build();

        app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value ?? "/";
            // Routes match whatever the case, so every check here must too: /API/staff is /api/staff.
            var lower = path.ToLowerInvariant();
            var user = SignedIn(root, context);
            // The backup copy script has no session; its routes check its own key.
            if (path is "/login" or "/panel.css" or "/join" or "/join/invite" or "/pc-copies/list" or "/pc-copies/get" or "/pc-copies/done" || user != null)
            {
                if (context.Request.Method == "POST" && lower.StartsWith("/api/") && !context.Request.Headers.ContainsKey(ActionHeader))
                {
                    context.Response.StatusCode = 403;
                    return;
                }

                if (user != null && PanelUsers.Needed(context.Request.Method, lower) is { } needed && !PanelUsers.Can(user, needed))
                {
                    StaffLog.Record(root, user.Username, "", $"was refused {context.Request.Method} {path} (needs {needed})");
                    context.Response.StatusCode = 403;
                    await context.Response.WriteAsync($"your panel account can't do that: it needs \"{PanelUsers.Permissions.First(p => p.Key == needed).Label}\"");
                    return;
                }

                try
                {
                    await next(context);
                    if (context.Request.Method == "POST" && lower.StartsWith("/api/") && context.Response.StatusCode < 400)
                    {
                        RecordAction(root, context, path, user?.Username ?? "");
                    }
                }
                catch (HostException e)
                {
                    // Host refusals (bad name, shard running, broken backup) are answers for the page, not server faults.
                    context.Response.StatusCode = 409;
                    await context.Response.WriteAsync(e.Message);
                }

                return;
            }

            if (lower.StartsWith("/api/"))
            {
                context.Response.StatusCode = 401;
                return;
            }

            context.Response.Redirect("/login");
        });

        app.MapGet("/login", () => Results.File(Path.Join(web, "login.html"), "text/html"));
        app.MapPost("/login", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync();
            var user = PanelUsers.SignIn(root, form["username"].ToString().Trim(), form["password"].ToString(), out var refusal);
            if (user == null)
            {
                // Slows down password guessing on top of the lock after repeated misses.
                // Only a real account's name: a stranger's typing (or a password in the wrong box) never lands in the log.
                var known = PanelUsers.Find(root, form["username"].ToString().Trim())?.Username;
                StaffLog.Record(root, known ?? "an unknown name", "", refusal == "locked" ? "sign-in refused: locked after wrong passwords" : "wrong password at sign-in");
                await Task.Delay(1000);
                return Results.Redirect($"/login?{refusal}=1");
            }

            StartSession(context, user.Username);
            StaffLog.Record(root, user.Username, "", "signed in");
            return Results.Redirect("/");
        });
        app.MapGet("/join", () => Results.File(Path.Join(web, "join.html"), "text/html"));
        app.MapGet("/join/invite", (string token) =>
            PanelUsers.FindInvite(root, token) is { } invite ? Results.Json(new { email = invite.Email, invitedBy = invite.InvitedBy }) : Results.NotFound());
        app.MapPost("/join", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync();
            if (form["password"] != form["again"])
            {
                throw new HostException("the passwords didn't match");
            }

            var user = PanelUsers.Join(root, form["token"].ToString(), form["username"].ToString(), form["password"].ToString());
            StartSession(context, user.Username);
            StaffLog.Record(root, user.Username, "", "joined the panel staff");
            return Results.Redirect("/");
        });
        app.MapGet("/api/staff", (HttpContext context) => Results.Json(StaffStatus(root, SignedIn(root, context)!)));
        app.MapPost("/api/staff/{action}", async (HttpContext context, string action) =>
        {
            var me = SignedIn(root, context)!;
            var form = JsonNode.Parse(await new StreamReader(context.Request.Body).ReadToEndAsync())!.AsObject();
            string Text(string key) => form[key]?.GetValue<string>() ?? "";
            List<string> Perms() => form["permissions"]?.AsArray().Select(p => p!.GetValue<string>()).ToList() ?? [];
            switch (action)
            {
                case "password":
                    {
                        PanelUsers.SetPassword(root, me, me.Username, Text("current"), Text("password"));
                        EndSessions(me.Username, context);
                        context.Items[StaffLogKey] = "changed their own password";
                        return Results.Ok();
                    }
                case "set-password":
                    {
                        PanelUsers.SetPassword(root, me, Text("username"), null, Text("password"));
                        EndSessions(Text("username"), context);
                        context.Items[StaffLogKey] = $"set a new password for {Text("username")}";
                        return Results.Ok();
                    }
                case "permissions":
                    {
                        PanelUsers.SetPermissions(root, me, Text("username"), Perms());
                        context.Items[StaffLogKey] = $"set {Text("username")}'s permissions: {string.Join(", ", Perms())}";
                        return Results.Ok();
                    }
                case "remove":
                    {
                        PanelUsers.Remove(root, me, Text("username"));
                        EndSessions(Text("username"), context);
                        context.Items[StaffLogKey] = $"removed staff {Text("username")}";
                        return Results.Ok();
                    }
                case "invite":
                    {
                        // The link points where the inviter reached the panel (e.g. its Cloudflare address), sent by the page.
                        if (!Uri.TryCreate(Text("panelUrl"), UriKind.Absolute, out var panelUrl) || panelUrl.Scheme is not ("http" or "https"))
                        {
                            throw new HostException("the panel address must be an http or https address");
                        }

                        var link = $"{panelUrl.GetLeftPart(UriPartial.Authority)}/join?token={PanelUsers.StartInvite(root, me, Text("email"), Perms())}";
                        context.Items[StaffLogKey] = $"invited {Text("email")} as staff: {string.Join(", ", Perms())}";
                        var mail = Invites.LoadMail(root);
                        if (mail.Password.Length == 0)
                        {
                            return Results.Json(new { link, emailed = false });
                        }

                        Invites.Mail(mail, Text("email"), "You're invited to help run a UO shard",
                            $"{me.Username} invited you to the staff of their Ultima Online shard's control panel (UO Shard Manager).\n\n" +
                            $"Open this link within {PanelUsers.InviteDays} days to choose your username and password:\n{link}\n\nIf you weren't expecting this, ignore it.");
                        return Results.Json(new { link, emailed = true });
                    }
                case "cancel-invite":
                    {
                        PanelUsers.CancelInvite(root, Text("email"));
                        context.Items[StaffLogKey] = $"cancelled the staff invite to {Text("email")}";
                        return Results.Ok();
                    }
                default:
                    {
                        return Results.NotFound();
                    }
            }
        });
        app.MapGet("/logout", (HttpContext context) =>
        {
            if (context.Request.Cookies.TryGetValue(Cookie, out var token) && _sessions.TryRemove(token, out var session))
            {
                StaffLog.Record(root, session.User, "", "signed out");
            }

            context.Response.Cookies.Delete(Cookie);
            return Results.Redirect("/login");
        });

        app.MapGet("/api/shards", () => Results.Text(ListShards(root).ToJsonString(), "application/json"));
        app.MapPost("/api/shards/{name}/{action}", (string name, string action) => ShardAction(root, name, action));
        app.MapGet("/api/new-shard", () => Results.Text(new JsonObject { ["eras"] = Wizard.Eras(root), ["port"] = Wizard.SuggestPort(root) }.ToJsonString(), "application/json"));
        app.MapPost("/api/new-shard", async (HttpContext context) =>
        {
            var form = JsonNode.Parse(await new StreamReader(context.Request.Body).ReadToEndAsync())!;
            Wizard.Make(root, form["name"]!.GetValue<string>(), form["port"]!.GetValue<int>(), form["era"]!.GetValue<string>(),
                form["authentic"]?.GetValue<bool>() ?? false, form["qol"]?.GetValue<bool>() ?? false, form["period"]?.GetValue<bool>() ?? false);
            return Results.Ok();
        });
        // Import world: a shard the owner built from ModernUO themselves, run in place (AddShard); its era is its own.
        app.MapGet("/api/import", () => Results.Text(new JsonObject { ["sdk"] = AddShard.HasSdk(root), ["port"] = Wizard.SuggestPort(root) }.ToJsonString(), "application/json"));
        app.MapGet("/api/import/check", (string folder) => Results.Text(new JsonObject { ["era"] = AddShard.Check(folder) }.ToJsonString(), "application/json"));
        app.MapPost("/api/import", async (HttpContext context) =>
        {
            var form = JsonNode.Parse(await new StreamReader(context.Request.Body).ReadToEndAsync())!;
            AddShard.Add(root, form["name"]!.GetValue<string>(), form["folder"]!.GetValue<string>(), form["port"]!.GetValue<int>(), _ => { });
            return Results.Ok();
        });
        app.MapPost("/api/get-dotnet", () =>
        {
            AddShard.GetDotnet(root);
            return Results.Ok();
        });
        app.MapGet("/api/shards/{name}/settings", (string name) => Results.Text(ReadSettings(new Shard(root, name)).ToJsonString(), "application/json"));
        app.MapPost("/api/shards/{name}/settings", async (HttpContext context, string name) =>
        {
            using var reader = new StreamReader(context.Request.Body);
            WriteSettings(root, new Shard(root, name), JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject());
            return Results.Ok();
        });
        app.MapGet("/api/shards/{name}/analytics", (string name, int days) => Results.Text(Analytics(new Shard(root, name), days).ToJsonString(), "application/json"));
        app.MapGet("/api/login", (HttpContext context) =>
        {
            // Invite codes sign anyone up at their level, so only staff who manage players see them; alerts settings
            // only those who manage settings.
            var me = SignedIn(root, context)!;
            var status = LoginStatus(root);
            if (!PanelUsers.Can(me, "players"))
            {
                status.Remove("invites");
            }

            if (!PanelUsers.Can(me, "settings"))
            {
                status.Remove("alerts");
            }

            return Results.Text(status.ToJsonString(), "application/json");
        });
        app.MapPost("/api/login/{action}", async (HttpContext context, string action) =>
        {
            var form = context.Request.ContentLength > 0
                ? JsonNode.Parse(await new StreamReader(context.Request.Body).ReadToEndAsync())!.AsObject()
                : new JsonObject();
            string? Text(string key) => form[key]?.GetValue<string>() is { Length: > 0 } value ? value : null;
            // Game accounts at Administrator and above can run the shard, so only a panel owner gives or changes them.
            var me = SignedIn(root, context)!;
            if (!me.Owner && action is "add" or "change" or "remove" or "invite")
            {
                var admin = Array.IndexOf(LoginServer.Levels, "Administrator");
                var existing = LoginServer.LoadAccounts(root).FirstOrDefault(a => a.Username.Equals(Text("username"), StringComparison.OrdinalIgnoreCase));
                if (Array.IndexOf(LoginServer.Levels, Text("accessLevel") ?? "Player") >= admin || existing != null && Array.IndexOf(LoginServer.Levels, existing.AccessLevel) >= admin)
                {
                    throw new HostException("only a panel owner can give or change game accounts at Administrator or above");
                }
            }

            // Account names for the staff log; never the passwords these forms also carry.
            context.Items[StaffLogKey] = action switch
            {
                "add" => $"added account {Text("username")} ({Text("accessLevel") ?? "Player"})",
                "remove" => $"removed account {Text("username")}",
                "change" => $"changed account {Text("username")}" + (form["banned"]?.GetValue<bool>() switch { true => ": banned", false => ": unbanned", _ => "" })
                    + (Text("accessLevel") is { } level ? $", level {level}" : "") + (Text("password") != null ? ", new password" : ""),
                "invite" => $"invited {Text("email")}",
                "restore-backup" => $"restored login backup {Text("name")}",
                _ => action
            };
            switch (action)
            {
                case "start":
                    {
                        LoginServer.Start(root);
                        break;
                    }
                case "stop":
                    {
                        LoginServer.Stop(root);
                        break;
                    }
                case "settings":
                    {
                        // "with" keeps the backup times and count, which this form doesn't show; only their copy folder.
                        var current = LoginServer.LoadSettings(root);
                        // Without a mailbox every request would fail on the visitor.
                        if (form["requestAccounts"]?.GetValue<bool>() == true && Invites.LoadMail(root).Password.Length == 0)
                        {
                            throw new HostException("approving sign-ups needs a mailbox: fill in Send from and its app password under Invites first");
                        }

                        current.Backups.CopyTo = Text("backupCopyTo")?.Trim() ?? "";
                        Backups.CheckCopyTo(root, current.Backups.CopyTo);
                        LoginServer.SaveSettings(root, current with
                        {
                            Address = Text("address") ?? "", Port = form["port"]!.GetValue<int>(),
                            SignupPort = form["signupPort"]!.GetValue<int>(), PublicAddress = Text("publicAddress") ?? "",
                            SignupUrl = Text("signupUrl") ?? "",
                            InviteOnly = form["inviteOnly"]?.GetValue<bool>() ?? current.InviteOnly,
                            RequestAccounts = form["requestAccounts"]?.GetValue<bool>() ?? current.RequestAccounts,
                            AutoCreateAccounts = form["autoCreate"]?.GetValue<bool>() ?? current.AutoCreateAccounts,
                            AutoCreatePerAddress = form["autoCreatePerAddress"]?.GetValue<int>() ?? current.AutoCreatePerAddress
                        });
                        break;
                    }
                case "mail":
                    {
                        Invites.SaveMail(root, Text("from") ?? "", Text("password"), form["inviteDays"]!.GetValue<int>());
                        break;
                    }
                case "alerts":
                    {
                        // The webhook is never sent back to the page (anyone with it can post to the channel): empty keeps
                        // the saved one, "none" removes it.
                        var webhook = Text("discordWebhook") switch { null => Alerts.Load(root).DiscordWebhook, "none" => "", var typed => typed };
                        Alerts.Save(root, new Alerts.Settings(webhook, Text("email") ?? "", form["lowDiskGB"]!.GetValue<int>()));
                        break;
                    }
                case "test-alert":
                    {
                        Alerts.Deliver(root, "a test alert from the panel. Alerts reach you here.");
                        break;
                    }
                case "invite":
                    {
                        Invites.Send(root, Text("email") ?? "", Text("accessLevel") ?? "");
                        break;
                    }
                case "cancel-invite":
                    {
                        Invites.Cancel(root, Text("code") ?? "");
                        break;
                    }
                case "backup":
                    {
                        LoginBackups.Make(root, Backups.ManualName());
                        break;
                    }
                case "restore-backup":
                    {
                        LoginBackups.Restore(root, Text("name") ?? "");
                        break;
                    }
                case "add":
                    {
                        LoginServer.SetAccount(root, Text("username") ?? "", Text("password") ?? "", Text("accessLevel"), false, true);
                        break;
                    }
                case "change":
                    {
                        LoginServer.SetAccount(root, Text("username") ?? "", Text("password"), Text("accessLevel"), form["banned"]?.GetValue<bool>(), false);
                        break;
                    }
                case "remove":
                    {
                        LoginServer.RemoveAccount(root, Text("username") ?? "");
                        break;
                    }
                default:
                    {
                        return Results.NotFound();
                    }
            }

            return Results.Ok();
        });
        app.MapGet("/api/updates", () => Results.Text(UpdateStatus(root).ToJsonString(), "application/json"));
        app.MapGet("/api/uosm-version", async () => Results.Text((await NewerUosm(root)).ToJsonString(), "application/json"));
        app.MapPost("/api/shards/{name}/update", (string name) => { Updates.Update(root, new Shard(root, name), _ => { }); return Results.Ok(); });
        app.MapPost("/api/shards/{name}/rollback", (string name) => { Updates.Rollback(root, new Shard(root, name), _ => { }); return Results.Ok(); });
        // A game command ("[DoorGen") run by the shard's console staff character; waits, as [Decorate can take a while.
        app.MapPost("/api/shards/{name}/command", async (HttpContext context, string name) =>
        {
            var shard = new Shard(root, name);
            var text = JsonNode.Parse(await new StreamReader(context.Request.Body).ReadToEndAsync())!["text"]!.GetValue<string>().Trim();
            context.Items[StaffLogKey] = "ran " + (text.StartsWith('[') ? text : "[" + text);
            var reply = ControlClient.Send(HostSettings.Load(shard).ControlPort, shard.ReadToken(), text.StartsWith('[') ? text : "[" + text, 660);
            return reply != null && reply.StartsWith("ok") ? Results.Text(reply[2..].Trim()) : Results.Conflict(reply ?? "shard not reachable");
        });
        app.MapPost("/api/shards/{name}/kick", async (HttpContext context, string name) =>
        {
            var shard = new Shard(root, name);
            var account = JsonNode.Parse(await new StreamReader(context.Request.Body).ReadToEndAsync())!["account"]!.GetValue<string>().Trim();
            context.Items[StaffLogKey] = $"kicked {account}";
            var reply = ControlClient.Send(HostSettings.Load(shard).ControlPort, shard.ReadToken(), "kick " + account);
            return reply != null && reply.StartsWith("ok") ? Results.Ok() : Results.Text(reply?.Replace("error ", "") ?? "shard not reachable", statusCode: 409);
        });
        app.MapGet("/api/shards/{name}/console",(string name) => Results.Text(ConsoleTail(new Shard(root, name)), "text/plain"));
        app.MapGet("/api/shards/{name}/backups", (string name) => Results.Text(ListBackups(new Shard(root, name)).ToJsonString(), "application/json"));
        app.MapPost("/api/shards/{name}/backups/{backup}/{action}", (HttpContext context, string name, string backup, string action) =>
        {
            context.Items[StaffLogKey] = action == "restore-player" ? $"restored {context.Request.Query["character"]} from backup {backup}" : $"{action} backup {backup}";
            return BackupAction(root, name, backup, action, context.Request.Query);
        });
        // A download is a GET, which staff may normally do, but a whole world or the accounts are the owner's alone.
        app.MapGet("/api/backup-download", (HttpContext context, string shard, string name) =>
        {
            var me = SignedIn(root, context)!;
            return me.Owner ? DownloadBackup(root, me.Username, shard, name) : Results.Text("only a panel owner can download backups", statusCode: 403);
        });
        app.MapGet("/api/pc-copies", (HttpContext context) => SignedIn(root, context)!.Owner
            ? Results.Json(PcCopies.Computers(root).Select(c => new { name = c.Name, addedBy = c.AddedBy, addedUtc = c.AddedUtc, lastUtc = c.LastUtc, late = PcCopies.IsLate(c) }))
            : Results.StatusCode(403));
        app.MapPost("/api/pc-copies/{action}", async (HttpContext context, string action) =>
        {
            var me = SignedIn(root, context)!;
            if (!me.Owner)
            {
                throw new HostException("only a panel owner can set up backup copies");
            }

            var form = JsonNode.Parse(await new StreamReader(context.Request.Body).ReadToEndAsync())!.AsObject();
            var computer = form["name"]!.GetValue<string>();
            switch (action)
            {
                case "add":
                    {
                        context.Items[StaffLogKey] = $"let the computer {computer} copy backups";
                        return Results.Text(PcCopies.Add(root, me, computer, form["panelUrl"]!.GetValue<string>(), form["keep"]!.GetValue<int>()));
                    }
                case "remove":
                    {
                        context.Items[StaffLogKey] = $"stopped the computer {computer} from copying backups";
                        PcCopies.Remove(root, computer);
                        return Results.Ok();
                    }
                default:
                    {
                        return Results.NotFound();
                    }
            }
        });
        app.MapGet("/pc-copies/{action}", (HttpContext context, string action, string? shard, string? name) =>
        {
            if (PcCopies.Find(root, context.Request.Headers["X-UOSM-Key"].ToString()) is not { } computer)
            {
                return Results.StatusCode(401);
            }

            switch (action)
            {
                case "list":
                    {
                        return Results.Json(new { uosm = 1, backups = PcCopies.List(root).Select(b => new { shard = b.Shard, name = b.Name }) });
                    }
                case "get":
                    {
                        return DownloadBackup(root, $"computer {computer.Name}", shard ?? "", name ?? "");
                    }
                case "done":
                    {
                        PcCopies.Collected(root, computer);
                        return Results.Ok();
                    }
                default:
                    {
                        return Results.NotFound();
                    }
            }
        });
        app.MapGet("/api/health", () => Results.Text(Health.Machine(root).ToJsonString(), "application/json"));
        app.MapGet("/api/staff-log", (string? shard, int? days) =>
        {
            // A shard name only: never a path that climbs out of shards\.
            if (shard is { Length: > 0 } && (shard.Contains("..") || shard.IndexOfAny(['/', '\\', ':']) >= 0))
            {
                return Results.NotFound();
            }

            return Results.Json(StaffLog.Read(root, shard ?? "", Math.Clamp(days ?? 7, 1, 365)), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        });

        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = new PhysicalFileProvider(web) });
        // no-cache = ask the panel each time (a cheap 304 when unchanged), so a host update shows at once.
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(web),
            OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache"
        });

        Console.WriteLine($"UO Shard Manager panel on http://127.0.0.1:{config.Port}/ (this PC only). Ctrl+C to stop.");
        app.Run();
        return 0;
    }

    // Looked up on every request, so a removed account or changed permissions apply at once, mid-session.
    private static PanelUsers.User? SignedIn(string root, HttpContext context) =>
        context.Request.Cookies.TryGetValue(Cookie, out var token) && _sessions.TryGetValue(token, out var session) && session.Expires > DateTime.UtcNow
            ? PanelUsers.Find(root, session.User)
            : null;

    private static void StartSession(HttpContext context, string username)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        _sessions[token] = (username, DateTime.UtcNow.AddHours(12));
        // Secure when the browser reached the panel over HTTPS (directly, or through a tunnel such as Cloudflare's).
        var https = context.Request.IsHttps || context.Request.Headers["X-Forwarded-Proto"] == "https";
        context.Response.Cookies.Append(Cookie, token, new CookieOptions { HttpOnly = true, Secure = https, SameSite = SameSiteMode.Strict, Path = "/" });
        foreach (var (old, session) in _sessions)
        {
            if (session.Expires < DateTime.UtcNow)
            {
                _sessions.TryRemove(old, out _);
            }
        }
    }

    // A new password or a removal signs that person out everywhere, except this browser when it's your own.
    private static void EndSessions(string username, HttpContext context)
    {
        context.Request.Cookies.TryGetValue(Cookie, out var mine);
        foreach (var (token, session) in _sessions)
        {
            if (session.User.Equals(username, StringComparison.OrdinalIgnoreCase) && token != mine)
            {
                _sessions.TryRemove(token, out _);
            }
        }
    }

    // Everyone sees who they are and what they may do; the staff list and invites only with the staff permission.
    private static object StaffStatus(string root, PanelUsers.User me)
    {
        var manager = PanelUsers.Can(me, "staff");
        return new
        {
            me = new { username = me.Username, owner = me.Owner, permissions = me.Permissions },
            permissions = PanelUsers.Permissions.Select(p => new { key = p.Key, label = p.Label }),
            users = manager ? PanelUsers.All(root).Select(u => new { username = u.Username, email = u.Email, owner = u.Owner, permissions = u.Permissions }) : null,
            invites = manager ? PanelUsers.Invites(root).Select(i => new { email = i.Email, permissions = i.Permissions, expiresUtc = i.ExpiresUtc, invitedBy = i.InvitedBy }) : null,
            mailReady = Invites.LoadMail(root).Password.Length > 0
        };
    }

    private static JsonArray ListShards(string root)
    {
        var list = new JsonArray();
        var shards = Path.Join(root, "shards");
        foreach (var folder in Directory.Exists(shards) ? Directory.GetDirectories(shards).Order().ToArray() : [])
        {
            try
            {
                var shard = new Shard(root, Path.GetFileName(folder));
                var report = ShardReport.Build(shard);
                var era = Path.Join(shard.Folder, "Configuration", "expansion.json");
                var expansion = File.Exists(era) ? JsonNode.Parse(File.ReadAllText(era)) : null;
                report["eraName"] = expansion?["Name"]?.GetValue<string>();
                // The shard page greys out world-building buttons that don't fit the era or its maps.
                report["eraId"] = expansion?["Id"]?.GetValue<int>();
                report["maps"] = expansion?["MapSelectionFlags"]?.DeepClone();
                report["eraAuthentic"] = shard.ServerSetting("claudeuo.eraPack.authentic") == "true";
                list.Add(report);
            }
            catch (HostException)
            {
                // Not a complete shard folder (for example one being created right now).
            }
        }

        return list;
    }

    // The settings page edits host.json plus some ModernUO settings: the autosave interval and the era packs.
    // An era without its own pack has no eraPeriod.
    private static JsonObject ReadSettings(Shard shard)
    {
        var settings = JsonNode.Parse(HostSettings.Load(shard).ToJson())!.AsObject();
        settings["saveMinutes"] = TimeSpan.TryParse(shard.ServerSetting("autosave.saveDelay"), out var delay) ? (int)delay.TotalMinutes : 5;
        // An added shard runs its own ModernUO, which doesn't have the packs.
        if (!shard.Added)
        {
            settings["eraAuthentic"] = shard.ServerSetting("claudeuo.eraPack.authentic") == "true";
            settings["eraQol"] = shard.ServerSetting("claudeuo.eraPack.qol") == "true";
        }

        if (PeriodPack(shard) is { } pack)
        {
            settings["eraPeriod"] = shard.ServerSetting("claudeuo.eraPack.period") == "true";
            settings["eraPeriodPack"] = pack;
        }

        settings["defaults"] = JsonNode.Parse(new HostSettings().ToJson());
        return settings;
    }

    private static string? PeriodPack(Shard shard)
    {
        var era = Path.Join(shard.Folder, "Configuration", "expansion.json");
        return !shard.Added && File.Exists(era) ? Wizard.PeriodPacks.GetValueOrDefault(JsonNode.Parse(File.ReadAllText(era))?["Id"]?.GetValue<int>() ?? 0) : null;
    }

    public static void WriteSettings(string root, Shard shard, JsonObject body)
    {
        var saveMinutes = body["saveMinutes"]?.GetValue<int>() ?? throw new HostException("missing saveMinutes");
        body.Remove("saveMinutes");
        var authentic = body["eraAuthentic"]?.GetValue<bool>();
        var qol = body["eraQol"]?.GetValue<bool>();
        var period = body["eraPeriod"]?.GetValue<bool>();
        body.Remove("eraPeriod");
        body.Remove("eraPeriodPack");
        body.Remove("eraAuthentic");
        body.Remove("eraQol");
        body.Remove("defaults");
        var settings = HostSettings.Parse(body.ToJsonString());

        if (saveMinutes is < 1 or > 1440)
        {
            throw new HostException("save every 1 to 1440 minutes");
        }

        settings.Motd = settings.Motd.Trim();
        // Messages go to the shard one line each over the control channel, which refuses line breaks.
        if (settings.Motd.Length > 200 || settings.Motd.Any(char.IsControl) || settings.Messages.Any(m => m.Text.Any(char.IsControl)))
        {
            throw new HostException("messages are one line of up to 200 characters");
        }

        foreach (var m in settings.Messages)
        {
            m.Text = m.Text.Trim();
            m.Times = m.Times.Select(t => t.Trim()).Where(t => t.Length > 0).ToArray();
            if (m.Text.Length is 0 or > 200)
            {
                throw new HostException("a message is 1 to 200 characters");
            }

            if (m.Times.Any(t => !TimeSpan.TryParseExact(t, @"hh\:mm", null, out _)) || m.EveryMinutes is < 0 or > 10080 || m.Times.Length == 0 && m.EveryMinutes == 0)
            {
                throw new HostException($"\"{m.Text}\" needs times like 18:00 and/or an every-minutes count (up to 10080)");
            }
        }

        settings.Backups.CopyTo = settings.Backups.CopyTo.Trim();
        Backups.CheckCopyTo(root, settings.Backups.CopyTo);
        settings.CopyWorldFrom = settings.CopyWorldFrom.Trim();
        if (settings.CopyWorldFrom.Length > 0 &&
            (settings.CopyWorldFrom == shard.Name || !Directory.Exists(Path.Join(root, "shards", settings.CopyWorldFrom))))
        {
            throw new HostException("copy the world from another shard on this server");
        }

        // The game's shard list holds 31 Latin-1 characters, and the login server adds " (offline)" when it's down.
        settings.DisplayName = settings.DisplayName.Trim();
        if (settings.DisplayName.Length > 21 || settings.DisplayName.Any(c => c is < ' ' or > '\u00ff'))
        {
            throw new HostException("the shard name can be up to 21 plain letters, digits and symbols");
        }

        if (settings.Backups.Keep < 1 || settings.CrashRestart.MaxFastFailures < 1)
        {
            throw new HostException("keep at least 1 backup, and allow at least 1 crash restart");
        }

        if (settings.Backups.Times.Length == 0 || settings.Backups.Times.Any(t => !TimeSpan.TryParseExact(t, @"hh\:mm", null, out _)))
        {
            throw new HostException("backup times must be HH:mm, at least one");
        }

        if (settings.Restarts.Times.Any(t => !TimeSpan.TryParseExact(t, @"hh\:mm", null, out _)) || settings.Restarts.WarnMinutes is < 1 or > 120)
        {
            throw new HostException("restart times must be HH:mm, and the warning 1 to 120 minutes");
        }

        // The control port and exit code are wired into the running server; the page can't change them.
        var current = HostSettings.Load(shard);
        settings.ControlPort = current.ControlPort;
        settings.RestartExitCode = current.RestartExitCode;
        settings.Save(shard);
        // The message of the day changes at once in a running shard; the rest waits for its next start.
        if (settings.Motd != current.Motd && shard.IsHosted())
        {
            ControlClient.Send(settings.ControlPort, shard.ReadToken(), ("motd " + settings.Motd).Trim());
        }

        shard.SetServerSetting("autosave.saveDelay", TimeSpan.FromMinutes(saveMinutes).ToString("c"));
        // ModernUO's own name for itself (its status and listing) follows the name players see; the folder never changes.
        // Only on a rename, so saving other settings never resets a name set by hand; an imported world keeps its own,
        // so deleting it here still gives its folder back as it was.
        if (!shard.Added && settings.DisplayName != current.DisplayName)
        {
            shard.SetServerSetting("serverListing.serverName", settings.DisplayName.Length > 0 ? settings.DisplayName : shard.Name);
        }

        if (authentic != null && !shard.Added)
        {
            if (authentic.Value && shard.ServerSetting("claudeuo.eraPack.authentic") != "true")
            {
                Wizard.ApplyAuthenticPreset(Path.Join(shard.Folder, "Configuration"));
            }

            shard.SetServerSetting("claudeuo.eraPack.authentic", authentic.Value ? "true" : "false");
            shard.SetServerSetting("claudeuo.eraPack.qol", authentic.Value && qol == true ? "true" : "false");
        }

        if (period != null && PeriodPack(shard) != null)
        {
            var on = period.Value && authentic != true;
            if (on && shard.ServerSetting("claudeuo.eraPack.period") != "true")
            {
                Wizard.ApplyAuthenticPreset(Path.Join(shard.Folder, "Configuration"));
            }

            shard.SetServerSetting("claudeuo.eraPack.period", on ? "true" : "false");
        }
    }

    // Raw records for the analytics page: online samples for the period, and play sessions for twice the period so
    // the page can compare with the period before. The page does the sums; a year of one shard is a few MB.
    private static JsonObject Analytics(Shard shard, int days)
    {
        days = Math.Clamp(days, 1, 366);
        var now = DateTime.UtcNow;
        return new JsonObject
        {
            ["samples"] = ReadRecords(shard, "online", now.AddDays(-days), "utc"),
            ["sessions"] = ReadRecords(shard, "sessions", now.AddDays(-2 * days), "endUtc")
        };
    }

    private static JsonArray ReadRecords(Shard shard, string kind, DateTime fromUtc, string timeField)
    {
        var list = new JsonArray();
        for (var month = new DateTime(fromUtc.Year, fromUtc.Month, 1); month <= DateTime.UtcNow; month = month.AddMonths(1))
        {
            var file = Path.Join(shard.AnalyticsFolder, $"{kind}-{month:yyyy-MM}.jsonl");
            if (!File.Exists(file))
            {
                continue;
            }

            // The server and host append to these while the panel reads them.
            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    if (line.Length > 0 && JsonNode.Parse(line) is JsonObject record &&
                        record[timeField]?.GetValue<DateTime>() >= fromUtc)
                    {
                        list.Add(record);
                    }
                }
                catch (JsonException)
                {
                    // The last line can be half-written while the panel reads it.
                }
            }
        }

        return list;
    }

    // Password hashes never leave the host: the page gets names, levels and bans only.
    private static JsonObject LoginStatus(string root)
    {
        var settings = LoginServer.LoadSettings(root);
        var mail = Invites.LoadMail(root);
        var log = LoginServer.LogFile(root);
        return new JsonObject
        {
            ["running"] = LoginServer.IsRunning(root),
            ["address"] = settings.Address,
            ["port"] = settings.Port,
            ["signupPort"] = settings.SignupPort,
            ["publicAddress"] = settings.PublicAddress,
            ["signupUrl"] = settings.SignupUrl,
            ["inviteOnly"] = settings.InviteOnly,
            ["requestAccounts"] = settings.RequestAccounts,
            ["autoCreate"] = settings.AutoCreateAccounts,
            ["autoCreatePerAddress"] = settings.AutoCreatePerAddress,
            ["backups"] = new JsonObject
            {
                ["enabled"] = settings.Backups.Enabled, ["times"] = string.Join(", ", settings.Backups.Times), ["keep"] = settings.Backups.Keep, ["copyTo"] = settings.Backups.CopyTo,
                ["list"] = new JsonArray(LoginBackups.List(root).Select(n => (JsonNode)n).ToArray())
            },
            // The app password is never sent back: only whether one is saved.
            ["mail"] = new JsonObject { ["from"] = mail.From, ["hasPassword"] = mail.Password.Length > 0, ["inviteDays"] = mail.InviteDays },
            ["alerts"] = Alerts.Load(root) is var alerts
                ? new JsonObject { ["hasWebhook"] = alerts.DiscordWebhook.Length > 0, ["email"] = alerts.Email, ["lowDiskGB"] = alerts.LowDiskGB }
                : null,
            ["invites"] = new JsonArray(Invites.Load(root).OrderByDescending(i => i.SentUtc).Select(i => (JsonNode)new JsonObject
            {
                ["code"] = i.Code, ["email"] = i.Email, ["accessLevel"] = i.AccessLevel, ["sentUtc"] = i.SentUtc,
                ["expiresUtc"] = i.ExpiresUtc, ["usedBy"] = i.UsedBy
            }).ToArray()),
            ["levels"] = new JsonArray(LoginServer.Levels.Select(l => (JsonNode)l).ToArray()),
            ["accounts"] = new JsonArray(LoginServer.LoadAccounts(root).Select(a => (JsonNode)new JsonObject
            {
                ["username"] = a.Username, ["accessLevel"] = a.AccessLevel, ["banned"] = a.Banned
            }).ToArray()),
            ["shards"] = new JsonArray(LoginServer.Shards(root).Select(s => (JsonNode)new JsonObject
            {
                ["name"] = s.Name, ["port"] = s.GamePort(), ["running"] = s.IsHosted()
            }).ToArray()),
            // ReadWrite share: the login server may be appending at this moment.
            ["log"] = File.Exists(log)
                ? string.Join("\n", new StreamReader(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)).ReadToEnd()
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(30))
                : ""
        };
    }

    private static JsonObject? _release;
    private static DateTime _releaseChecked;

    // UO Shard Manager's own newest release (tools\update-source.txt), checked at most once a day; update.cmd installs it.
    private static async Task<JsonObject> NewerUosm(string root)
    {
        var current = File.Exists(Path.Join(root, "version.txt")) ? File.ReadAllText(Path.Join(root, "version.txt")).Trim() : "";
        var source = File.Exists(Path.Join(root, "tools", "update-source.txt"))
            ? File.ReadLines(Path.Join(root, "tools", "update-source.txt")).FirstOrDefault(l => l.Trim().StartsWith("http"))?.Trim()
            : null;
        if (source != null && !source.Contains("OWNER/REPO") && DateTime.UtcNow - _releaseChecked > TimeSpan.FromDays(1))
        {
            _releaseChecked = DateTime.UtcNow;
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("uosm-updater");
                _release = JsonNode.Parse(await http.GetStringAsync(source))!.AsObject();
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
            {
                // Offline or no release yet: tried again tomorrow.
            }
        }

        var latest = _release?["tag_name"]?.GetValue<string>().TrimStart('v') ?? "";
        return new JsonObject
        {
            ["current"] = current,
            ["latest"] = latest,
            ["newer"] = string.CompareOrdinal(latest, current) > 0,
            ["notes"] = _release?["body"]?.GetValue<string>() ?? ""
        };
    }

    private static JsonObject UpdateStatus(string root)
    {
        var shards = new JsonArray();
        foreach (var folder in Directory.Exists(Path.Join(root, "shards")) ? Directory.GetDirectories(Path.Join(root, "shards")).Order().ToArray() : [])
        {
            try
            {
                var shard = new Shard(root, Path.GetFileName(folder));
                var history = new JsonArray();
                if (File.Exists(Updates.HistoryFile(shard)))
                {
                    foreach (var line in File.ReadAllLines(Updates.HistoryFile(shard)).TakeLast(20))
                    {
                        history.Add(JsonNode.Parse(line));
                    }
                }

                shards.Add(new JsonObject
                {
                    ["shard"] = shard.Name,
                    ["running"] = shard.IsHosted(),
                    ["changes"] = Updates.Changes(root, shard).Count,
                    ["buildUtc"] = Updates.BuildTime(shard.Folder),
                    ["previousUtc"] = Updates.PreviousBuildTime(shard),
                    ["history"] = history
                });
            }
            catch (HostException)
            {
                // Not a complete shard folder.
            }
        }

        return new JsonObject { ["currentUtc"] = Updates.BuildTime(Updates.BuildFolder(root)), ["shards"] = shards };
    }

    private static string ConsoleTail(Shard shard)
    {
        var log = Path.Join(shard.LogFolder, "host-console.log");
        if (!File.Exists(log))
        {
            return "";
        }

        // The host keeps the log open for writing; share it, and read only the end of a log that grows for weeks.
        using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(Math.Max(0, stream.Length - 64 * 1024), SeekOrigin.Begin);
        var lines = new StreamReader(stream).ReadToEnd().Split('\n');
        // Without the shard's folder in front of file names: it's long, and can hold the owner's name.
        return string.Join('\n', lines[Math.Max(1, lines.Length - 200)..]).Replace(shard.Folder + Path.DirectorySeparatorChar, "");
    }

    private static IResult DownloadBackup(string root, string who, string shard, string name)
    {
        var folder = PcCopies.FolderOf(root, shard, name);
        StaffLog.Record(root, who, shard == PcCopies.Login ? "login server" : shard, $"downloaded backup {name}");
        return Results.Stream(to => PcCopies.WriteZip(folder, to), "application/zip", $"{shard.TrimStart('_')}_{name}.zip");
    }

    private static JsonArray ListBackups(Shard shard)
    {
        var list = new JsonArray();
        var folder = Backups.Folder(shard);
        foreach (var backup in Directory.Exists(folder) ? Directory.GetDirectories(folder) : [])
        {
            var files = new DirectoryInfo(backup).GetFiles("*", SearchOption.AllDirectories);
            list.Add(new JsonObject
            {
                ["name"] = Path.GetFileName(backup),
                ["madeUtc"] = MadeAt(backup),
                ["bytes"] = files.Sum(f => f.Length),
                ["check"] = File.Exists(SaveCheck.BrokenFile(backup)) ? "broken"
                    : File.Exists(SaveCheck.VerifiedFile(backup)) ? "ok" : "none"
            });
        }

        return list;
    }

    // Backup names carry their local time (yyyy-MM-dd_HHmm, manual_/pre-restore_ + yyyy-MM-dd_HHmmss); a moved
    // folder keeps its old creation time, so the name is the reliable source.
    private static DateTime MadeAt(string backup)
    {
        var name = Path.GetFileName(backup);
        var stamp = name[(name.IndexOf('_') is var i && i >= 0 && !char.IsDigit(name[0]) ? i + 1 : 0)..];
        return DateTime.TryParseExact(stamp, ["yyyy-MM-dd_HHmm", "yyyy-MM-dd_HHmmss"], null, System.Globalization.DateTimeStyles.AssumeLocal, out var made)
            ? made.ToUniversalTime()
            : Directory.GetCreationTimeUtc(backup);
    }

    private const string StaffLogKey = "staffLog";
    private static readonly object _restoringPlayer = new();

    // Every action that worked, as "<shard> | <what>": what a handler put in StaffLogKey, else the route's own words.
    private static void RecordAction(string root, HttpContext context, string path, string who)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[1..];
        var (shard, what) = parts switch
        {
            [var area, var name, .. var rest] when area.Equals("shards", StringComparison.OrdinalIgnoreCase) => (name, string.Join(" ", rest)),
            [var area, var action] when area.Equals("login", StringComparison.OrdinalIgnoreCase) => ("login server", action),
            _ => ("", string.Join(" ", parts))
        };
        StaffLog.Record(root, who, shard, context.Items[StaffLogKey] as string ?? what);
    }

    private static IResult BackupAction(string root, string name, string backup, string action, IQueryCollection query)
    {
        var shard = new Shard(root, name);
        var path = Path.Join(Backups.Folder(shard), backup);
        if (backup.Contains("..") || !Directory.Exists(path))
        {
            return Results.NotFound();
        }

        switch (action)
        {
            case "verify":
                {
                    var broken = SaveCheck.Verify(root, shard, path, HostSettings.Load(shard).Backups.CheckTimeoutSeconds);
                    return broken == null ? Results.Ok() : Results.Conflict(broken);
                }
            case "restore":
                {
                    // As the approved design says: stop (which saves), keep the current world as a backup, load, start again.
                    var wasRunning = shard.IsHosted();
                    if (wasRunning && Program.Command(shard, "stop") != 0)
                    {
                        return Results.Conflict("the shard did not stop; nothing was restored");
                    }

                    SaveCheck.Restore(shard, path);
                    return !wasRunning || Program.Start(root, shard) == 0 ? Results.Ok() : Results.Conflict("restored, but it did not start again");
                }
            case "restore-player":
                {
                    // The shard keeps running: the backup is loaded in the save check's throwaway copy, and only the
                    // packed character goes into the live world, as a bag in their bank.
                    if (!shard.IsHosted())
                    {
                        return Results.Text("start the shard first: the player is restored into the running world", statusCode: 409);
                    }

                    // One at a time: the package file is shared, so a second restore must not take or delete the first's.
                    lock (_restoringPlayer)
                    {
                        var broken = SaveCheck.Verify(root, shard, path, HostSettings.Load(shard).Backups.CheckTimeoutSeconds, exportCharacter: query["character"].ToString().Trim());
                        if (broken != null)
                        {
                            return Results.Text(broken, statusCode: 409);
                        }

                        var reply = ControlClient.Send(HostSettings.Load(shard).ControlPort, shard.ReadToken(), $"restoreplayer {(query["skills"] == "1" ? 1 : 0)} {backup} {SaveCheck.ExportFile(shard)}", 90);
                        File.Delete(SaveCheck.ExportFile(shard));
                        return reply != null && reply.StartsWith("ok ") ? Results.Text(reply[3..]) : Results.Text(reply?.Replace("error ", "") ?? "shard not reachable", statusCode: 409);
                    }
                }
            default:
                {
                    return Results.NotFound();
                }
        }
    }

    private static IResult ShardAction(string root, string name, string action)
    {
        var shard = new Shard(root, name);
        switch (action)
        {
            case "start":
                {
                    return Program.Start(root, shard) == 0 ? Results.Ok() : Results.Conflict("could not start; see its console log");
                }
            case "stop" or "restart" or "save":
                {
                    // Answered at once; the page polls /api/shards to watch the shard stop or come back.
                    var reply = ControlClient.Send(HostSettings.Load(shard).ControlPort, shard.ReadToken(), action);
                    return reply != null && reply.StartsWith("ok") ? Results.Ok() : Results.Conflict(reply ?? "shard not reachable");
                }
            case "delete":
                {
                    Wizard.Delete(root, name);
                    return Results.Ok();
                }
            case "backup":
                {
                    // The backup runs after this answers, so a stopped shard must be refused here or the click does nothing.
                    if (!shard.IsHosted())
                    {
                        throw new HostException($"start {shard.Name} first: a backup saves the running world");
                    }

                    _ = Task.Run(() =>
                    {
                        var settings = HostSettings.Load(shard);
                        var backup = Backups.ManualName();
                        if (Backups.Run(shard, settings, backup) == null && settings.Backups.CheckAfterBackup)
                        {
                            SaveCheck.Verify(root, shard, Path.Join(Backups.Folder(shard), backup), settings.Backups.CheckTimeoutSeconds);
                        }
                    });
                    return Results.Accepted();
                }
            default:
                {
                    return Results.NotFound();
                }
        }
    }
}

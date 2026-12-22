using System;
using System.Net.Http;
using System.Collections.Concurrent;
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

    private static readonly ConcurrentDictionary<string, DateTime> _sessions = new();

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

    public static bool HasPassword(string root) => LoadConfig(root).PasswordHash != null;

    public static int SetPassword(string root)
    {
        Console.Write("New panel password: ");
        var first = Console.ReadLine() ?? "";
        Console.Write("Again: ");
        if (first.Length < 8 || first != Console.ReadLine())
        {
            throw new HostException("passwords didn't match, or shorter than 8 characters");
        }

        var config = LoadConfig(root);
        var salt = RandomNumberGenerator.GetBytes(16);
        config.Salt = Convert.ToBase64String(salt);
        config.PasswordHash = Convert.ToBase64String(Hash(first, salt, config.Iterations));
        File.WriteAllText(ConfigPath(root), JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Panel password saved. Start the panel with: uosm panel (then open http://127.0.0.1:{config.Port}/)");
        return 0;
    }

    private static byte[] Hash(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);

    private static bool CheckPassword(PanelConfig config, string password) =>
        config.PasswordHash != null && config.Salt != null &&
        CryptographicOperations.FixedTimeEquals(
            Hash(password, Convert.FromBase64String(config.Salt), config.Iterations),
            Convert.FromBase64String(config.PasswordHash)
        );

    public static int Run(string root)
    {
        var config = LoadConfig(root);
        if (config.PasswordHash == null)
        {
            throw new HostException("set a panel password first: uosm panel-password");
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
            if (path is "/login" or "/panel.css" || IsSignedIn(context))
            {
                if (context.Request.Method == "POST" && path.StartsWith("/api/") && !context.Request.Headers.ContainsKey(ActionHeader))
                {
                    context.Response.StatusCode = 403;
                    return;
                }

                try
                {
                    await next(context);
                }
                catch (HostException e)
                {
                    // Host refusals (bad name, shard running, broken backup) are answers for the page, not server faults.
                    context.Response.StatusCode = 409;
                    await context.Response.WriteAsync(e.Message);
                }

                return;
            }

            if (path.StartsWith("/api/"))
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
            if (!CheckPassword(config, form["password"].ToString()))
            {
                // Slows down password guessing; the panel has one user, so this costs nothing.
                await Task.Delay(1000);
                return Results.Redirect("/login?wrong=1");
            }

            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            _sessions[token] = DateTime.UtcNow.AddHours(12);
            context.Response.Cookies.Append(Cookie, token, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/" });
            return Results.Redirect("/");
        });
        app.MapGet("/logout", (HttpContext context) =>
        {
            if (context.Request.Cookies.TryGetValue(Cookie, out var token))
            {
                _sessions.TryRemove(token, out _);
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
            Wizard.Make(root, form["name"]!.GetValue<string>(), form["port"]!.GetValue<int>(), form["era"]!.GetValue<string>());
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
        app.MapGet("/api/login", () => Results.Text(LoginStatus(root).ToJsonString(), "application/json"));
        app.MapPost("/api/login/{action}", async (HttpContext context, string action) =>
        {
            var form = context.Request.ContentLength > 0
                ? JsonNode.Parse(await new StreamReader(context.Request.Body).ReadToEndAsync())!.AsObject()
                : new JsonObject();
            string? Text(string key) => form[key]?.GetValue<string>() is { Length: > 0 } value ? value : null;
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
                        // "with" keeps the backup settings, which this form doesn't show.
                        LoginServer.SaveSettings(root, LoginServer.LoadSettings(root) with
                        {
                            Address = Text("address") ?? "", Port = form["port"]!.GetValue<int>(),
                            SignupPort = form["signupPort"]!.GetValue<int>(), PublicAddress = Text("publicAddress") ?? "",
                            SignupUrl = Text("signupUrl") ?? ""
                        });
                        break;
                    }
                case "mail":
                    {
                        Invites.SaveMail(root, Text("from") ?? "", Text("password"), form["inviteDays"]!.GetValue<int>());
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
            var reply = ControlClient.Send(HostSettings.Load(shard).ControlPort, shard.ReadToken(), text.StartsWith('[') ? text : "[" + text, 660);
            return reply != null && reply.StartsWith("ok") ? Results.Text(reply[2..].Trim()) : Results.Conflict(reply ?? "shard not reachable");
        });
        app.MapGet("/api/shards/{name}/console",(string name) => Results.Text(ConsoleTail(new Shard(root, name)), "text/plain"));
        app.MapGet("/api/shards/{name}/backups", (string name) => Results.Text(ListBackups(new Shard(root, name)).ToJsonString(), "application/json"));
        app.MapPost("/api/shards/{name}/backups/{backup}/{action}", (string name, string backup, string action) => BackupAction(root, name, backup, action));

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

    private static bool IsSignedIn(HttpContext context) =>
        context.Request.Cookies.TryGetValue(Cookie, out var token) &&
        _sessions.TryGetValue(token, out var expires) && expires > DateTime.UtcNow;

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
                list.Add(report);
            }
            catch (HostException)
            {
                // Not a complete shard folder (for example one being created right now).
            }
        }

        return list;
    }

    // The settings page edits host.json plus one ModernUO setting, the autosave interval.
    private static JsonObject ReadSettings(Shard shard)
    {
        var settings = JsonNode.Parse(HostSettings.Load(shard).ToJson())!.AsObject();
        settings["saveMinutes"] = TimeSpan.TryParse(shard.ServerSetting("autosave.saveDelay"), out var delay) ? (int)delay.TotalMinutes : 5;
        settings["defaults"] = JsonNode.Parse(new HostSettings().ToJson());
        return settings;
    }

    private static void WriteSettings(string root, Shard shard, JsonObject body)
    {
        var saveMinutes = body["saveMinutes"]?.GetValue<int>() ?? throw new HostException("missing saveMinutes");
        body.Remove("saveMinutes");
        body.Remove("defaults");
        var settings = HostSettings.Parse(body.ToJsonString());

        if (saveMinutes is < 1 or > 1440)
        {
            throw new HostException("save every 1 to 1440 minutes");
        }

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
        shard.SetServerSetting("autosave.saveDelay", TimeSpan.FromMinutes(saveMinutes).ToString("c"));
        // ModernUO's own name for itself (its status and listing) follows the name players see; the folder never changes.
        // Only on a rename, so saving other settings never resets a name set by hand; an imported world keeps its own,
        // so deleting it here still gives its folder back as it was.
        if (!shard.Added && settings.DisplayName != current.DisplayName)
        {
            shard.SetServerSetting("serverListing.serverName", settings.DisplayName.Length > 0 ? settings.DisplayName : shard.Name);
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
            ["backups"] = new JsonObject
            {
                ["enabled"] = settings.Backups.Enabled, ["times"] = string.Join(", ", settings.Backups.Times), ["keep"] = settings.Backups.Keep,
                ["list"] = new JsonArray(LoginBackups.List(root).Select(n => (JsonNode)n).ToArray())
            },
            // The app password is never sent back: only whether one is saved.
            ["mail"] = new JsonObject { ["from"] = mail.From, ["hasPassword"] = mail.Password.Length > 0, ["inviteDays"] = mail.InviteDays },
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
        return string.Join('\n', lines[Math.Max(1, lines.Length - 200)..]);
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

    private static IResult BackupAction(string root, string name, string backup, string action)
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

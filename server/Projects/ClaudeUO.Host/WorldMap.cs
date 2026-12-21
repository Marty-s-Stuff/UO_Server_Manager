using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace ClaudeUO.Host;

/// <summary>
/// The web world map on the sign-up site at /worldmap. Players sign in with their login
/// server account, or arrive signed in from [Map in game, and are only told where their own character is.
/// The page and its tiles sit in login/worldmap/ (world-map.html, maptiles/); pins are kept there in pins.json,
/// shared by every shard.
/// </summary>
public static class WorldMap
{
    // sign-in token -> account; in memory, so a login server restart just asks players to sign in again.
    // Tokens expire so a lost phone or a banned friend doesn't keep the map forever.
    private static readonly ConcurrentDictionary<string, (string Name, DateTime Expires)> Tokens = new();
    private static readonly TimeSpan TokenLife = TimeSpan.FromDays(30);
    private static readonly Lock PinsLock = new();
    private const int MaxPinsPerAccount = 500;

    private sealed class Pin
    {
        public int Id { get; set; }
        public string Owner { get; set; } = ""; // account name, never sent to the page
        public string By { get; set; } = "";    // character name, shown on public pins
        public int X { get; set; }
        public int Y { get; set; }
        public string Name { get; set; } = "";
        public string Note { get; set; } = "";
        public string Icon { get; set; } = "";
        public bool Public { get; set; }
    }

    public static void Map(WebApplication app, string root, Func<HttpContext, bool> tooMany)
    {
        var folder = Path.Join(LoginServer.Folder(root), "worldmap");
        var page = Path.Join(folder, "world-map.html");
        var tiles = Path.Join(folder, "maptiles");

        // also answers /worldmap/ (routing ignores a trailing slash)
        app.MapGet("/worldmap", (HttpContext context) =>
        {
            // never kept, so a new page shows at once
            context.Response.Headers.CacheControl = "no-store";
            return File.Exists(page) ? Results.File(page, "text/html; charset=utf-8") : Results.NotFound("No map here.");
        });

        app.MapPost("/worldmap/login", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync();
            string? name = null;
            if (form["code"].ToString() is { Length: > 0 } code)
            {
                // a code from [Map, made by whichever shard the player is on
                name = LoginServer.Shards(root)
                    .Select(s => Ask(s, $"mapcode {code}"))
                    .FirstOrDefault(r => r?.StartsWith("ok ") == true)?[3..];
            }
            else if (!tooMany(context))
            {
                // the game login's own check: same accounts, same lockout after wrong passwords
                name = LoginServer.Check(root, form["name"].ToString(), form["password"].ToString()).Account?.Username;
                if (name == null)
                {
                    await Task.Delay(1000); // slows down password guessing
                }
            }

            if (name == null || !Allowed(root, name, out _))
            {
                return Results.Json(new { error = "Wrong account name or password." });
            }

            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            Tokens[token] = (name, DateTime.UtcNow + TokenLife);
            return Results.Json(new { token });
        });

        app.MapGet("/worldmap/pos", (string? t) =>
        {
            if (!TryName(root, t, out var name, out _))
            {
                return Results.Json(new { signin = true });
            }

            var where = Where(root, name);
            return where?["x"] is { } x
                ? Results.Json(new { x = x.GetValue<int>(), y = where["y"]!.GetValue<int>() })
                : Results.Json(new { offline = true });
        });

        // the map pictures, drawn from the game art by a separate map renderer (not included); only for signed-in players
        app.MapGet("/worldmap/tiles/{**path}", (HttpContext context, string path, string? t) =>
        {
            if (!TryName(root, t, out _, out _))
            {
                return Results.StatusCode(403);
            }

            var parts = path.Split('/');
            var file = parts is [var z, var x, var y] && int.TryParse(z, out var zi) && int.TryParse(x, out var xi) &&
                       y.EndsWith(".webp") && int.TryParse(y[..^5], out var yi)
                ? Path.Join(tiles, zi.ToString(), xi.ToString(), $"{yi}.webp")
                : parts is ["map.json"] ? Path.Join(tiles, "map.json") : null;
            if (file == null || !File.Exists(file))
            {
                return Results.NotFound();
            }

            // pictures are kept a day (their links carry the redraw version); map.json, which names that version, never is
            var json = file.EndsWith(".json");
            context.Response.Headers.CacheControl = json ? "no-store" : "private, max-age=86400";
            return Results.File(file, json ? "application/json" : "image/webp");
        });

        app.MapMethods("/worldmap/pins", ["GET", "POST"], async (HttpContext context) =>
        {
            var form = context.Request.HasFormContentType
                ? (await context.Request.ReadFormAsync()).ToDictionary(p => p.Key, p => p.Value.ToString())
                : context.Request.Query.ToDictionary(p => p.Key, p => p.Value.ToString());
            return TryName(root, form.GetValueOrDefault("t"), out var name, out var admin)
                ? Results.Text(Pins(root, folder, name, admin, form), "application/json")
                : Results.Json(new { signin = true });
        });
    }

    // the account still exists and isn't banned; admins may remove any public pin
    private static bool Allowed(string root, string name, out bool admin)
    {
        var account = LoginServer.LoadAccounts(root).FirstOrDefault(a => a.Username.Equals(name, StringComparison.OrdinalIgnoreCase));
        admin = account?.AccessLevel is "Administrator" or "Developer" or "Owner";
        return account is { Banned: false };
    }

    private static bool TryName(string root, string? token, out string name, out bool admin)
    {
        name = "";
        admin = false;
        if (token == null || !Tokens.TryGetValue(token, out var s))
        {
            return false;
        }

        if (s.Expires < DateTime.UtcNow || !Allowed(root, s.Name, out admin))
        {
            Tokens.TryRemove(token, out _);
            return false;
        }

        name = s.Name;
        return true;
    }

    // The account's character on whichever running shard knows it, the one in the game first.
    private static JsonNode? Where(string root, string name)
    {
        JsonNode? known = null;
        foreach (var shard in LoginServer.Shards(root))
        {
            var reply = Ask(shard, $"mappos {name}");
            if (reply?.StartsWith('{') != true || JsonNode.Parse(reply) is not { } node || node["none"] != null)
            {
                continue;
            }

            if (node["x"] != null)
            {
                return node;
            }

            known ??= node;
        }

        return known;
    }

    internal static string? Ask(Shard shard, string command)
    {
        try
        {
            return shard.IsHosted() ? ControlClient.Send(HostSettings.Load(shard).ControlPort, shard.ReadToken(), command, 5) : null;
        }
        catch (HostException)
        {
            return null;
        }
    }

    private static string Pins(string root, string folder, string name, bool admin, Dictionary<string, string> form)
    {
        var file = Path.Join(folder, "pins.json");
        // the character name is asked for outside the lock: it waits on a shard
        var by = form.GetValueOrDefault("action") == "add" ? Where(root, name)?["name"]?.GetValue<string>() ?? "" : "";

        lock (PinsLock)
        {
            var pins = File.Exists(file) ? JsonSerializer.Deserialize<List<Pin>>(File.ReadAllText(file)) ?? [] : [];
            var changed = false;

            switch (form.GetValueOrDefault("action"))
            {
                case "add":
                    {
                        var pinName = form.GetValueOrDefault("name", "").Trim();
                        if (pinName.Length == 0 || !int.TryParse(form.GetValueOrDefault("x"), out var x) ||
                            !int.TryParse(form.GetValueOrDefault("y"), out var y))
                        {
                            return "{\"error\":\"A pin needs a name.\"}";
                        }

                        if (pins.Count(p => p.Owner == name) >= MaxPinsPerAccount)
                        {
                            return "{\"error\":\"You have too many pins. Remove some first.\"}";
                        }

                        pins.Add(new Pin
                        {
                            Id = pins.Count == 0 ? 1 : pins.Max(p => p.Id) + 1,
                            Owner = name,
                            By = by,
                            X = Math.Clamp(x, 0, 7167),
                            Y = Math.Clamp(y, 0, 4095),
                            Name = Cut(pinName, 40),
                            Note = Cut(form.GetValueOrDefault("note", "").Trim(), 300),
                            Icon = Cut(form.GetValueOrDefault("icon", "pin"), 20),
                            Public = form.GetValueOrDefault("public") == "1"
                        });
                        changed = true;
                        break;
                    }
                case "delete":
                    {
                        var pin = int.TryParse(form.GetValueOrDefault("id"), out var id) ? pins.Find(p => p.Id == id) : null;
                        if (pin != null && (pin.Owner == name || admin && pin.Public))
                        {
                            pins.Remove(pin);
                            changed = true;
                        }

                        break;
                    }
            }

            if (changed)
            {
                // written beside the old file then swapped in, so a crash mid-write never loses every pin
                Directory.CreateDirectory(folder);
                File.WriteAllText(file + ".new", JsonSerializer.Serialize(pins));
                File.Move(file + ".new", file, true);
            }

            var visible = pins.Where(p => p.Public || p.Owner == name).Select(p => new
            {
                id = p.Id, x = p.X, y = p.Y, name = p.Name, note = p.Note, icon = p.Icon, @public = p.Public,
                by = p.Public ? p.By : null, mine = p.Owner == name, remove = p.Owner == name || admin && p.Public
            });
            return JsonSerializer.Serialize(new { pins = visible });
        }
    }

    private static string Cut(string s, int max) => s.Length > max ? s[..max] : s;
}

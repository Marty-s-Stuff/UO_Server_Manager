using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace ClaudeUO.Host;

/// <summary>
/// The public My UO page on the sign-up site at /myuo: search a character by name and see its paperdoll.
/// The page is wwwroot/myuo.html; its art sits in login/myuo/art/ (gumps/&lt;id&gt;.png, hues.json, equip.json). The shards answer
/// "paperdoll &lt;name&gt;" over the control channel.
/// </summary>
public static class MyUO
{
    // Every search runs on a shard's game loop, and behind Caddy every visitor looks like 127.0.0.1,
    // so the cap is for the whole site rather than per visitor.
    private const int SearchesPerMinute = 60;
    private static readonly Queue<DateTime> Recent = new();
    private static readonly Lock RecentLock = new();

    public static void Map(WebApplication app, string root)
    {
        var folder = Path.Join(LoginServer.Folder(root), "myuo");
        var page = Path.Join(AppContext.BaseDirectory, "wwwroot", "myuo.html");
        var art = Path.Join(folder, "art");

        app.MapGet("/myuo", (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return File.Exists(page) ? Results.File(page, "text/html; charset=utf-8") : Results.NotFound("No My UO here.");
        });

        app.MapGet("/myuo/find", (string? name) =>
        {
            name = (name ?? "").Trim();
            // names go down a line-based control channel: no control characters, nothing long
            if (name.Length is < 2 or > 30 || name.Any(char.IsControl))
            {
                return Results.Json(new { error = "Type at least two letters of a name." });
            }

            if (!Allow())
            {
                return Results.Json(new { error = "Lots of searches right now. Try again in a minute." }, statusCode: 429);
            }

            var found = new JsonArray();
            foreach (var shard in LoginServer.Shards(root))
            {
                if (WorldMap.Ask(shard, $"paperdoll {name}") is { } reply && reply.StartsWith('[') && JsonNode.Parse(reply) is JsonArray list)
                {
                    foreach (var character in list)
                    {
                        found.Add(character!.DeepClone());
                    }
                }
            }

            return Results.Text(found.ToJsonString(), "application/json");
        });

        // the paperdoll pictures and hue table, exported once from the client files; they never change between releases
        app.MapGet("/myuo/art/{**path}", (HttpContext context, string path) =>
        {
            var file = path is "hues.json" or "equip.json" ? Path.Join(art, path)
                : path.StartsWith("gumps/") && path.EndsWith(".png") && int.TryParse(path[6..^4], out var id) ? Path.Join(art, "gumps", $"{id}.png")
                : null;
            if (file == null || !File.Exists(file))
            {
                return Results.NotFound();
            }

            context.Response.Headers.CacheControl = "public, max-age=86400";
            return Results.File(file, file.EndsWith(".json") ? "application/json" : "image/png");
        });
    }

    private static bool Allow()
    {
        lock (RecentLock)
        {
            var now = DateTime.UtcNow;
            while (Recent.Count > 0 && now - Recent.Peek() > TimeSpan.FromMinutes(1))
            {
                Recent.Dequeue();
            }

            if (Recent.Count >= SearchesPerMinute)
            {
                return false;
            }

            Recent.Enqueue(now);
            return true;
        }
    }
}

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Server.Accounting;
using Server.Logging;

namespace Server.ClaudeUO;

/// <summary>
/// Records play sessions for the panel's analytics: one JSON line per session in
/// Analytics/sessions-yyyy-MM.jsonl. A session is the time a player's client is attached to a character
/// (EventSink.Connected to EventSink.Disconnected), so time spent lingering in the world after a drop doesn't count.
/// The data stays on this PC; the host deletes files older than the operator's retention setting.
/// </summary>
public static class PlaySessions
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(PlaySessions));

    // Read and written on the game loop only.
    private static readonly Dictionary<Mobile, DateTime> _open = new();

    // File I/O stays off the loop: the loop only queues finished lines for the writer thread.
    private static BlockingCollection<(DateTime When, string Line)> _queue;
    private static Thread _writer;
    private static string _folder;

    internal sealed record Session(
        [property: JsonPropertyName("account")] string Account,
        [property: JsonPropertyName("accountCreatedUtc")] DateTime? AccountCreatedUtc,
        [property: JsonPropertyName("character")] string Character,
        [property: JsonPropertyName("serial")] string Serial,
        [property: JsonPropertyName("staff")] bool Staff,
        [property: JsonPropertyName("startUtc")] DateTime StartUtc,
        [property: JsonPropertyName("endUtc")] DateTime EndUtc,
        [property: JsonPropertyName("seconds")] long Seconds,
        [property: JsonPropertyName("endedBy")] string EndedBy
    );

    public static void Configure()
    {
        if (!ServerConfiguration.GetOrUpdateSetting("claudeuo.analytics.enabled", true))
        {
            return;
        }

        _folder = PathUtility.GetFullPath(ServerConfiguration.GetOrUpdateSetting("claudeuo.analytics.path", "Analytics"));
        Directory.CreateDirectory(_folder);

        _queue = new BlockingCollection<(DateTime, string)>();
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "ClaudeUO Analytics Writer" };
        _writer.Start();

        EventSink.Connected += OnConnected;
        EventSink.Disconnected += OnDisconnected;
        EventSink.Shutdown += OnShutdown;
    }

    private static void OnConnected(Mobile m)
    {
        if (m.Player)
        {
            _open[m] = Core.Now;
        }
    }

    private static void OnDisconnected(Mobile m)
    {
        if (_open.Remove(m, out var start))
        {
            Record(m, start, "disconnect");
        }
    }

    // Close every open session so a clean stop or restart doesn't lose them. A crash still loses the open ones.
    private static void OnShutdown()
    {
        foreach (var (m, start) in _open)
        {
            Record(m, start, "shutdown");
        }

        _open.Clear();
        _queue.CompleteAdding();
        _writer.Join(TimeSpan.FromSeconds(5));
    }

    private static void Record(Mobile m, DateTime start, string endedBy)
    {
        var end = Core.Now;
        var session = new Session(
            m.Account?.Username ?? "",
            (m.Account as Account)?.Created,
            m.RawName ?? "",
            m.Serial.ToString(),
            m.AccessLevel > AccessLevel.Player,
            start,
            end,
            (long)(end - start).TotalSeconds,
            endedBy
        );

        _queue.Add((end, JsonSerializer.Serialize(session)));
    }

    private static void WriteLoop()
    {
        foreach (var (when, line) in _queue.GetConsumingEnumerable())
        {
            try
            {
                File.AppendAllText(Path.Join(_folder, $"sessions-{when:yyyy-MM}.jsonl"), line + "\n");
            }
            catch (IOException e)
            {
                logger.Warning(e, "Could not write a play session to {Folder}", _folder);
            }
        }
    }
}

using System;

namespace Server.ClaudeUO;

/// <summary>
/// Message of the day: shown to each player when they enter the world. The host writes "claudeuo.motd" at launch
/// (shard Settings → Messages) and sends "motd &lt;text&gt;" over the control channel when it's changed while running.
/// </summary>
public static class Motd
{
    // Swapped whole by the control channel's thread, read on the game loop.
    private static volatile string _text = "";

    public static void Configure()
    {
        _text = ServerConfiguration.GetSetting("claudeuo.motd", "");
        EventSink.Connected += OnConnected;
    }

    public static string Set(string text)
    {
        _text = text.Trim();
        return "ok motd";
    }

    // A message sent while the client is still logging in can be lost, so it waits until the player is in the world.
    private static void OnConnected(Mobile m)
    {
        if (m.Player && _text.Length > 0)
        {
            Timer.StartTimer(TimeSpan.FromSeconds(3), () =>
            {
                if (m.NetState != null && _text.Length > 0)
                {
                    m.SendMessage(0x35, _text);
                }
            });
        }
    }
}

using System;
using System.Buffers;
using System.Text;
using Server.Logging;
using Server.Network;

namespace Server.ClaudeUO;

/// <summary>
/// Optional: only clients whose version text ends with the tag in "claudeuo.clientTag" may play (a custom client
/// build adds it). Off when the setting is empty, the default, so any standard client works. The tag is stripped
/// before ModernUO reads the version, so the rest of the server sees a normal client version.
/// A tag is a gate against the wrong build, not security: anyone who knows it can type it into a client's settings.
/// </summary>
public static class ClientLock
{
    private static readonly ILogger logger = LogFactory.GetLogger(typeof(ClientLock));
    private static string _tag;

    // Initialize, so it replaces UOContent's 0xBD handler (registered in Configure).
    public static unsafe void Initialize()
    {
        _tag = ServerConfiguration.GetSetting("claudeuo.clientTag", "");
        if (_tag.Length > 0)
        {
            IncomingPackets.Register(0xBD, &CheckVersion);
            logger.Information("Client lock on: only clients tagged \"{Tag}\" may play", _tag);
        }
    }

    private static void CheckVersion(NetState state, SpanReader reader)
    {
        var text = reader.ReadAscii();
        if (!text.EndsWith(_tag, StringComparison.Ordinal))
        {
            state.Disconnect("Not this shard's client.");
            return;
        }

        // Hand ModernUO the version without the tag, as a fresh null-terminated reader
        var bytes = Encoding.ASCII.GetBytes(text[..^_tag.Length] + '\0');
        IncomingAccountPackets.ClientVersion(state, new SpanReader(bytes));
    }
}

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ClaudeUO.Host;

/// <summary>Sends one command over a shard's loopback control channel (see ClaudeUO's ControlChannel.cs).</summary>
public static class ControlClient
{
    /// <summary>Returns the server's reply line, or null when the shard isn't reachable.</summary>
    public static string? Send(int port, string token, string command, int timeoutSeconds = 10)
    {
        // One command per line: a line break in text from the panel (a name, a message) would slip in a second command.
        if (command.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            return "error line breaks aren't allowed here";
        }

        try
        {
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            client.ReceiveTimeout = timeoutSeconds * 1000;
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

            writer.WriteLine(token);
            var hello = reader.ReadLine();
            if (hello != "ok")
            {
                return hello ?? "error no reply";
            }

            writer.WriteLine(command);
            return reader.ReadLine();
        }
        catch (Exception e) when (e is SocketException or IOException)
        {
            return null;
        }
    }
}

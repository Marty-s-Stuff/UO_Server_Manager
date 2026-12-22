using System;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ClaudeUO.Host;

/// <summary>One shard's health and status: the host's view merged with the server's own report. Used by the CLI and the panel.</summary>
public static class ShardReport
{
    public static JsonObject Build(Shard shard)
    {
        var hosted = shard.IsHosted();
        var state = HostState.Read(shard);
        var serverJson = hosted ? ControlClient.Send(HostSettings.Load(shard).ControlPort, shard.ReadToken(), "status") : null;
        var server = serverJson != null && serverJson.StartsWith('{') ? JsonNode.Parse(serverJson) : null;

        long? memoryMB = null;
        double? cpuPercent = null;
        if (hosted && state?.ServerPid is { } pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                // Private memory: what the shard itself uses. The working set also counts the .NET runtime and map
                // files shared with other processes, so it overstates (and adds up wrong across shards).
                memoryMB = process.PrivateMemorySize64 / (1024 * 1024);
                cpuPercent = Health.ProcessCpu(process);
            }
            catch (ArgumentException)
            {
                // The server exited between reading the state and asking for it.
            }
        }

        return new JsonObject
        {
            ["shard"] = shard.Name,
            ["displayName"] = HostSettings.Load(shard).DisplayName,
            ["gamePort"] = shard.GamePort(),
            ["state"] = StateOf(hosted, state),
            ["memoryMB"] = memoryMB,
            ["cpuPercent"] = cpuPercent,
            ["host"] = state == null ? null : JsonSerializer.SerializeToNode(state),
            ["server"] = server
        };
    }

    // Without a host the shard is stopped, unless its host ended on a failure worth showing (gave up, refused, crashed).
    private static string StateOf(bool hosted, HostState? state) =>
        hosted ? state?.State ?? "starting"
        : state?.State is { } last && (last.StartsWith("gave up") || last.StartsWith("refused") || last.StartsWith("crashed")) ? last
        : "stopped";
}

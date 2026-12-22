using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace ClaudeUO.Host;

/// <summary>
/// The machine's health for the panel: free disk on UO Shard Manager's drive, memory in use, and CPU use, on Windows
/// and Linux (the VPS). CPU is measured between two readings, and the panel reads every few seconds, so the very
/// first reading has none yet.
/// </summary>
public static class Health
{
    private static readonly object Sampling = new();
    private static (long Idle, long Total)? _lastCpu;
    private static readonly ConcurrentDictionary<int, (DateTime At, TimeSpan Cpu)> _lastProcess = new();

    public static JsonObject Machine(string root)
    {
        var drive = new DriveInfo(Path.GetFullPath(root));
        var (totalMB, freeMB) = Memory();
        return new JsonObject
        {
            ["diskFreeGB"] = drive.AvailableFreeSpace / (1024L * 1024 * 1024),
            ["diskTotalGB"] = drive.TotalSize / (1024L * 1024 * 1024),
            ["memoryTotalMB"] = totalMB,
            ["memoryFreeMB"] = freeMB,
            ["cpuPercent"] = MachineCpu(),
            ["cores"] = Environment.ProcessorCount
        };
    }

    /// <summary>A process's share of the whole machine's CPU since the last reading of it (100 = every core busy).</summary>
    public static double? ProcessCpu(Process process)
    {
        var now = DateTime.UtcNow;
        var cpu = process.TotalProcessorTime;
        var last = _lastProcess.TryGetValue(process.Id, out var l) ? l : ((DateTime, TimeSpan)?)null;
        _lastProcess[process.Id] = (now, cpu);
        return last is var (at, before) && now - at > TimeSpan.FromMilliseconds(200)
            ? Math.Round((cpu - before).TotalMilliseconds / (now - at).TotalMilliseconds / Environment.ProcessorCount * 100, 1)
            : null;
    }

    private static double? MachineCpu()
    {
        lock (Sampling)
        {
            var now = CpuTimes();
            var last = _lastCpu;
            _lastCpu = now;
            if (now is not var (idle, total) || last is not var (lastIdle, lastTotal) || total <= lastTotal)
            {
                return null;
            }

            return Math.Round(100.0 * (1 - (double)(idle - lastIdle) / (total - lastTotal)), 1);
        }
    }

    // Idle and total CPU time so far, in the OS's own units.
    private static (long Idle, long Total)? CpuTimes()
    {
        if (OperatingSystem.IsWindows())
        {
            // Kernel time includes idle time.
            return GetSystemTimes(out var idle, out var kernel, out var user) ? (idle, kernel + user) : null;
        }

        if (File.Exists("/proc/stat"))
        {
            // "cpu  user nice system idle iowait irq softirq steal ..."; waiting on the disk counts as idle.
            var fields = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(long.Parse).ToArray();
            return (fields[3] + fields[4], fields.Take(8).Sum());
        }

        return null;
    }

    private static (long? TotalMB, long? FreeMB) Memory()
    {
        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            return GlobalMemoryStatusEx(ref status) ? ((long)(status.TotalPhys / (1024 * 1024)), (long)(status.AvailPhys / (1024 * 1024))) : (null, null);
        }

        if (File.Exists("/proc/meminfo"))
        {
            // "MemTotal:  2014548 kB"; MemAvailable is what programs can still get (free plus reclaimable cache).
            var info = File.ReadLines("/proc/meminfo").Select(l => l.Split(':')).Where(p => p.Length == 2)
                .ToDictionary(p => p[0], p => long.Parse(p[1].Trim().Split(' ')[0]) / 1024);
            return (info.GetValueOrDefault("MemTotal"), info.GetValueOrDefault("MemAvailable"));
        }

        return (null, null);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}

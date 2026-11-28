using System.ComponentModel;
using System.Globalization;
using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>What the list of containers shows about each one: its distribution and what it uses.</summary>
public sealed partial class LxcService
{
    /// <summary>
    /// Read in the container's own files, so that it follows an upgrade made inside it. Null when it cannot be told: no
    /// os-release file, or files that are not a plain folder.
    /// </summary>
    string? Distribution(string rootfs)
    {
        if (rootfs.Length == 0) return null;
        // /etc/os-release is usually a link to the second one.
        return LxcParser.Distribution(OsRelease(rootfs, "etc/os-release") ?? OsRelease(rootfs, "usr/lib/os-release"));
    }

    string? OsRelease(string rootfs, string path)
    {
        // The fake mode also runs on Windows, on files it wrote itself.
        if (Fake && !OperatingSystem.IsLinux())
            return File.Exists(rootfs + "/" + path) ? File.ReadAllText(rootfs + "/" + path) : null;
        return ContainerFile.Read(rootfs, path);
    }

    /// <summary>What the running containers use, as LXC reads it in their control group.</summary>
    public async Task<IReadOnlyList<LxcStats>> StatsAsync(CancellationToken ct = default)
    {
        var list = new List<LxcStats>();
        foreach (var name in await NamesAsync(ct))
        {
            if (await StateAsync(name, ct) != "running") continue;
            var cpu = LxcParser.Stat(await CgroupAsync(name, "cpu.stat", ct), "usage_usec");
            var sampled = Environment.TickCount64;
            if (cpu is null || !long.TryParse((await CgroupAsync(name, "memory.current", ct))?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var memory))
                continue; // the container stopped meanwhile
            // As "docker stats" does: the file cache the kernel can take back at any time is not counted.
            var cache = LxcParser.Stat(await CgroupAsync(name, "memory.stat", ct), "inactive_file") ?? 0;
            list.Add(new LxcStats(name, cpu.Value, sampled, Math.Max(0, memory - cache)));
        }
        return list;
    }

    async Task<string?> CgroupAsync(string name, string file, CancellationToken ct)
    {
        try
        {
            var r = await run.RunAsync("lxc-cgroup", ["-n", name, file], ct: ct);
            return r.ExitCode == 0 ? r.StdOut : null;
        }
        catch (Win32Exception) { return null; }
    }
}

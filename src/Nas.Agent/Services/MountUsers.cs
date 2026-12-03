namespace Nas.Agent.Services;

/// <summary>
/// Finds what keeps a mounted disk busy, from the files, working folders and executables the running processes hold open
/// (read from /proc, so no extra program is needed). A QEMU process is named after its virtual machine and lxc-start after
/// its container; any other process by its program name.
/// </summary>
public static class MountUsers
{
    public static IReadOnlyList<string> Find(string mountPoint, string procRoot = "/proc", int self = 0)
    {
        var prefix = mountPoint.TrimEnd('/') + "/";
        var names = new List<string>();
        IEnumerable<string> processes;
        try { processes = Directory.EnumerateDirectories(procRoot).ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return names; }
        foreach (var dir in processes)
        {
            var pid = Path.GetFileName(dir);
            if (!pid.All(char.IsAsciiDigit) || pid == self.ToString()) continue;
            if (!Holds(dir, prefix, mountPoint)) continue;
            var name = NameOf(dir);
            if (!names.Contains(name)) names.Add(name);
        }
        return names;
    }

    static bool Holds(string dir, string prefix, string mountPoint)
    {
        var links = new List<string> { Path.Combine(dir, "cwd"), Path.Combine(dir, "exe") };
        try { links.AddRange(Directory.EnumerateFileSystemEntries(Path.Combine(dir, "fd"))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        foreach (var link in links)
        {
            try
            {
                var target = new FileInfo(link).LinkTarget;
                if (target is not null && (target.StartsWith(prefix, StringComparison.Ordinal) || target == mountPoint)) return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return false;
    }

    static string NameOf(string dir)
    {
        string comm = "?";
        string[] args = [];
        try { comm = File.ReadAllText(Path.Combine(dir, "comm")).Trim(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        try { args = File.ReadAllText(Path.Combine(dir, "cmdline")).Split('\0', StringSplitOptions.RemoveEmptyEntries); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (args.Length > 0 && Path.GetFileName(args[0]).StartsWith("qemu-system", StringComparison.Ordinal))
        {
            var i = Array.IndexOf(args, "-name");
            if (i >= 0 && i + 1 < args.Length)
            {
                var spec = args[i + 1].Split(',')[0];
                return "VM " + (spec.StartsWith("guest=", StringComparison.Ordinal) ? spec[6..] : spec);
            }
        }
        if (comm == "lxc-start")
        {
            var i = Array.IndexOf(args, "-n");
            if (i >= 0 && i + 1 < args.Length) return "LXC " + args[i + 1];
        }
        return comm;
    }
}

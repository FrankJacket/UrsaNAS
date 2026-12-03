namespace Nas.Agent.Services;

/// <summary>
/// Lets another account (qemu, for virtual machines) walk down to a file on a mounted drive. A drive's root is closed to the
/// public (2770), and so was /storage when it was created: only the right to pass through (o+x) is added to the folders above
/// the file, so their content stays as private as before.
/// </summary>
public static class DrivePassage
{
    public static readonly string[] Roots = ["/storage", "/mnt", "/media", "/run/media"];

    public static void Open(string file, IEnumerable<string> roots)
    {
        var path = file.Replace((char)92, '/');
        var root = roots.FirstOrDefault(r => path.StartsWith(r + "/", StringComparison.Ordinal));
        if (root is null || path.Split('/').Any(p => p is ".." or ".")) return;
        for (var dir = Path.GetDirectoryName(path)?.Replace((char)92, '/'); dir is not null && dir.Length >= root.Length; dir = Path.GetDirectoryName(dir)?.Replace((char)92, '/'))
        {
            try
            {
                var mode = File.GetUnixFileMode(dir);
                if ((mode & UnixFileMode.OtherExecute) == 0) File.SetUnixFileMode(dir, mode | UnixFileMode.OtherExecute);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
        }
    }
}

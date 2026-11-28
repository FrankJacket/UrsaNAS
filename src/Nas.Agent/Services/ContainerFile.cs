using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Nas.Agent.Services;

/// <summary>
/// Reads a file among the files of a container. Whoever is root in the container decides what is there, and the agent runs as
/// root on the NAS: a link must never lead outside. The kernel resolves the path as if the container's folder were the root of
/// the file system (openat2 with RESOLVE_IN_ROOT, Linux 5.6), so that nothing can be swapped between a check and the reading.
/// </summary>
public static class ContainerFile
{
    const long SysOpenAt2 = 437; // the same number on x86-64 and ARM64
    const int O_NOCTTY = 0x100, O_NONBLOCK = 0x800, O_CLOEXEC = 0x80000, O_PATH = 0x200000;
    const ulong RESOLVE_NO_MAGICLINKS = 0x02, RESOLVE_IN_ROOT = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    struct OpenHow { public ulong Flags, Mode, Resolve; }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)] static extern int Open(string path, int flags);
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)] static extern long OpenAt2(long number, int dirfd, string path, ref OpenHow how, nuint size);

    /// <summary>The beginning of the file, at most <paramref name="max"/> bytes; null when there is no such ordinary file.</summary>
    public static string? Read(string root, string path, int max = 16 * 1024)
    {
        if (!OperatingSystem.IsLinux() || !root.StartsWith('/')) return null;
        using var folder = new SafeFileHandle(Open(root, O_PATH | O_CLOEXEC), ownsHandle: true);
        if (folder.IsInvalid) return null;
        // O_NONBLOCK: a pipe put in place of the file must not make the agent wait.
        var how = new OpenHow { Flags = O_NOCTTY | O_NONBLOCK | O_CLOEXEC, Resolve = RESOLVE_IN_ROOT | RESOLVE_NO_MAGICLINKS };
        var fd = OpenAt2(SysOpenAt2, (int)folder.DangerousGetHandle(), path, ref how, (nuint)Marshal.SizeOf<OpenHow>());
        if (fd < 0) return null;
        try
        {
            using var handle = new SafeFileHandle((nint)fd, ownsHandle: true);
            using var stream = new FileStream(handle, FileAccess.Read);
            if (!stream.CanSeek) return null;
            var buffer = new byte[max];
            var length = stream.ReadAtLeast(buffer, max, throwOnEndOfStream: false);
            return Encoding.UTF8.GetString(buffer, 0, length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { return null; }
    }
}

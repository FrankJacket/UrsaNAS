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
    const ulong RESOLVE_NO_MAGICLINKS = 0x02, RESOLVE_NO_SYMLINKS = 0x04, RESOLVE_IN_ROOT = 0x10;
    const int AT_FDCWD = -100, AT_EMPTY_PATH = 0x1000;
    const uint STATX_INO = 0x100;

    [StructLayout(LayoutKind.Sequential)]
    struct OpenHow { public ulong Flags, Mode, Resolve; }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)] static extern int Open(string path, int flags);
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)] static extern long OpenAt2(long number, int dirfd, string path, ref OpenHow how, nuint size);
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)] static extern int Statx(int dirfd, string path, int flags, uint mask, byte[] buffer);

    /// <summary>
    /// Whether <paramref name="target"/>, in the file system of a container, is the folder <paramref name="folder"/> of the NAS:
    /// the same file on the same disk. The folder is reached without following any link.
    /// </summary>
    /// <param name="containerRoot">The root of the container as the NAS sees it, /proc/&lt;process&gt;/root.</param>
    public static bool SameFolder(string folder, string containerRoot, string target)
    {
        if (!OperatingSystem.IsLinux() || !folder.StartsWith('/')) return false;
        var expected = Identity(AT_FDCWD, folder, RESOLVE_NO_SYMLINKS | RESOLVE_NO_MAGICLINKS);
        if (expected is null) return false;
        // A magic link itself: open() follows it to the root of the container.
        using var root = new SafeFileHandle(Open(containerRoot, O_PATH | O_CLOEXEC), ownsHandle: true);
        return !root.IsInvalid && expected == Identity((int)root.DangerousGetHandle(), target, RESOLVE_IN_ROOT | RESOLVE_NO_MAGICLINKS);
    }

    /// <summary>The disk and the number of a file on it.</summary>
    static (uint Major, uint Minor, ulong Inode)? Identity(int dirfd, string path, ulong resolve)
    {
        var how = new OpenHow { Flags = O_PATH | O_CLOEXEC, Resolve = resolve };
        var fd = OpenAt2(SysOpenAt2, dirfd, path, ref how, (nuint)Marshal.SizeOf<OpenHow>());
        if (fd < 0) return null;
        using var handle = new SafeFileHandle((nint)fd, ownsHandle: true);
        var buffer = new byte[256]; // struct statx, the same on every architecture
        if (Statx((int)fd, "", AT_EMPTY_PATH, STATX_INO, buffer) != 0) return null;
        return (BitConverter.ToUInt32(buffer, 136), BitConverter.ToUInt32(buffer, 140), BitConverter.ToUInt64(buffer, 32));
    }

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

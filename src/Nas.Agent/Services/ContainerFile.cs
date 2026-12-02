using System.ComponentModel;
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

    /// <summary>Written next to a file the first time it is replaced, and put back later.</summary>
    public const string OriginalSuffix = ".ursanas-orig";

    const int O_WRONLY = 0x1, O_CREAT = 0x40, O_EXCL = 0x80;
    const int AT_SYMLINK_NOFOLLOW = 0x100;
    const uint STATX_UID_GID = 0x18;

    [DllImport("libc", EntryPoint = "fchown", SetLastError = true)] static extern int Fchown(int fd, uint uid, uint gid);
    [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)] static extern int Fchmod(int fd, uint mode);
    [DllImport("libc", EntryPoint = "renameat", SetLastError = true)] static extern int RenameAt(int oldDir, string oldPath, int newDir, string newPath);
    [DllImport("libc", EntryPoint = "linkat", SetLastError = true)] static extern int LinkAt(int oldDir, string oldPath, int newDir, string newPath, int flags);
    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)] static extern int UnlinkAt(int dir, string path, int flags);

    static IOException Failure(string what) => new(what + ": " + new Win32Exception(Marshal.GetLastPInvokeError()).Message);

    static (string Folder, string Name) SplitPath(string path)
    {
        var slash = path.LastIndexOf('/');
        var name = path[(slash + 1)..];
        if (slash <= 0 || name.Length == 0 || name is "." or "..") throw new ArgumentException("A file in a folder is expected.", nameof(path));
        return (path[..slash], name);
    }

    /// <summary>The folder inside the container, as an open directory the next calls are relative to. Links lead nowhere but inside.</summary>
    static SafeFileHandle OpenFolder(string root, string folder)
    {
        using var top = new SafeFileHandle(Open(root, O_PATH | O_CLOEXEC), ownsHandle: true);
        if (top.IsInvalid) throw Failure("The files of the container cannot be reached");
        var how = new OpenHow { Flags = O_PATH | O_CLOEXEC, Resolve = RESOLVE_IN_ROOT | RESOLVE_NO_MAGICLINKS };
        var fd = OpenAt2(SysOpenAt2, (int)top.DangerousGetHandle(), folder, ref how, (nuint)Marshal.SizeOf<OpenHow>());
        if (fd < 0) throw Failure("The folder " + folder + " cannot be reached in the container");
        return new SafeFileHandle((nint)fd, ownsHandle: true);
    }

    /// <summary>The owner of an existing file, not following a link; null when there is none.</summary>
    static (uint Uid, uint Gid)? OwnerOf(int dir, string name)
    {
        var buffer = new byte[256];
        if (Statx(dir, name, name.Length == 0 ? AT_EMPTY_PATH : AT_SYMLINK_NOFOLLOW, STATX_UID_GID, buffer) != 0) return null;
        return (BitConverter.ToUInt32(buffer, 20), BitConverter.ToUInt32(buffer, 24));
    }

    /// <summary>
    /// Replaces a file of the container at once: the new content is written beside it and renamed over it, so that the
    /// container never sees half a file. The new file belongs to the owner of the old one (or of its folder). With
    /// <paramref name="keepOriginal"/>, the old file is first kept as <c>name.ursanas-orig</c>, unless one is already there.
    /// </summary>
    public static void Replace(string root, string path, byte[] content, int mode, bool keepOriginal)
    {
        var (folder, name) = SplitPath(path);
        if (!OperatingSystem.IsLinux())
        {
            // The fake mode of a Windows machine, on files it wrote itself.
            var file = root + "/" + path;
            if (keepOriginal && File.Exists(file) && !File.Exists(file + OriginalSuffix)) File.Copy(file, file + OriginalSuffix);
            File.WriteAllBytes(file, content);
            return;
        }
        using var dir = OpenFolder(root, folder);
        var dirfd = (int)dir.DangerousGetHandle();
        var (uid, gid) = OwnerOf(dirfd, name) ?? OwnerOf(dirfd, "") ?? throw Failure("The owner of the folder is unknown");
        var temp = "." + name + ".ursanas-" + Guid.NewGuid().ToString("N")[..8];
        // O_CREAT | O_EXCL never follows a link, and nothing in the path may be one.
        var how = new OpenHow { Flags = O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, Mode = 0x180, Resolve = RESOLVE_NO_SYMLINKS | RESOLVE_NO_MAGICLINKS };
        var fd = OpenAt2(SysOpenAt2, dirfd, temp, ref how, (nuint)Marshal.SizeOf<OpenHow>());
        if (fd < 0) throw Failure("The file " + name + " cannot be written");
        using var handle = new SafeFileHandle((nint)fd, ownsHandle: true);
        var renamed = false;
        try
        {
            RandomAccess.Write(handle, content, 0);
            RandomAccess.FlushToDisk(handle);
            if (Fchown((int)fd, uid, gid) != 0) throw Failure("The owner of " + name + " cannot be set");
            if (Fchmod((int)fd, (uint)mode) != 0) throw Failure("The permissions of " + name + " cannot be set");
            if (keepOriginal && OwnerOf(dirfd, name) is not null && OwnerOf(dirfd, name + OriginalSuffix) is null
                && LinkAt(dirfd, name, dirfd, name + OriginalSuffix, 0) != 0)
                throw Failure("The original " + name + " cannot be kept");
            if (RenameAt(dirfd, temp, dirfd, name) != 0) throw Failure("The file " + name + " cannot be replaced");
            renamed = true;
        }
        finally { if (!renamed) UnlinkAt(dirfd, temp, 0); }
    }

    /// <summary>Puts back the file kept by <see cref="Replace"/>; false when none was kept.</summary>
    public static bool RestoreOriginal(string root, string path)
    {
        var (folder, name) = SplitPath(path);
        if (!OperatingSystem.IsLinux())
        {
            var file = root + "/" + path;
            if (!File.Exists(file + OriginalSuffix)) return false;
            File.Move(file + OriginalSuffix, file, true);
            return true;
        }
        using var dir = OpenFolder(root, folder);
        var dirfd = (int)dir.DangerousGetHandle();
        if (OwnerOf(dirfd, name + OriginalSuffix) is null) return false;
        if (RenameAt(dirfd, name + OriginalSuffix, dirfd, name) != 0) throw Failure("The original " + name + " cannot be put back");
        return true;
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

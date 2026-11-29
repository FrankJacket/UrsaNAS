using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>
/// The archive of a container: a tar file compressed with zstd, holding the sheet of its settings first, then its
/// <c>rootfs</c> folder.
/// </summary>
public interface ILxcArchiver
{
    /// <param name="sheetDir">Folder holding <see cref="LxcArchiver.SheetFile"/> only.</param>
    /// <param name="containerDir">Folder holding <c>rootfs</c>.</param>
    /// <param name="filesRead">Called with the number of bytes of the container read so far (before compression).</param>
    Task PackAsync(string sheetDir, string containerDir, Stream archive, Action<long> filesRead, CancellationToken ct);

    /// <summary>The sheet at the start of the archive; null when the file does not start with one.</summary>
    Task<byte[]?> ReadSheetAsync(Stream archive, CancellationToken ct);

    /// <summary>Extracts <c>rootfs</c>, and nothing else, in a folder that only root can enter.</summary>
    /// <param name="archiveRead">Called with the number of bytes of the archive read so far.</param>
    Task UnpackAsync(Stream archive, string destDir, Action<long> archiveRead, CancellationToken ct);
}

/// <summary>
/// With GNU tar and zstd. The two programs are connected here, without a shell: the exit code of each one is checked, and the
/// archive file is opened by the agent, so tar and zstd never follow a path in a folder other accounts can write to.
/// </summary>
public sealed class LxcArchiver : ILxcArchiver
{
    public const string SheetFile = "ursanas.json";
    public const int MaxSheetBytes = 64 * 1024;

    // Without the include pattern, tar leaves out ACLs and file capabilities. No --one-file-system: it would silently skip the
    // content of Btrfs subvolumes made inside a container (mounts are refused before the export).
    public static IReadOnlyList<string> PackArgs(string sheetDir, string containerDir) =>
    [
        "--create", "--format=posix", "--numeric-owner", "--xattrs", "--xattrs-include=*", "--acls", "--sparse",
        "--file=-", "-C", sheetDir, SheetFile, "-C", containerDir, "rootfs",
    ];

    // Never -P: tar then keeps every name and link inside the destination. Only "rootfs" is taken.
    public static IReadOnlyList<string> UnpackArgs(string destDir) =>
    [
        "--extract", "--numeric-owner", "--same-owner", "--same-permissions", "--xattrs", "--xattrs-include=*", "--acls",
        "--file=-", "-C", destDir, "rootfs",
    ];

    public async Task PackAsync(string sheetDir, string containerDir, Stream archive, Action<long> filesRead, CancellationToken ct)
    {
        using var tar = Start("tar", PackArgs(sheetDir, containerDir));
        using var zstd = Start("zstd", ["-q", "-3", "-T0", "-c"]);
        await using var kill = ct.Register(() => { tar.Kill(); zstd.Kill(); });
        var compressed = zstd.Output.CopyToAsync(archive, ct);
        // When the file cannot be written (disk full), zstd would wait forever, and so would the rest.
        _ = compressed.ContinueWith(_ => { tar.Kill(); zstd.Kill(); }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
        var piped = PipeAsync(tar.Output, zstd.Input, filesRead, drain: false, ct);
        try { await Task.WhenAll(piped, compressed); }
        catch
        {
            ct.ThrowIfCancellationRequested();
            if (compressed.Exception?.InnerException is IOException io) throw new OperationException(Msg.F("{0} failed: {1}", "Writing the archive", io.Message));
            tar.Kill();
            await zstd.WaitAsync(ct);
            await zstd.ThrowIfFailedAsync(); // why zstd stopped
            throw;
        }
        await tar.WaitAsync(ct);
        await zstd.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        // A file that changed or vanished while it was read also makes tar fail: the archive would not be faithful.
        await tar.ThrowIfFailedAsync();
        await zstd.ThrowIfFailedAsync();
    }

    public async Task<byte[]?> ReadSheetAsync(Stream archive, CancellationToken ct)
    {
        using var zstd = Start("zstd", ["-q", "-d", "-c"]);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var feed = PipeAsync(archive, zstd.Input, null, drain: false, stop.Token);
        try
        {
            await using var reader = new TarReader(zstd.Output, leaveOpen: true);
            var entry = await reader.GetNextEntryAsync(cancellationToken: ct);
            if (entry is not { Name: SheetFile, DataStream: { } data, Length: <= MaxSheetBytes }) return null;
            var sheet = new MemoryStream();
            await data.CopyToAsync(sheet, ct);
            return sheet.ToArray();
        }
        catch (Exception e) when (e is InvalidDataException or FormatException or EndOfStreamException or ArgumentException) { return null; }
        finally
        {
            // Only the start of the archive was needed.
            zstd.Kill();
            stop.Cancel();
            try { await feed; } catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    public async Task UnpackAsync(Stream archive, string destDir, Action<long> archiveRead, CancellationToken ct)
    {
        using var zstd = Start("zstd", ["-q", "-d", "-c"]);
        using var tar = Start("tar", UnpackArgs(destDir));
        await using var kill = ct.Register(() => { tar.Kill(); zstd.Kill(); });
        var tarOutput = tar.Output.CopyToAsync(Stream.Null, ct);
        var feed = PipeAsync(archive, zstd.Input, archiveRead, drain: false, ct);
        // tar may stop reading at the end of the archive: the rest is still read, so that zstd ends normally.
        var piped = PipeAsync(zstd.Output, tar.Input, null, drain: true, ct);
        try { await piped; }
        catch
        {
            tar.Kill();
            zstd.Kill();
            ct.ThrowIfCancellationRequested();
            throw;
        }
        await zstd.WaitAsync(ct);
        await tar.WaitAsync(ct);
        // zstd stops reading when the archive is damaged: that failure is the one to report, below.
        try { await feed; } catch (IOException) when (zstd.ExitCode != 0) { }
        await tarOutput;
        ct.ThrowIfCancellationRequested();
        await zstd.ThrowIfFailedAsync();
        await tar.ThrowIfFailedAsync();
    }

    /// <summary>Copies a stream into a program's input, then closes it.</summary>
    static async Task PipeAsync(Stream from, Stream to, Action<long>? progress, bool drain, CancellationToken ct)
    {
        var buffer = new byte[1 << 20];
        long total = 0;
        var open = true;
        try
        {
            int read;
            while ((read = await from.ReadAsync(buffer, ct)) > 0)
            {
                if (open)
                    try { await to.WriteAsync(buffer.AsMemory(0, read), ct); }
                    catch (IOException) when (drain) { open = false; }
                total += read;
                progress?.Invoke(total);
            }
        }
        finally
        {
            try { to.Close(); } catch (IOException) { }
        }
    }

    static Program Start(string file, IReadOnlyList<string> args)
    {
        var info = new ProcessStartInfo(file) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) info.ArgumentList.Add(a);
        info.Environment["LC_ALL"] = "C.UTF-8";
        try { return new Program(file, Process.Start(info) ?? throw new OperationException(Msg.F("Unable to start {0}.", file))); }
        catch (Win32Exception) { throw new OperationException(Msg.F("The program “{0}” is not installed: run the UrsaNAS installer again on the NAS.", file)); }
    }

    sealed class Program : IDisposable
    {
        const int KeptLines = 4;
        readonly string _name;
        readonly Process _process;
        readonly Task _errors;
        readonly Queue<string> _lastErrors = new();

        public Program(string name, Process process)
        {
            (_name, _process) = (name, process);
            // Read as it comes: a program whose error output is full would wait forever.
            _errors = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                {
                    _lastErrors.Enqueue(line.Length > 300 ? line[..300] : line);
                    if (_lastErrors.Count > KeptLines) _lastErrors.Dequeue();
                }
            });
        }

        public Stream Input => _process.StandardInput.BaseStream;
        public Stream Output => _process.StandardOutput.BaseStream;
        public int ExitCode => _process.ExitCode;
        public Task WaitAsync(CancellationToken ct) => _process.WaitForExitAsync(ct);

        public void Kill()
        {
            try { _process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception) { } // already ended
        }

        public async Task ThrowIfFailedAsync()
        {
            if (!_process.HasExited || _process.ExitCode == 0) return;
            await _errors;
            // A program killed because the other one failed says nothing.
            if (_lastErrors.Count == 0 && _process.ExitCode > 128) return;
            throw new OperationException(Msg.F("{0} failed ({1}): {2}", _name, _process.ExitCode, string.Join(" — ", _lastErrors)));
        }

        public void Dispose()
        {
            Kill();
            // What comes next removes files: nothing must still be writing them.
            _process.WaitForExit(TimeSpan.FromSeconds(30));
            _process.Dispose();
        }
    }
}

/// <summary>
/// For the fake mode and the tests: the "archive" is a first line followed by the sheet; restoring it makes an almost empty
/// <c>rootfs</c> folder.
/// </summary>
public class FakeLxcArchiver : ILxcArchiver
{
    const string Header = "ursanas-fake-archive\n";

    public virtual async Task PackAsync(string sheetDir, string containerDir, Stream archive, Action<long> filesRead, CancellationToken ct)
    {
        await archive.WriteAsync(System.Text.Encoding.UTF8.GetBytes(Header), ct);
        await archive.WriteAsync(await File.ReadAllBytesAsync(Path.Combine(sheetDir, LxcArchiver.SheetFile), ct), ct);
        filesRead(1);
    }

    public virtual async Task<byte[]?> ReadSheetAsync(Stream archive, CancellationToken ct)
    {
        var all = new MemoryStream();
        await archive.CopyToAsync(all, ct);
        var header = System.Text.Encoding.UTF8.GetBytes(Header);
        var bytes = all.ToArray();
        return bytes.AsSpan().StartsWith(header) ? bytes[header.Length..] : null;
    }

    public virtual Task UnpackAsync(Stream archive, string destDir, Action<long> archiveRead, CancellationToken ct)
    {
        Directory.CreateDirectory(destDir + "/rootfs/etc");
        File.WriteAllText(destDir + "/rootfs/etc/os-release", "ID=debian\nVERSION_CODENAME=trixie\n");
        archiveRead(archive.Length);
        return Task.CompletedTask;
    }
}

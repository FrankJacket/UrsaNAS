using System.Diagnostics;
using Nas.Agent.Services;
using Nas.Contracts;

namespace Nas.Agent.Tests;

/// <summary>
/// With the real tar and zstd: these tests do nothing where they are not installed. Those about owners, devices and
/// capabilities only run as root.
/// </summary>
static class RealTools
{
    public static bool Available => OperatingSystem.IsLinux() && Has("zstd") && Has("tar");
    public static bool AsRoot => Available && Environment.UserName == "root" && Has("setfacl") && Has("setcap") && Has("getcap") && Has("python3");

    static bool Has(string program) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Append("/usr/sbin").Append("/sbin")
            .Any(d => File.Exists(d + "/" + program));

    public static string Shell(string script)
    {
        var info = new ProcessStartInfo("sh") { RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-ec");
        info.ArgumentList.Add(script);
        using var p = Process.Start(info)!;
        var errors = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, script + "\n" + errors.Result);
        return output;
    }
}

public class LxcRealArchiverTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("ursanas-archive-").FullName;
    readonly LxcArchiver _archiver = new();

    public void Dispose() => Directory.Delete(_dir, true);

    string Source()
    {
        Directory.CreateDirectory(_dir + "/sheet");
        File.WriteAllText(_dir + "/sheet/" + LxcArchiver.SheetFile, "{\"a sheet\":1}");
        Directory.CreateDirectory(_dir + "/source/rootfs/etc");
        File.WriteAllText(_dir + "/source/rootfs/etc/hostname", "web\n");
        // Content that does not compress: the archive has a real size.
        var random = new byte[8 << 20];
        new Random(1).NextBytes(random);
        File.WriteAllBytes(_dir + "/source/rootfs/random", random);
        File.CreateSymbolicLink(_dir + "/source/rootfs/etc/link", "/etc/shadow");
        return _dir + "/source";
    }

    async Task<string> PackAsync(string source)
    {
        var file = _dir + "/a.lxc.tar.zst";
        await using var archive = File.Create(file);
        await _archiver.PackAsync(_dir + "/sheet", source, archive, _ => { }, CancellationToken.None);
        return file;
    }

    async Task UnpackAsync(string file, string dest)
    {
        Directory.CreateDirectory(dest);
        await using var archive = File.OpenRead(file);
        await _archiver.UnpackAsync(archive, dest, _ => { }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task An_archive_gives_back_its_sheet_and_the_files_only()
    {
        if (!RealTools.Available) return;
        var file = await PackAsync(Source());

        await using (var archive = File.OpenRead(file))
            Assert.Equal("{\"a sheet\":1}", System.Text.Encoding.UTF8.GetString((await _archiver.ReadSheetAsync(archive, CancellationToken.None))!));
        await UnpackAsync(file, _dir + "/dest");

        Assert.Equal(["rootfs"], Directory.GetFileSystemEntries(_dir + "/dest").Select(Path.GetFileName)); // not the sheet
        Assert.Equal(File.ReadAllBytes(_dir + "/source/rootfs/random"), File.ReadAllBytes(_dir + "/dest/rootfs/random"));
        Assert.Equal("/etc/shadow", new FileInfo(_dir + "/dest/rootfs/etc/link").LinkTarget);
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("corrupted")]
    [InlineData("garbage")]
    public async Task A_damaged_archive_is_an_error(string damage)
    {
        if (!RealTools.Available) return;
        var file = await PackAsync(Source());
        var bytes = File.ReadAllBytes(file);
        if (damage == "truncated") bytes = bytes[..(bytes.Length / 2)];
        else if (damage == "corrupted") Array.Fill(bytes, (byte)0x5a, bytes.Length / 2, 64);
        else new Random(2).NextBytes(bytes);
        File.WriteAllBytes(file, bytes);

        await Assert.ThrowsAsync<OperationException>(() => UnpackAsync(file, _dir + "/dest"));
        if (damage != "garbage") return;
        await using var archive = File.OpenRead(file);
        Assert.Null(await _archiver.ReadSheetAsync(archive, CancellationToken.None));
    }

    /// <summary>A destination that is full after a few bytes.</summary>
    sealed class FullStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) =>
            Length > 100_000 ? throw new IOException("No space left on device") : base.WriteAsync(buffer, ct);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
    }

    [Fact]
    public async Task An_archive_that_cannot_be_written_is_an_error_and_not_a_wait()
    {
        if (!RealTools.Available) return;
        var source = Source();
        var pack = _archiver.PackAsync(_dir + "/sheet", source, new FullStream(), _ => { }, CancellationToken.None);

        var e = await Assert.ThrowsAsync<OperationException>(() => pack.WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Contains("No space left", e.Message);
    }

    [Fact]
    public async Task A_cancelled_export_stops_its_programs()
    {
        if (!RealTools.Available) return;
        var source = Source();
        using var cancel = new CancellationTokenSource();
        await using var archive = File.Create(_dir + "/a.lxc.tar.zst");

        var pack = _archiver.PackAsync(_dir + "/sheet", source, archive, _ => cancel.Cancel(), cancel.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pack.WaitAsync(TimeSpan.FromSeconds(60)));
    }

    [Fact]
    public async Task A_folder_that_cannot_be_read_makes_the_export_fail()
    {
        if (!RealTools.Available) return;
        Source();
        await Assert.ThrowsAsync<OperationException>(() => PackAsync(_dir + "/missing"));
    }
}

public partial class LxcServiceTests
{
    /// <summary>The real tar, zstd and checks on real files; LXC itself stays fake.</summary>
    LxcService RealService()
    {
        var real = new ProcessCommandRunner();
        var handler = _run.Handler!;
        _run.Handler = c => c.File is "du" or "find" or "getcap" or "rm" or "chmod" or "chown"
            ? real.RunAsync(c.File, c.Args).GetAwaiter().GetResult() : handler(c);
        var users = new UserService(_run);
        var acl = new Nas.Agent.Services.AclService(_run, users, new GroupService(_run, users), _cfg);
        var backup = new BackupService(_run, acl, _cfg, Microsoft.Extensions.Logging.Abstractions.NullLogger<BackupService>.Instance, new StubLifetime());
        return new LxcService(_run, new VmService(_run, acl, backup, _cfg), backup, new FakeLxcImageSource(), _cfg, acl, new LxcArchiver());
    }

    /// <summary>The files of an unprivileged container, with what only a faithful copy keeps.</summary>
    void MakeUnprivilegedFiles() => RealTools.Shell($$"""
        mkdir -p '{{Rootfs}}/d' '{{Rootfs}}/var/lib/docker'
        cd '{{Rootfs}}'
        echo owned >d/owned; echo s >d/setuid; echo a >d/acl; echo x >d/xattr; echo l >d/hard1; ln d/hard1 d/hard2
        cp /bin/true d/capability
        truncate -s 1G d/sparse; printf start | dd of=d/sparse conv=notrunc status=none
        chown -R 1000000:1000000 .
        chown 1001234:1005678 d/owned; chmod 4755 d/setuid
        setfacl -m u:1001001:rw d/acl
        python3 -c "import os; os.setxattr('d/xattr', 'user.note', b'hello')"
        setcap -n 1000000 cap_net_raw+ep d/capability
        mknod var/lib/docker/whiteout c 0 0; chown 1000000:1000000 var/lib/docker/whiteout
        python3 -c "import socket; socket.socket(socket.AF_UNIX).bind('d/socket')"; chown 1000000:1000000 d/socket
        """);

    static string Describe(string rootfs) => RealTools.Shell($$"""
        cd '{{rootfs}}'
        find . ! -type s -printf '%p %y %m %U:%G %n %l\n' | sort
        getfacl -n -p d/acl
        getcap -n d/capability
        python3 -c "import os; print(os.getxattr('d/xattr', 'user.note'))"
        sha256sum d/owned d/sparse
        du -k d/sparse | awk '$1 < 1024 { print "sparse" }'
        """);

    async Task<LxcJob> RealRestoreAsync(LxcService service)
    {
        var file = Path.GetFileName(Assert.Single(service.Jobs()).File);
        await service.RestoreAsync(new RestoreLxcRequest("backups", "", file, "copy"));
        await service.JobTask.WaitAsync(TimeSpan.FromSeconds(120));
        return Assert.Single(service.Jobs());
    }

    async Task<LxcService> RealExportAsync()
    {
        var service = RealService();
        await service.ExportAsync("web", new ExportLxcRequest("backups", ""));
        await service.JobTask.WaitAsync(TimeSpan.FromSeconds(120));
        var job = Assert.Single(service.Jobs());
        Assert.Equal((LxcJobState.Done, null), (job.State, job.Error));
        return service;
    }

    [Fact]
    public async Task As_root_a_real_export_and_restore_keep_the_files_as_they_are()
    {
        if (!RealTools.AsRoot) return;
        var share = ExportableContainer();
        MakeUnprivilegedFiles();
        Behave();
        var service = await RealExportAsync();
        Assert.Equal("600", RealTools.Shell($"stat -c %a '{Assert.Single(Directory.GetFiles(share))}'").Trim());

        var job = await RealRestoreAsync(service);

        Assert.Equal((LxcJobState.Done, null), (job.State, job.Error));
        Assert.Equal(Describe(Rootfs), Describe(LxcPath + "/copy/rootfs"));
        Assert.Equal("0:1000000 775\n", RealTools.Shell($"stat -c '%u:%g %a' '{LxcPath}/copy'"));
        Assert.Equal("644\n", RealTools.Shell($"stat -c %a '{LxcPath}/copy/config'"));
    }

    [Theory]
    [InlineData("cp /bin/true su; chown 0:0 su; chmod 4755 su")]
    [InlineData("echo x >group; chown 1000000:0 group")]
    [InlineData("echo x >high; chown 1065536:1000000 high")]
    [InlineData("cp /bin/true cap; chown 1000000:1000000 cap; setcap cap_net_raw+ep cap")]
    [InlineData("cp /bin/true cap; chown 1000000:1000000 cap; setcap -n 2000000 cap_net_raw+ep cap")]
    [InlineData("mknod disk b 8 0; chown 1000000:1000000 disk")]
    [InlineData("mknod null c 1 3; chown 1000000:1000000 null")]
    [InlineData("cp /bin/true \"$(printf 'x cap_net_raw=ep [rootid=1000000]\\ny')\"; chown 1000000:1000000 x*; setcap cap_net_raw+ep x*")]
    public async Task As_root_an_unprivileged_archive_with_rights_on_the_NAS_is_refused(string trap)
    {
        if (!RealTools.AsRoot) return;
        ExportableContainer();
        MakeUnprivilegedFiles();
        RealTools.Shell($"cd '{Rootfs}'; {trap}");
        Behave();
        var service = await RealExportAsync();

        var job = await RealRestoreAsync(service);

        Assert.Equal(LxcJobState.Failed, job.State);
        Assert.Contains("unprivileged container cannot have", job.Error);
        Assert.False(Directory.Exists(LxcPath + "/copy"));
        Assert.Null(job.Warning);
    }

    [Fact]
    public async Task As_root_a_rootfs_that_is_a_link_is_refused_and_its_target_is_kept()
    {
        if (!RealTools.AsRoot) return;
        var share = ExportableContainer();
        Behave();
        var service = RealService();
        // Made by hand: UrsaNAS itself does not export such a folder.
        Directory.CreateDirectory(_dir + "/victim");
        File.WriteAllText(_dir + "/victim/witness", "kept");
        Directory.CreateDirectory(_dir + "/trap/sheet");
        Directory.CreateDirectory(_dir + "/trap/container");
        File.WriteAllBytes(_dir + "/trap/sheet/" + LxcArchiver.SheetFile, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new LxcSheet(LxcSheet.CurrentFormat, "web", DateTimeOffset.UnixEpoch, "linux64", true, "", null, null, 0, null, [])));
        Directory.CreateSymbolicLink(_dir + "/trap/container/rootfs", _dir + "/victim");
        await using (var archive = File.Create(share + "/trap.lxc.tar.zst"))
            await new LxcArchiver().PackAsync(_dir + "/trap/sheet", _dir + "/trap/container", archive, _ => { }, CancellationToken.None);

        await service.RestoreAsync(new RestoreLxcRequest("backups", "", "trap.lxc.tar.zst", "copy", TrustPrivileged: true));
        await service.JobTask.WaitAsync(TimeSpan.FromSeconds(120));

        Assert.Equal(LxcJobState.Failed, Assert.Single(service.Jobs()).State);
        Assert.Equal("kept", File.ReadAllText(_dir + "/victim/witness"));
        Assert.False(Directory.Exists(LxcPath + "/copy"));
    }
}

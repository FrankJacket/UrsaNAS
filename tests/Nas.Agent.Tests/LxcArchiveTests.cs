using System.Text.Json;
using Nas.Agent.Services;
using Nas.Contracts;

namespace Nas.Agent.Tests;

/// <summary>The fake archiver, with what a test needs to happen while it writes or reads.</summary>
public sealed class TestArchiver : FakeLxcArchiver
{
    /// <summary>Runs once the archive has been started.</summary>
    public Func<CancellationToken, Task>? WhilePacking;
    /// <summary>Replaces the extraction.</summary>
    public Func<string, CancellationToken, Task>? Unpack;

    public override async Task PackAsync(string sheetDir, string containerDir, Stream archive, Action<long> filesRead, CancellationToken ct)
    {
        await base.PackAsync(sheetDir, containerDir, archive, filesRead, ct);
        if (WhilePacking is not null) await WhilePacking(ct);
    }

    public override Task UnpackAsync(Stream archive, string destDir, Action<long> archiveRead, CancellationToken ct) =>
        Unpack?.Invoke(destDir, ct) ?? base.UnpackAsync(archive, destDir, archiveRead, ct);
}

public class LxcArchiveRulesTests
{
    static LxcSheet Sheet(bool privileged = false, string arch = "linux64", int? memory = null, int? cpus = null) =>
        new(LxcSheet.CurrentFormat, "web", DateTimeOffset.UnixEpoch, arch, privileged, "", memory, cpus, 10, "debian trixie", []);

    static (LxcSheet? Sheet, string? Problem) Parse(LxcSheet s) => LxcSheet.Parse(JsonSerializer.SerializeToUtf8Bytes(s));

    [Fact]
    public void A_sheet_is_read_back_and_a_wrong_one_is_refused()
    {
        Assert.Null(Parse(Sheet()).Problem);
        Assert.Null(LxcSheet.Parse(null).Sheet);
        Assert.Null(LxcSheet.Parse("{}"u8.ToArray()).Sheet);
        Assert.Null(LxcSheet.Parse("not json"u8.ToArray()).Sheet);
        Assert.Null(Parse(Sheet() with { Format = "other/1" }).Sheet);
        Assert.Null(Parse(Sheet() with { Name = "../x" }).Sheet);
        Assert.Null(Parse(Sheet(memory: 1)).Sheet);
        Assert.Null(Parse(Sheet(cpus: 100_000)).Sheet);
        Assert.Null(Parse(Sheet() with { Bridge = "br0\nlxc.hook.pre-start = /bin/true" }).Sheet);
        Assert.Null(Parse(Sheet() with { Folders = ["a\nb"] }).Sheet);
        Assert.NotNull(Parse(Sheet(arch: "linux32")).Problem);
        Assert.NotNull(Parse(Sheet(arch: "linux64\nlxc.hook.pre-start = /bin/true")).Problem);
    }

    [Fact]
    public void A_restored_configuration_holds_only_known_settings()
    {
        var lines = LxcService.RestoredConfig(["lxc.apparmor.profile = generated"], Sheet(memory: 512, cpus: 2), "copy", "br0",
            "/mnt/d/ursanas-lxc/copy/rootfs", null, "00:16:3e:aa:bb:cc");
        Assert.Equal(["lxc.include = /usr/share/lxc/config/common.conf", "lxc.include = /usr/share/lxc/config/userns.conf",
            "lxc.apparmor.profile = generated", "lxc.net.0.type = veth", "lxc.net.0.link = br0", "lxc.net.0.flags = up",
            "lxc.net.0.hwaddr = 00:16:3e:aa:bb:cc", "lxc.idmap = u 0 1000000 65536", "lxc.idmap = g 0 1000000 65536",
            "lxc.arch = linux64", "lxc.rootfs.path = dir:/mnt/d/ursanas-lxc/copy/rootfs", "lxc.uts.name = copy", "# ursanas.managed = true",
            "lxc.cgroup2.memory.max = 512M", "lxc.cgroup2.memory.swap.max = 0", "lxc.cgroup2.cpu.max = 200000 100000"], lines);

        var privileged = LxcService.RestoredConfig([], Sheet(privileged: true), "copy", "lxcbr0", "/r/rootfs", "tank/ursanas-lxc/copy", "00:16:3e:aa:bb:cc");
        Assert.DoesNotContain(privileged, l => l.Contains("userns") || l.StartsWith("lxc.idmap"));
        Assert.Contains("# ursanas.dataset = tank/ursanas-lxc/copy", privileged);
    }

    [Theory]
    [InlineData("/x/rootfs/usr/bin/ping cap_net_raw=ep [rootid=1000000]", true)]
    [InlineData("/x/rootfs/usr/bin/ping cap_net_raw=ep [rootid=1065535]", true)]
    [InlineData("/x/rootfs/usr/bin/ping cap_net_raw=ep", false)]
    [InlineData("/x/rootfs/usr/bin/ping cap_net_raw=ep [rootid=0]", false)]
    [InlineData("/x/rootfs/usr/bin/ping cap_net_raw=ep [rootid=1065536]", false)]
    [InlineData("/x/rootfs/a [rootid=1000000] cap_sys_admin=ep", false)]
    public void Only_a_capability_of_the_containers_is_accepted(string line, bool accepted) =>
        Assert.Equal(accepted, LxcService.IsContainerCapability(line));

    [Fact]
    public void Tar_extracts_the_files_only_and_keeps_them_inside()
    {
        var unpack = LxcArchiver.UnpackArgs("/dest");
        Assert.Equal("rootfs", unpack[^1]);
        Assert.DoesNotContain("-P", unpack);
        Assert.DoesNotContain("--absolute-names", unpack);
        Assert.Contains("--xattrs-include=*", unpack);
        var pack = LxcArchiver.PackArgs("/sheet", "/container");
        Assert.DoesNotContain("--one-file-system", pack);
        Assert.Contains("--xattrs-include=*", pack);
    }

    [Theory]
    [InlineData("web_2026-11-29_020000.lxc.tar.zst", true)]
    [InlineData("web.tar.zst", false)]
    [InlineData(".lxc.tar.zst", false)]
    [InlineData("../web.lxc.tar.zst", false)]
    [InlineData(".hidden.lxc.tar.zst", false)]
    public void Only_the_name_of_an_archive_is_accepted(string file, bool accepted) => Assert.Equal(accepted, LxcRules.IsArchiveFile(file));
}

public partial class LxcServiceTests
{
    string Rootfs => _dir + "/roots/web/rootfs";

    /// <summary>A managed container with files, and a share "backups" to export to.</summary>
    string ExportableContainer(params string[] more)
    {
        Directory.CreateDirectory(Rootfs + "/etc");
        Existing("web", ["# ursanas.managed = true", "lxc.net.0.link = lxcbr0", "lxc.arch = linux64", "lxc.idmap = u 0 1000000 65536",
            "lxc.cgroup2.memory.max = 512M", "lxc.hook.pre-start = /bin/mine", "lxc.rootfs.path = dir:" + Rootfs, .. more]);
        Directory.CreateDirectory(_dir + "/net/lxcbr0");
        return Share("backups");
    }

    /// <summary>The commands that change the state of the container, and those a restore removes files with.</summary>
    void Behave(bool shutsDown = true, string outsideRange = "", string devices = "", string capabilities = "")
    {
        _run.Handler = c =>
        {
            switch (c.File)
            {
                case "lxc-stop":
                    if (!shutsDown) return new(1, "", "timeout");
                    _state = "STOPPED";
                    return new(0, "", "");
                case "systemctl" when c.Args[0] == "start": _state = "RUNNING"; return new(0, "", "");
                case "du": return new(0, "4096\t" + c.Args[^1] + "\n", "");
                case "find": return new(0, c.Args.Contains("-print") ? outsideRange : devices, "");
                case "getcap": return new(0, capabilities, "");
                case "rm": Directory.Delete(c.Args[^1], true); return new(0, "", "");
                // As ZFS does, the new dataset is mounted: its folder exists.
                case "sh" when c.Args.Contains("zfs") && c.Args.Contains("create"):
                    Directory.CreateDirectory(_dir + "/pool/" + c.Args[^1]);
                    return new(0, "", "");
                default: return Handle(c);
            }
        };
    }

    LxcJob Job => Assert.Single(_svc.Jobs());

    async Task<LxcJob> ExportAsync()
    {
        await _svc.ExportAsync("web", new ExportLxcRequest("backups", ""));
        await _svc.JobTask;
        return Job;
    }

    static string[] FilesIn(string folder) => Directory.GetFiles(folder).Select(Path.GetFileName).ToArray()!;

    [Fact]
    public async Task A_stopped_container_is_exported_and_stays_stopped()
    {
        var share = ExportableContainer();
        Behave();

        var job = await ExportAsync();

        Assert.Equal((LxcJobState.Done, null, null), (job.State, job.Error, job.Warning));
        var file = Assert.Single(FilesIn(share));
        Assert.Matches("^web_\\d{4}-\\d{2}-\\d{2}_\\d{6}\\.lxc\\.tar\\.zst$", file);
        Assert.Equal(share + "/" + file, job.File);
        Assert.DoesNotContain(_run.Calls, c => c.File == "lxc-stop" || c.File == "systemctl" && c.Args[0] == "start");

        var archive = await _svc.ArchiveAsync("backups", "", file);
        Assert.Equal(("web", false, "", 4096L, null), (archive.Name, archive.Privileged, archive.Bridge, archive.SizeBytes, archive.Problem));
        Assert.DoesNotContain("hook", File.ReadAllText(share + "/" + file)); // the configuration is not in the archive
    }

    [Fact]
    public void Retention_only_takes_the_archives_of_the_task_and_the_container()
    {
        string[] files =
        [
            "web_2026-01-01_000000_auto-aaaa.lxc.tar.zst", "web_2026-01-02_000000_auto-aaaa.lxc.tar.zst",
            "web_2026-01-03_000000_auto-aaaa.lxc.tar.zst", "web_2026-01-04_000000_auto-aaaa.lxc.tar.zst",
            "web_2025-01-01_000000.lxc.tar.zst", // made by hand
            "web_2025-01-01_000000_auto-bbbb.lxc.tar.zst", // another task
            "web2_2025-01-01_000000_auto-aaaa.lxc.tar.zst", // another container
            "my-web_2025-01-01_000000_auto-aaaa.lxc.tar.zst", "web_2025-01-01_000000_auto-aaaa.lxc.tar.zst.bak", "notes.txt",
        ];

        Assert.Equal([files[0]], LxcService.ExpiredArchives(files, "web", "aaaa", 3, files[3]));
        // The one just written stays, even if the clock was set back since the others.
        Assert.DoesNotContain(files[0], LxcService.ExpiredArchives(files, "web", "aaaa", 1, files[0]));
        Assert.Equal(3, LxcService.ExpiredArchives(files, "web", "aaaa", 1, files[0]).Count);
        Assert.Empty(LxcService.ExpiredArchives(files, "web", "", 1, files[0]));
        Assert.Empty(LxcService.ExpiredArchives(files, "web", "aaaa", 0, files[0]));
    }

    static ExportLxcRequest Scheduled(char id, int keep = 2) => new("backups", "", new string(id, 32), "aaaa", keep);

    [Fact]
    public async Task A_scheduled_export_keeps_the_latest_archives_and_its_result()
    {
        var share = ExportableContainer();
        Behave();
        foreach (var old in new[] { "web_2020-01-01_000000_auto-aaaa", "web_2021-01-01_000000_auto-aaaa", "web_2019-01-01_000000" })
            File.WriteAllText($"{share}/{old}.lxc.tar.zst", "old");

        await _svc.ExportAsync("web", Scheduled('1'));
        await _svc.JobTask;

        var job = _svc.JobById(new string('1', 32))!;
        Assert.Equal((LxcJobState.Done, null), (job.State, job.RetentionError));
        Assert.Equal(["web_2020-01-01_000000_auto-aaaa.lxc.tar.zst"], job.Deleted!);
        Assert.Matches("web_\\d{4}-\\d{2}-\\d{2}_\\d{6}_auto-aaaa\\.lxc\\.tar\\.zst$", job.File);
        Assert.Equal(3, FilesIn(share).Length);

        // Closed in the interface, then followed by another one: the task still reads its result.
        _svc.DismissJob(job.Id);
        Assert.Empty(_svc.Jobs());
        await ExportAsync();
        Assert.Equal(LxcJobState.Done, _svc.JobById(job.Id)!.State);
        Assert.Null(_svc.JobById("unknown"));
        await Assert.ThrowsAsync<OperationException>(() => _svc.ExportAsync("web", Scheduled('1'))); // an identifier serves once
    }

    [Fact]
    public async Task A_failed_scheduled_export_deletes_no_older_archive()
    {
        var share = ExportableContainer();
        Behave();
        File.WriteAllText($"{share}/web_2020-01-01_000000_auto-aaaa.lxc.tar.zst", "old");
        _archiver.WhilePacking = _ => throw new OperationException("failed");

        await _svc.ExportAsync("web", Scheduled('2', keep: 1));
        await _svc.JobTask;

        Assert.Equal(LxcJobState.Failed, _svc.JobById(new string('2', 32))!.State);
        Assert.Equal(["web_2020-01-01_000000_auto-aaaa.lxc.tar.zst"], FilesIn(share));
    }

    [Theory]
    [InlineData("11111111111111111111111111111111", null, 2)]
    [InlineData(null, "aaaa", 2)]
    [InlineData("short", "aaaa", 2)]
    [InlineData("11111111111111111111111111111111", "../a", 2)]
    [InlineData("11111111111111111111111111111111", "aaaa", 0)]
    [InlineData(null, null, 2)]
    public void A_scheduled_export_is_asked_for_completely(string? id, string? tag, int keep) =>
        Assert.NotNull(LxcRules.ValidateExport(new ExportLxcRequest("backups", "", id, tag, keep)));

    [Fact]
    public async Task Only_an_existing_archive_of_UrsaNAS_is_described()
    {
        var share = ExportableContainer();
        File.WriteAllText(share + "/other.lxc.tar.zst", "something else");

        Assert.NotNull((await _svc.ArchiveAsync("backups", "", "other.lxc.tar.zst")).Problem);
        await Assert.ThrowsAsync<OperationException>(() => _svc.ArchiveAsync("backups", "", "missing.lxc.tar.zst"));
        await Assert.ThrowsAsync<OperationException>(() => _svc.ArchiveAsync("backups", "", "other.txt"));
        await Assert.ThrowsAsync<OperationException>(() => _svc.ArchiveAsync("backups", "..", "other.lxc.tar.zst"));
        if (OperatingSystem.IsWindows()) return; // links need a special right there
        File.CreateSymbolicLink(share + "/link.lxc.tar.zst", share + "/other.lxc.tar.zst");
        await Assert.ThrowsAsync<OperationException>(() => _svc.ArchiveAsync("backups", "", "link.lxc.tar.zst"));
    }

    [Fact]
    public async Task A_running_container_is_shut_down_without_force_and_started_again()
    {
        var share = ExportableContainer();
        _state = "RUNNING";
        Behave();

        Assert.Equal(LxcJobState.Done, (await ExportAsync()).State);

        var stop = Assert.Single(_run.Calls, c => c.File == "lxc-stop");
        Assert.Contains("--nokill", stop.Args);
        Assert.DoesNotContain("-k", stop.Args);
        Assert.Single(_run.Calls, c => c.File == "systemctl" && c.Args[0] == "start");
        Assert.Single(FilesIn(share));
    }

    [Fact]
    public async Task Nothing_is_exported_when_the_container_does_not_shut_down()
    {
        var share = ExportableContainer();
        _state = "RUNNING";
        Behave(shutsDown: false);

        Assert.Equal(LxcJobState.Failed, (await ExportAsync()).State);

        Assert.Empty(FilesIn(share));
        Assert.DoesNotContain(_run.Calls, c => c.File == "systemctl" && c.Args[0] == "start");
    }

    [Fact]
    public async Task A_failed_export_leaves_no_file_and_restarts_the_container()
    {
        var share = ExportableContainer();
        _state = "RUNNING";
        Behave();
        _archiver.WhilePacking = _ => throw new OperationException("disk full");

        var job = await ExportAsync();

        Assert.Equal((LxcJobState.Failed, "disk full"), (job.State, job.Error));
        Assert.Empty(FilesIn(share));
        Assert.Single(_run.Calls, c => c.File == "systemctl" && c.Args[0] == "start");
    }

    [Fact]
    public async Task During_an_export_the_container_is_not_touched_and_cancelling_it_leaves_nothing()
    {
        var share = ExportableContainer();
        Behave();
        var packing = new TaskCompletionSource();
        _archiver.WhilePacking = async ct =>
        {
            packing.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };

        await _svc.ExportAsync("web", new ExportLxcRequest("backups", ""));
        await packing.Task.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.EndsWith(".partial", Assert.Single(FilesIn(share)));
        foreach (var action in new[] { "start", "shutdown", "stop", "remove" })
            await Assert.ThrowsAsync<OperationException>(() => _svc.ActionAsync("web", action));
        await Assert.ThrowsAsync<OperationException>(() => _svc.SaveSettingsAsync("web", new LxcSettings(false, null, null, "", null)));
        await Assert.ThrowsAsync<OperationException>(() => _svc.AddFolderAsync("web", Folder("backups")));
        await Assert.ThrowsAsync<OperationException>(() => _svc.ExportAsync("web", new ExportLxcRequest("backups", "")));
        _svc.DismissJob(Job.Id);
        Assert.Equal(LxcJobState.Running, Job.State); // a running job cannot be dismissed

        _svc.CancelJob(Job.Id);
        await _svc.JobTask.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(LxcJobState.Cancelled, Job.State);
        Assert.Empty(FilesIn(share));
        _svc.DismissJob(Job.Id);
        Assert.Empty(_svc.Jobs());
    }

    [Fact]
    public async Task A_mount_inside_the_files_refuses_the_export()
    {
        var share = ExportableContainer();
        Behave();
        MountedAre((share, "ext4"), (Rootfs + "/mnt/data", "ext4"));

        await Assert.ThrowsAsync<OperationException>(() => _svc.ExportAsync("web", new ExportLxcRequest("backups", "")));
        Assert.Empty(_svc.Jobs());
    }

    /// <summary>Exports the container, then restores the archive under another name.</summary>
    async Task<LxcJob> RestoreAsync(bool trust = false, string name = "copy", string? storage = null)
    {
        var file = Path.GetFileName(Job.File);
        await _svc.RestoreAsync(new RestoreLxcRequest("backups", "", file, name, StorageDir: storage, TrustPrivileged: trust));
        await _svc.JobTask;
        return Job;
    }

    [Fact]
    public async Task A_restore_makes_a_new_container_with_a_new_configuration()
    {
        ExportableContainer();
        Behave();
        await ExportAsync();
        var lockedFirst = false;
        _archiver.Unpack = (folder, _) =>
        {
            lockedFirst = _run.Calls.Any(c => c.File == "chmod" && c.Args[0] == "0700" && c.Args[^1] == folder);
            Assert.False(File.Exists(folder + "/config")); // not a container before the check
            Directory.CreateDirectory(folder + "/rootfs");
            return Task.CompletedTask;
        };

        var job = await RestoreAsync();

        Assert.Equal((LxcJobState.Done, null), (job.State, job.Error));
        Assert.True(lockedFirst);
        var config = ConfigText("copy");
        Assert.Contains("lxc.rootfs.path = dir:" + LxcPath + "/copy/rootfs", config);
        Assert.Contains("lxc.uts.name = copy", config);
        Assert.Contains("lxc.cgroup2.memory.max = 512M", config);
        Assert.DoesNotContain("lxc.hook", config);
        Assert.DoesNotContain("lxc.start.auto", config);
        Assert.Contains(_run.Calls, c => c.File == "chown" && c.Args.SequenceEqual(new[] { "0:1000000", LxcPath + "/copy" }));
        Assert.Contains(_run.Calls, c => c.File == "getcap");
    }

    [Fact]
    public async Task An_existing_container_is_never_replaced()
    {
        ExportableContainer();
        Behave();
        await ExportAsync();

        await Assert.ThrowsAsync<OperationException>(() => RestoreAsync(name: "web"));
        Assert.True(File.Exists(LxcPath + "/web/config"));
    }

    [Theory]
    [InlineData("/x/rootfs/su\n", "", "")]
    [InlineData("", "0:0\n8:0\n", "")]
    [InlineData("", "", "/x/rootfs/bin/ping cap_net_raw=ep\n")]
    public async Task An_unprivileged_archive_with_rights_on_the_NAS_restores_nothing(string outside, string devices, string capabilities)
    {
        ExportableContainer();
        Behave(outsideRange: outside, devices: devices, capabilities: capabilities);
        await ExportAsync();

        var job = await RestoreAsync();

        Assert.Equal(LxcJobState.Failed, job.State);
        Assert.False(Directory.Exists(LxcPath + "/copy"));
        Assert.Null(job.Warning);
    }

    [Fact]
    public async Task The_marks_of_deleted_files_and_the_capabilities_of_the_container_are_accepted()
    {
        ExportableContainer();
        Behave(devices: "0:0\n", capabilities: "/x/rootfs/bin/ping cap_net_raw=ep [rootid=1000000]\n");
        await ExportAsync();

        Assert.Equal(LxcJobState.Done, (await RestoreAsync()).State);
    }

    [Fact]
    public async Task A_rootfs_that_is_a_link_restores_nothing()
    {
        if (OperatingSystem.IsWindows()) return; // links need a special right there
        ExportableContainer();
        Behave();
        await ExportAsync();
        Directory.CreateDirectory(_dir + "/victim");
        File.WriteAllText(_dir + "/victim/witness", "kept");
        _archiver.Unpack = (folder, _) =>
        {
            Directory.CreateSymbolicLink(folder + "/rootfs", _dir + "/victim");
            return Task.CompletedTask;
        };
        _run.Handler = Without(_run.Handler!, "rm", c => RemoveWithoutFollowing(c.Args[^1]));

        Assert.Equal(LxcJobState.Failed, (await RestoreAsync()).State);
        Assert.Equal("kept", File.ReadAllText(_dir + "/victim/witness"));
        Assert.False(Directory.Exists(LxcPath + "/copy"));
    }

    static Func<FakeRunner.Call, CommandResult> Without(Func<FakeRunner.Call, CommandResult> handler, string file, Action<FakeRunner.Call> instead) =>
        c =>
        {
            if (c.File != file) return handler(c);
            instead(c);
            return new(0, "", "");
        };

    static void RemoveWithoutFollowing(string folder)
    {
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
            if (entry.LinkTarget is not null) entry.Delete();
        Directory.Delete(folder, true);
    }

    [Fact]
    public async Task A_privileged_archive_needs_the_trust_of_the_user()
    {
        ExportableContainer();
        var config = LxcPath + "/web/config";
        File.WriteAllLines(config, File.ReadAllLines(config).Where(l => !l.StartsWith("lxc.idmap")));
        Behave();
        await ExportAsync();

        await Assert.ThrowsAsync<OperationException>(() => RestoreAsync());
        Assert.False(Directory.Exists(LxcPath + "/copy"));

        Assert.Equal(LxcJobState.Done, (await RestoreAsync(trust: true)).State);
        Assert.DoesNotContain("lxc.idmap", ConfigText("copy"));
        Assert.DoesNotContain(_run.Calls, c => c.File is "find" or "getcap");
    }

    [Fact]
    public async Task A_restore_stops_before_the_disk_is_full_and_removes_what_it_made()
    {
        ExportableContainer();
        Behave();
        await ExportAsync();
        var disk = _dir + "/mnt/disk1";
        Directory.CreateDirectory(disk);
        long free = 100L << 30;
        _svc.FreeSpace = _ => Interlocked.Read(ref free);
        _archiver.Unpack = async (folder, ct) =>
        {
            Directory.CreateDirectory(folder + "/rootfs");
            Interlocked.Exchange(ref free, 10 << 20);
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        };

        var job = await RestoreAsync(storage: disk);

        Assert.Equal(LxcJobState.Failed, job.State);
        Assert.Contains("full", job.Error);
        Assert.False(Directory.Exists(disk + "/ursanas-lxc/copy"));
        Assert.False(Directory.Exists(LxcPath + "/copy"));
    }

    [Fact]
    public async Task A_restore_into_a_pool_removes_its_dataset_when_it_fails()
    {
        ExportableContainer();
        Behave();
        await ExportAsync();
        _archiver.Unpack = (_, _) => throw new OperationException("damaged");

        var file = Path.GetFileName(Job.File);
        await _svc.RestoreAsync(new RestoreLxcRequest("backups", "", file, "copy", Pool: "tank"));
        await _svc.JobTask;

        Assert.Equal((LxcJobState.Failed, "damaged"), (Job.State, Job.Error));
        Assert.Contains("zfs destroy tank/ursanas-lxc/copy", Commands("zfs"));
        Assert.DoesNotContain(Commands("zfs"), c => c.Contains("destroy -r"));
    }
}

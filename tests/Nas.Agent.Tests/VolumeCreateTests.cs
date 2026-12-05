using Microsoft.Extensions.Configuration;
using Nas.Agent.Services;
using Nas.Contracts;

namespace Nas.Agent.Tests;

public class VolumeCreateTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "ursanas-volume-" + Guid.NewGuid().ToString("N"));
    readonly FakeRunner _run = new();
    readonly List<DiskInfo> _list = [];
    readonly DiskService _svc;
    readonly string _fstab, _root;

    sealed class ListProvider(List<DiskInfo> disks) : IDiskProvider
    {
        public Task<IReadOnlyList<DiskInfo>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DiskInfo>>(disks);
    }

    static DiskInfo Free(string path) => new(Path.GetFileName(path), path, 10L << 30, "Virtual Disk", "S1", false, [], [], null, 10L << 30);

    public VolumeCreateTests()
    {
        var bin = Path.Combine(_dir, "bin");
        _root = Path.Combine(_dir, "storage").Replace((char)92, '/');
        _fstab = Path.Combine(_dir, "fstab");
        Directory.CreateDirectory(bin);
        File.WriteAllText(Path.Combine(bin, "mkfs.btrfs"), "x");
        File.WriteAllText(Path.Combine(bin, "mkfs.ext4"), "x");
        File.WriteAllText(Path.Combine(bin, "e2label"), "x");
        File.WriteAllText(Path.Combine(bin, "btrfs"), "x");
        File.WriteAllText(_fstab, "UUID=abc / ext4 defaults 0 1\n");
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Disks:Fstab"] = _fstab, ["Disks:MountRoot"] = _root, ["Disks:TempMountRoot"] = _root, ["Disks:BinDirs"] = bin, ["Disks:NoWait"] = "true",
        }).Build();
        _svc = new DiskService(_run, new ListProvider(_list), cfg, new ZfsService(_run, new ListProvider(_list), cfg));
        _run.Handler = c => c.File == "blkid" ? new CommandResult(0, "1234-uuid\n", "") : new CommandResult(0, "", "");
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public async Task A_mirror_is_a_btrfs_raid1_on_the_two_whole_disks_mounted_for_good()
    {
        _list.AddRange([Free("/dev/sdb"), Free("/dev/sdc")]);
        await _svc.CreateVolumeAsync(new("mirror", VolumeKinds.Btrfs, "btrfs", ["/dev/sdb", "/dev/sdc"]));

        var mkfs = Assert.Single(_run.Calls, c => c.File == "mkfs.btrfs");
        Assert.Equal(["-f", "-L", "mirror", "-d", "raid1", "-m", "raid1", "/dev/sdb", "/dev/sdc"], mkfs.Args);
        Assert.Contains(_run.Calls, c => c.File == "mount" && c.Args[^2] == "/dev/sdb" && c.Args[^1] == _root + "/mirror");
        Assert.Contains($"UUID=1234-uuid {_root}/mirror btrfs defaults,nofail 0 2 # ursanas", File.ReadAllText(_fstab));
        Assert.True(_run.Calls.FindIndex(c => c.File == "wipefs") < _run.Calls.FindIndex(c => c.File == "mkfs.btrfs"));
    }

    /// <summary>After mkfs, lsblk reports the new partition without its file system for the first few readings, as it does for a moment on a real disk.</summary>
    sealed class LaggingProvider : IDiskProvider
    {
        public int Reads, FormattedAtRead = int.MaxValue;
        public Task<IReadOnlyList<DiskInfo>> ListAsync(CancellationToken ct = default)
        {
            Reads++;
            if (Reads < FormattedAtRead) return Task.FromResult<IReadOnlyList<DiskInfo>>([Free("/dev/sdb")]);
            var known = Reads >= FormattedAtRead + 3;
            var part = new PartitionInfo("sdb1", "/dev/sdb1", 10L << 30, known ? "ext4" : null, null, known ? "u-1" : null, []);
            return Task.FromResult<IReadOnlyList<DiskInfo>>([Free("/dev/sdb") with { Partitions = [part] }]);
        }
    }

    [Fact]
    public async Task A_single_disk_waits_for_the_new_file_system_to_be_known_before_mounting()
    {
        var provider = new LaggingProvider();
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Disks:Fstab"] = _fstab, ["Disks:MountRoot"] = _root, ["Disks:TempMountRoot"] = _root, ["Disks:BinDirs"] = Path.Combine(_dir, "bin"), ["Disks:NoWait"] = "true",
        }).Build();
        var svc = new DiskService(_run, provider, cfg, new ZfsService(_run, provider, cfg));
        _run.Handler = c => { if (c.File == "mkfs.ext4") provider.FormattedAtRead = provider.Reads + 1; return new CommandResult(0, "", ""); };

        await svc.CreateVolumeAsync(new("data", VolumeKinds.Disk, "ext4", ["/dev/sdb"]));

        Assert.Contains(_run.Calls, c => c.File == "mount" && c.Args[^2] == "/dev/sdb1" && c.Args[^1] == _root + "/data");
        Assert.Contains($"UUID=u-1 {_root}/data ext4 defaults,nofail 0 2 # ursanas", File.ReadAllText(_fstab));
    }

    [Fact]
    public async Task A_busy_disk_stops_everything_before_anything_is_erased()
    {
        _list.AddRange([Free("/dev/sdb"), Free("/dev/sdc") with { Busy = "This disk belongs to a ZFS pool." }]);
        await Assert.ThrowsAsync<OperationException>(() => _svc.CreateVolumeAsync(new("mirror", VolumeKinds.Btrfs, "btrfs", ["/dev/sdb", "/dev/sdc"])));
        Assert.DoesNotContain(_run.Calls, c => c.File is "wipefs" or "mkfs.btrfs");
    }

    [Fact]
    public async Task A_used_name_is_refused_before_anything_is_erased()
    {
        _list.Add(Free("/dev/sdb"));
        Directory.CreateDirectory(_root + "/data");
        File.WriteAllText(_root + "/data/file", "x");
        await Assert.ThrowsAsync<OperationException>(() => _svc.CreateVolumeAsync(new("data", VolumeKinds.Disk, "ext4", ["/dev/sdb"])));
        Assert.Empty(_run.Calls);
    }

    [Theory]
    [InlineData("data", VolumeKinds.Disk, "ext4", 1, true)]
    [InlineData("data", VolumeKinds.Disk, "exfat", 1, false)]
    [InlineData("data", VolumeKinds.Disk, "ext4", 2, false)]
    [InlineData("data", VolumeKinds.Btrfs, "btrfs", 2, true)]
    [InlineData("data", VolumeKinds.Btrfs, "btrfs", 1, false)]
    [InlineData("data", "Raid5", "btrfs", 3, false)]
    [InlineData("bad name", VolumeKinds.Disk, "ext4", 1, false)]
    [InlineData("", VolumeKinds.Disk, "ext4", 1, false)]
    public void Validates_the_request(string name, string kind, string fs, int disks, bool ok)
    {
        var list = new[] { "/dev/sdb", "/dev/sdc", "/dev/sdd" }.Take(disks).ToList();
        Assert.Equal(ok, Rules.ValidateCreateVolume(new CreateVolumeRequest(name, kind, fs, list)) is null);
    }

    [Fact]
    public async Task A_size_limits_the_partition_and_leaves_the_rest_of_the_disk_free()
    {
        _list.Add(Free("/dev/sdb"));
        await Assert.ThrowsAsync<OperationException>(() => _svc.CreateVolumeAsync(new("data", VolumeKinds.Disk, "ext4", ["/dev/sdb"], 20000))); // the disk holds 10 GB
        Assert.DoesNotContain(_run.Calls, c => c.File == "sfdisk");

        try { await _svc.CreateVolumeAsync(new("data", VolumeKinds.Disk, "ext4", ["/dev/sdb"], 2048)); } catch (OperationException) { /* the fake disk list has no new partition to mount */ }
        Assert.Equal("label: gpt\n,2048M,L\n", Assert.Single(_run.Calls, c => c.File == "sfdisk").Stdin);
    }

    [Theory]
    [InlineData(VolumeKinds.Disk, 63, false)]
    [InlineData(VolumeKinds.Disk, 2048, true)]
    [InlineData(VolumeKinds.Btrfs, 2048, false)]
    public void The_size_is_for_a_single_disk_and_at_least_64_MB(string kind, long mb, bool ok)
    {
        var disks = kind == VolumeKinds.Disk ? new[] { "/dev/sdb" } : ["/dev/sdb", "/dev/sdc"];
        Assert.Equal(ok, Rules.ValidateCreateVolume(new("data", kind, kind == VolumeKinds.Disk ? "ext4" : "btrfs", disks, mb)) is null);
    }

    [Fact]
    public void The_same_disk_twice_is_refused() =>
        Assert.NotNull(Rules.ValidateCreateVolume(new("data", VolumeKinds.Btrfs, "btrfs", ["/dev/sdb", "/dev/sdb"])));

    static PartitionInfo Part(string path, string fs, params string[] mounts) => new(Path.GetFileName(path), path, 5L << 30, fs, null, "u-" + Path.GetFileName(path), mounts);

    [Fact]
    public async Task A_disk_with_free_space_gets_its_new_volume_there_without_erasing_anything()
    {
        var disk = Free("/dev/sdb") with { Partitions = [Part("/dev/sdb1", "ext4", _root + "/first")], MountPoints = [_root + "/first"], Busy = "A partition is mounted.", UnallocatedBytes = 5L << 30 };
        _list.Add(disk);
        _run.Handler = c =>
        {
            if (c.File == "mkfs.ext4") _list[0] = disk with { Partitions = [.. disk.Partitions!, Part("/dev/sdb2", "ext4")] };
            return new CommandResult(0, "", "");
        };

        await _svc.CreateVolumeAsync(new("second", VolumeKinds.Disk, "ext4", ["/dev/sdb"], 2048));

        Assert.Equal(",2048M,L\n", Assert.Single(_run.Calls, c => c.File == "sfdisk").Stdin);
        Assert.Contains("--append", _run.Calls.Single(c => c.File == "sfdisk").Args);
        Assert.DoesNotContain(_run.Calls, c => c.File == "wipefs");
        Assert.Contains(_run.Calls, c => c.File == "mount" && c.Args[^2] == "/dev/sdb2" && c.Args[^1] == _root + "/second");
    }

    [Fact]
    public async Task A_volume_on_a_partition_is_renamed_through_its_label()
    {
        _list.Add(Free("/dev/sdb") with { Partitions = [Part("/dev/sdb1", "ext4", _root + "/a")], MountPoints = [_root + "/a"], Busy = "A partition is mounted." });
        await _svc.RenameVolumeAsync(new(_root + "/a", "neu"));
        Assert.Contains(_run.Calls, c => c.File == "e2label" && c.Args.SequenceEqual(["/dev/sdb1", "neu"]));
    }

    [Fact]
    public async Task A_mirror_is_renamed_through_its_mount_point()
    {
        var m = _root + "/m";
        _list.AddRange([Free("/dev/sdb") with { MountPoints = [m], MemberOf = m, Busy = "x" + m }, Free("/dev/sdc") with { MemberOf = m, Busy = "x" + m }]);
        await _svc.RenameVolumeAsync(new(m, "neu"));
        Assert.Contains(_run.Calls, c => c.File == "btrfs" && c.Args.SequenceEqual(["filesystem", "label", m, "neu"]));
    }

    [Fact]
    public async Task Deleting_the_only_partition_of_a_disk_leaves_the_disk_free_again()
    {
        var a = _root + "/a";
        _list.Add(Free("/dev/sdb") with { Partitions = [Part("/dev/sdb1", "ext4", a)], MountPoints = [a], Busy = "A partition is mounted: " + a });
        await _svc.DeleteVolumeAsync(a);

        var order = _run.Calls.Select(c => c.File + " " + string.Join(' ', c.Args)).ToList();
        Assert.Equal(["umount " + a, "wipefs --all --force /dev/sdb1", "sfdisk --delete --no-reread /dev/sdb 1", "partx -u /dev/sdb", "wipefs --all --force /dev/sdb", "blockdev --rereadpt /dev/sdb"], order);
    }

    [Fact]
    public async Task Deleting_a_partition_keeps_the_other_partitions_of_the_disk()
    {
        var a = _root + "/a";
        _list.Add(Free("/dev/sdb") with { Partitions = [Part("/dev/sdb1", "ext4", _root + "/other"), Part("/dev/sdb2", "ext4", a)], MountPoints = [a, _root + "/other"], Busy = "A partition is mounted." });
        await _svc.DeleteVolumeAsync(a);
        Assert.Contains(_run.Calls, c => c.File == "sfdisk" && c.Args.SequenceEqual(["--delete", "--no-reread", "/dev/sdb", "2"]));
        Assert.DoesNotContain(_run.Calls, c => c.File == "wipefs" && c.Args[^1] == "/dev/sdb");
    }

    [Fact]
    public async Task Deleting_a_mirror_erases_both_disks()
    {
        var m = _root + "/m";
        _list.AddRange([Free("/dev/sdb") with { MountPoints = [m], MemberOf = m, Busy = "A partition is mounted: " + m }, Free("/dev/sdc") with { MemberOf = m, Busy = "This device belongs to the Btrfs file system mounted on " + m }]);
        await _svc.DeleteVolumeAsync(m);
        Assert.Contains(_run.Calls, c => c.File == "umount");
        Assert.Contains(_run.Calls, c => c.File == "wipefs" && c.Args[^1] == "/dev/sdb");
        Assert.Contains(_run.Calls, c => c.File == "wipefs" && c.Args[^1] == "/dev/sdc");
    }

    [Theory]
    [InlineData("/etc")]
    [InlineData("/storage/../etc")]
    public async Task Only_volumes_under_the_mount_folders_can_be_deleted(string path)
    {
        _list.Add(Free("/dev/sdb"));
        await Assert.ThrowsAsync<OperationException>(() => _svc.DeleteVolumeAsync(path));
        Assert.Empty(_run.Calls);
    }
}

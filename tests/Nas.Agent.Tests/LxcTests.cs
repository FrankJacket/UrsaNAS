using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nas.Agent.Services;
using Nas.Contracts;

namespace Nas.Agent.Tests;

public class LxcRulesTests
{
    [Theory]
    [InlineData("web", true)]
    [InlineData("Web-2", true)]
    [InlineData("a", true)]
    [InlineData("-web", false)]
    [InlineData("web-", false)]
    [InlineData("my_web", false)]
    [InlineData("my web", false)]
    [InlineData("../web", false)]
    [InlineData("a2345678901234567890123456789012345678901", false)]
    [InlineData("", false)]
    public void The_name_of_a_new_container_is_checked(string name, bool valid) =>
        Assert.Equal(valid, LxcRules.ValidateCreate(new(name, "debian", "trixie")) is null);

    [Fact]
    public void A_creation_needs_a_valid_image_and_one_location_at_most()
    {
        Assert.NotNull(LxcRules.ValidateCreate(new("web", "-d", "trixie")));
        Assert.NotNull(LxcRules.ValidateCreate(new("web", "debian", "")));
        Assert.NotNull(LxcRules.ValidateCreate(new("web", "debian", "trixie", StorageDir: "/mnt/a", Pool: "tank")));
        Assert.NotNull(LxcRules.ValidateCreate(new("web", "debian", "trixie", Pool: "tank/-x")));
        Assert.Null(LxcRules.ValidateCreate(new("web", "debian", "trixie", Pool: "tank/photos"))); // a ZFS volume: a dataset of a pool
        Assert.Null(LxcRules.ValidateCreate(new("web", "debian", "trixie", Pool: "tank", Bridge: "br0")));
    }

    [Fact]
    public void Containers_made_elsewhere_may_have_other_names_but_never_look_like_an_option_or_a_path()
    {
        Assert.True(LxcRules.IsName("old_ct.1"));
        Assert.False(LxcRules.IsName("-k"));
        Assert.False(LxcRules.IsName(".."));
        Assert.False(LxcRules.IsName("a/b"));
    }

    [Fact]
    public void The_configuration_of_a_container_is_read()
    {
        var c = LxcParser.Config(["# comment = x", "lxc.idmap = u 0 1000000 65536", "lxc.net.0.link = lxcbr0",
            "lxc.rootfs.path = dir:/tank/ursanas-lxc/web/rootfs", "# ursanas.dataset = tank/ursanas-lxc/web"]);
        Assert.Equal(new LxcConfig(false, "lxcbr0", "/tank/ursanas-lxc/web/rootfs", "tank/ursanas-lxc/web", Managed: true), c);
        Assert.Equal(new LxcConfig(true, null, "/var/lib/lxc/x/rootfs", null), LxcParser.Config(["lxc.rootfs.path = /var/lib/lxc/x/rootfs"]));
    }

    [Fact]
    public void Link_local_addresses_are_left_out() =>
        Assert.Equal(["10.0.3.5", "fd00::5"], LxcParser.Addresses("10.0.3.5\nfe80::1\nfd00::5\n169.254.3.4\n"));

    [Fact]
    public void The_catalog_keeps_the_default_images_of_the_architecture()
    {
        var images = LxcImageCatalog.Parse(
            "ubuntu;noble;amd64;default;d;p\ndebian;trixie;amd64;default;d;p\ndebian;trixie;amd64;cloud;d;p\n"
            + "debian;bookworm;arm64;default;d;p\ndebian;trixie;amd64;default;e;q\n-x;1;amd64;default;d;p\nbroken\n", "amd64");
        // The latest date of an image is kept.
        Assert.Equal([new LxcImage("debian", "trixie", "e"), new LxcImage("ubuntu", "noble", "d")], images);
    }

    [Fact]
    public void A_dataset_of_the_containers_cannot_be_shared()
    {
        Assert.True(LxcRules.IsStorageDataset("tank/ursanas-lxc"));
        Assert.True(LxcRules.IsStorageDataset("tank/ursanas-lxc/web"));
        Assert.False(LxcRules.IsStorageDataset("tank/ursanas-lxc-old"));
        Assert.False(LxcRules.IsStorageDataset("tank/photos"));
        var share = new ShareDef("web", "", false, ["alice"], "tank/ursanas-lxc/web");
        Assert.Contains("belongs to the LXC containers", Rules.ValidateShares([share], new HashSet<string> { "alice" }));
        Assert.Null(Rules.ValidateShares([share with { Dataset = "tank/photos" }], new HashSet<string> { "alice" }));
    }

    [Fact]
    public void A_copy_is_outdated_when_the_catalog_has_a_later_date()
    {
        var copy = new LxcCachedImage("debian", "trixie", false, 1, "20261117_05:24", null);
        Assert.True(copy.IsOutdated([new LxcImage("debian", "trixie", "20261118_05:24")]));
        Assert.False(copy.IsOutdated([new LxcImage("debian", "trixie", "20261117_05:24")]));
        Assert.False(copy.IsOutdated([new LxcImage("debian", "bookworm", "20261201_05:24")]));
        Assert.False(copy.IsOutdated([new LxcImage("debian", "trixie")]));
        Assert.False((copy with { Build = null }).IsOutdated([new LxcImage("debian", "trixie", "20261118_05:24")]));
    }

    [Fact]
    public void An_unprivileged_container_gets_the_shared_id_range_and_its_own_network_card()
    {
        string[] defaults = ["lxc.apparmor.profile = generated", "lxc.net.0.type = empty", "lxc.idmap = u 0 100000 65536"];
        var lines = LxcService.BuildConfig(defaults, "br0", privileged: false, "00:16:3e:aa:bb:cc");
        Assert.Equal(["lxc.apparmor.profile = generated", "lxc.net.0.type = veth", "lxc.net.0.link = br0", "lxc.net.0.flags = up",
            "lxc.net.0.hwaddr = 00:16:3e:aa:bb:cc", "lxc.idmap = u 0 1000000 65536", "lxc.idmap = g 0 1000000 65536"], lines);
        Assert.DoesNotContain(LxcService.BuildConfig(defaults, "br0", privileged: true, "00:16:3e:aa:bb:cc"), l => l.StartsWith("lxc.idmap"));
    }

    [Fact]
    public void The_shell_of_a_container_starts_with_a_clean_environment()
    {
        var args = TerminalEndpoint.ContainerShellArgs("web");
        Assert.Equal(["-n", "web", "--clear-env"], args.Take(3));
        Assert.Contains("--", args);
        Assert.Equal("/bin/sh", args[Array.IndexOf(args, "--") + 1]);
    }
}

public partial class LxcServiceTests : IDisposable
{
    readonly string _dir = (Path.Combine(Path.GetTempPath(), "ursanas-lxc-test-" + Guid.NewGuid().ToString("N"))).Replace((char)92, '/');
    readonly FakeRunner _run = new();
    readonly TestArchiver _archiver = new();
    readonly LxcService _svc;
    readonly IConfiguration _cfg;

    readonly List<string> _containers = [];
    string _state = "STOPPED";
    string _createdConfig = "";
    bool _createFails;
    bool _unitEnabled, _quotaFails;
    string _quota = "0"; // refquota in bytes, as "zfs get -p" prints it
    string _snapshotList = ""; // what "zfs list -t snapshot" prints
    string _datasetList = ""; // the dataset and what it contains
    string? _datasetListError;
    readonly Dictionary<string, string> _shares = []; // share → folder, as testparm gives it

    // ---- NAS folders

    /// <summary>The mounted file systems, as /proc/self/mountinfo lists them.</summary>
    void MountedAre(params (string At, string FileSystem)[] mounts) =>
        File.WriteAllText(_dir + "/mountinfo", string.Concat(mounts.Prepend(("/", "ext4"))
            .Select(m => $"1 1 8:1 / {m.Item1} rw - {m.Item2} /dev/x rw\n")));

    string Share(string name, string fileSystem = "ext4")
    {
        var path = _dir + "/shares/" + name;
        Directory.CreateDirectory(path);
        _shares[name] = path;
        MountedAre((path, fileSystem));
        return path;
    }

    string ConfigText(string name = "web") => File.ReadAllText(LxcPath + "/" + name + "/config");

    static AddLxcFolderRequest Folder(string place, string path = "", string target = "/mnt/data", bool readOnly = false) =>
        new(place, path, target, readOnly);

    [Fact]
    public async Task A_folder_of_a_share_is_added_to_a_stopped_container_and_removed()
    {
        Managed("web");
        var path = Share("photos") + "/2026/june";
        Directory.CreateDirectory(path);
        await _svc.AddFolderAsync("web", Folder("photos", "2026/june", readOnly: true));

        Assert.Contains($"lxc.mount.entry = {path} mnt/data none bind,ro,", ConfigText());
        var folder = Assert.Single(await _svc.FoldersAsync("web"));
        Assert.Equal(new LxcFolder(path, "/mnt/data", true, null), folder);
        await Assert.ThrowsAsync<OperationException>(() => _svc.AddFolderAsync("web", Folder("photos")));

        await _svc.RemoveFolderAsync("web", "/mnt/data");
        Assert.DoesNotContain("lxc.mount.entry", ConfigText());
        Assert.Empty(await _svc.FoldersAsync("web"));
        Assert.True(Directory.Exists(path));
        await Assert.ThrowsAsync<OperationException>(() => _svc.RemoveFolderAsync("web", "/mnt/data"));
    }

    [Fact]
    public async Task A_folder_can_be_changed_in_one_step_and_a_refusal_changes_nothing()
    {
        Managed("web");
        Share("photos");
        var other = Share("docs") + "/2026";
        Directory.CreateDirectory(other);
        await _svc.AddFolderAsync("web", Folder("photos", target: "/mnt/a"));
        await _svc.AddFolderAsync("web", Folder("photos", target: "/mnt/b"));

        await _svc.UpdateFolderAsync("web", "/mnt/a", Folder("docs", "2026", target: "/mnt/c", readOnly: true));
        var folders = await _svc.FoldersAsync("web");
        Assert.Contains(folders, f => f.Target == "/mnt/c" && f.Path == other && f.ReadOnly);
        Assert.DoesNotContain(folders, f => f.Target == "/mnt/a");

        var before = ConfigText();
        await Assert.ThrowsAsync<OperationException>(() => _svc.UpdateFolderAsync("web", "/mnt/c", Folder("docs", "absent", target: "/mnt/c")));
        await Assert.ThrowsAsync<OperationException>(() => _svc.UpdateFolderAsync("web", "/mnt/c", Folder("docs", "2026", target: "/mnt/b"))); // taken
        await Assert.ThrowsAsync<OperationException>(() => _svc.UpdateFolderAsync("web", "/mnt/zzz", Folder("docs", "2026", target: "/mnt/z")));
        Assert.Equal(before, ConfigText());
    }

    [Fact]
    public async Task The_same_folder_can_appear_twice_at_two_places()
    {
        Managed("web");
        Share("photos");
        await _svc.AddFolderAsync("web", Folder("photos", target: "/mnt/a"));
        await _svc.AddFolderAsync("web", Folder("photos", target: "/mnt/b", readOnly: true));

        await _svc.RemoveFolderAsync("web", "/mnt/a");
        Assert.Equal("/mnt/b", Assert.Single(await _svc.FoldersAsync("web")).Target);
        Assert.DoesNotContain(" mnt/a ", ConfigText());
    }

    [Fact]
    public async Task A_folder_of_a_mounted_drive_can_be_added()
    {
        Managed("web");
        var disk = _dir + "/mnt/disk1";
        Directory.CreateDirectory(disk + "/media");
        MountedAre((disk, "btrfs"));

        await _svc.AddFolderAsync("web", Folder(disk, "media"));

        Assert.Contains($"lxc.mount.entry = {disk}/media mnt/data none bind,", ConfigText());
        Assert.Null(Assert.Single(await _svc.FoldersAsync("web")).Problem);
    }

    [Fact]
    public async Task Remote_storage_and_other_folders_of_the_NAS_are_refused()
    {
        Managed("web");
        _cfg["Remote:MountRoot"] = _dir + "/remote";
        Directory.CreateDirectory(_dir + "/remote/other");
        MountedAre((_dir + "/remote/other", "ext4"));

        await Assert.ThrowsAsync<OperationException>(() => _svc.AddFolderAsync("web", Folder(_dir + "/remote/other")));
        await Assert.ThrowsAsync<OperationException>(() => _svc.AddFolderAsync("web", Folder("/etc")));
        Assert.DoesNotContain("lxc.mount.entry", ConfigText());
    }

    [Theory]
    [InlineData("shortcut")]
    [InlineData("shortcut/inside")]
    public async Task A_link_anywhere_in_the_path_is_refused(string relative)
    {
        Managed("web");
        var share = Share("photos");
        Directory.CreateDirectory(_dir + "/secret/inside");
        Directory.CreateSymbolicLink(share + "/shortcut", _dir + "/secret");

        await Assert.ThrowsAsync<OperationException>(() => _svc.AddFolderAsync("web", Folder("photos", relative)));
        Assert.DoesNotContain("lxc.mount.entry", ConfigText());
    }

    [Fact]
    public async Task A_folder_replaced_by_a_link_blocks_the_start()
    {
        Managed("web");
        var path = Share("photos") + "/inbox";
        Directory.CreateDirectory(path);
        await _svc.AddFolderAsync("web", Folder("photos", "inbox"));

        Directory.Delete(path);
        Directory.CreateDirectory(_dir + "/secret");
        Directory.CreateSymbolicLink(path, _dir + "/secret");

        await Assert.ThrowsAsync<OperationException>(() => _svc.ActionAsync("web", "start"));
        Assert.DoesNotContain(_run.Calls, c => c.File == "systemctl" && c.Args[0] == "start");
    }

    string RefusalPath => _dir + "/run/web.refused";

    [Fact]
    public async Task The_check_at_every_start_is_asked_for_while_the_container_has_folders()
    {
        Managed("web");
        Share("photos");
        await _svc.AddFolderAsync("web", Folder("photos", target: "/mnt/a"));
        await _svc.AddFolderAsync("web", Folder("photos", target: "/mnt/b"));
        Assert.Single(File.ReadAllLines(LxcPath + "/web/config"), l => l == "lxc.hook.pre-start = /opt/Nas.Agent lxc-check pre-start");
        Assert.Single(File.ReadAllLines(LxcPath + "/web/config"), l => l == "lxc.hook.start-host = /opt/Nas.Agent lxc-check start-host");

        await _svc.RemoveFolderAsync("web", "/mnt/a");
        Assert.Contains("lxc.hook.start-host", ConfigText());
        await _svc.RemoveFolderAsync("web", "/mnt/b");
        Assert.DoesNotContain("lxc.hook", ConfigText());
    }

    [Fact]
    public async Task A_folder_that_would_hide_another_one_is_refused()
    {
        Managed("web");
        Share("photos");
        await _svc.AddFolderAsync("web", Folder("photos", target: "/mnt/data/inside"));
        await Assert.ThrowsAsync<OperationException>(() => _svc.AddFolderAsync("web", Folder("photos", target: "/mnt/data")));
        await _svc.AddFolderAsync("web", Folder("photos", target: "/mnt/data2"));
    }

    [Fact]
    public async Task The_check_before_the_mounts_refuses_a_changed_folder_and_keeps_the_reason()
    {
        Managed("web");
        var path = Share("photos") + "/inbox";
        Directory.CreateDirectory(path);
        await _svc.AddFolderAsync("web", Folder("photos", "inbox"));
        Assert.True(await _svc.CheckStartAsync("web", LxcService.BeforeMounts, null));

        Directory.Delete(path);
        Assert.False(await _svc.CheckStartAsync("web", LxcService.BeforeMounts, null));
        Assert.Contains(path, File.ReadAllText(RefusalPath));
        Assert.Contains(_run.Calls, c => c.File == "logger" && c.Args[^1].Contains(path));

        Directory.CreateDirectory(path);
        Assert.True(await _svc.CheckStartAsync("web", LxcService.BeforeMounts, null));
        Assert.False(File.Exists(RefusalPath));
    }

    [Fact]
    public async Task The_check_after_the_mounts_compares_what_the_container_sees()
    {
        if (!OperatingSystem.IsLinux()) return;
        Managed("web");
        var path = Share("photos");
        // This process stands for the container: it sees the expected folder at its own path only.
        await _svc.AddFolderAsync("web", Folder("photos", target: path));
        Assert.True(await _svc.CheckStartAsync("web", LxcService.AfterMounts, Environment.ProcessId));

        await _svc.RemoveFolderAsync("web", path);
        Directory.CreateDirectory(_dir + "/elsewhere");
        await _svc.AddFolderAsync("web", Folder("photos", target: _dir + "/elsewhere"));
        Assert.True(await _svc.CheckStartAsync("web", LxcService.BeforeMounts, null));
        Assert.False(await _svc.CheckStartAsync("web", LxcService.AfterMounts, Environment.ProcessId));
        Assert.Contains(path, File.ReadAllText(RefusalPath));
    }

    [Theory]
    [InlineData("web", "start-host", null)]
    [InlineData("web", "unknown", 1)]
    [InlineData("missing", "pre-start", null)]
    [InlineData("../web", "pre-start", null)]
    public async Task A_check_that_cannot_be_made_refuses_the_start(string name, string phase, int? pid)
    {
        Managed("web");
        Assert.False(await _svc.CheckStartAsync(name, phase, pid));
    }

    [Fact]
    public async Task A_start_refused_by_the_check_tells_why()
    {
        Managed("web");
        _run.Handler = c =>
        {
            if (c.File == "systemctl" && c.Args[0] == "start")
            {
                Directory.CreateDirectory(_dir + "/run");
                File.WriteAllText(RefusalPath, "the reason");
            }
            return Handle(c);
        };
        var e = await Assert.ThrowsAsync<OperationException>(() => _svc.ActionAsync("web", "start"));
        Assert.Equal("the reason", e.Message);

        // An old reason is not given for a later failure.
        _run.Handler = Handle;
        e = await Assert.ThrowsAsync<OperationException>(() => _svc.ActionAsync("web", "start"));
        Assert.NotEqual("the reason", e.Message);
    }

    [Theory]
    [InlineData("../etc", "/mnt/data")]
    [InlineData("/etc", "/mnt/data")]
    [InlineData("a//b", "/mnt/data")]
    [InlineData("missing", "/mnt/data")]
    [InlineData("", "mnt/data")]
    [InlineData("", "/")]
    [InlineData("", "/mnt/../etc")]
    [InlineData("", "/proc/x")]
    [InlineData("", "/mnt/a|b")]
    public async Task An_invalid_folder_or_path_in_the_container_is_refused(string path, string target)
    {
        Managed("web");
        Share("photos");
        await Assert.ThrowsAsync<OperationException>(() => _svc.AddFolderAsync("web", Folder("photos", path, target)));
        Assert.DoesNotContain("lxc.mount.entry", ConfigText());
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("../etc")]
    [InlineData("a b")]
    [InlineData("")]
    public async Task Only_an_existing_share_can_be_named(string share)
    {
        Managed("web");
        await Assert.ThrowsAsync<OperationException>(() => _svc.AddFolderAsync("web", Folder(share)));
        Assert.DoesNotContain("lxc.mount.entry", ConfigText());
    }

    [Fact]
    public async Task Folders_cannot_change_while_the_container_runs_or_on_containers_made_elsewhere()
    {
        Share("photos");
        Existing("other");
        await Assert.ThrowsAsync<OperationException>(() => _svc.AddFolderAsync("other", Folder("photos")));
        Managed("web");
        _state = "RUNNING";
        await Assert.ThrowsAsync<OperationException>(() => _svc.AddFolderAsync("web", Folder("photos")));
        Assert.DoesNotContain("lxc.mount.entry", ConfigText());
    }

    [Theory]
    [InlineData("exfat")]
    [InlineData("fuseblk")]
    [InlineData("nfs4")]
    public async Task A_folder_on_another_file_system_is_refused(string fileSystem)
    {
        Managed("web");
        Share("usb", fileSystem);
        await Assert.ThrowsAsync<OperationException>(() => _svc.AddFolderAsync("web", Folder("usb")));
    }

    [Fact]
    public async Task A_mount_made_by_hand_is_not_covered_by_ours()
    {
        Managed("web", "lxc.mount.entry = /somewhere mnt/data none bind 0 0");
        Share("photos");
        await Assert.ThrowsAsync<OperationException>(() => _svc.AddFolderAsync("web", Folder("photos")));
    }

    [Fact]
    public async Task A_container_does_not_start_when_the_disk_of_a_folder_is_not_mounted()
    {
        Managed("web");
        var path = Share("photos");
        await _svc.AddFolderAsync("web", Folder("photos"));
        MountedAre(); // the empty folder is still there, on the system disk

        await Assert.ThrowsAsync<OperationException>(() => _svc.ActionAsync("web", "start"));
        Assert.DoesNotContain(_run.Calls, c => c.File == "systemctl" && c.Args[0] == "start");
        Assert.NotNull(Assert.Single(await _svc.FoldersAsync("web")).Problem);

        MountedAre((path, "ext4"));
        Assert.Null(Assert.Single(await _svc.FoldersAsync("web")).Problem);
    }

    [Fact]
    public async Task A_share_that_moved_or_disappeared_blocks_the_start_but_the_folder_can_be_removed()
    {
        Managed("web");
        Share("photos");
        await _svc.AddFolderAsync("web", Folder("photos"));

        var elsewhere = _dir + "/shares/elsewhere";
        Directory.CreateDirectory(elsewhere);
        _shares["photos"] = elsewhere;
        await Assert.ThrowsAsync<OperationException>(() => _svc.ActionAsync("web", "start"));
        _shares.Clear();
        await Assert.ThrowsAsync<OperationException>(() => _svc.ActionAsync("web", "start"));

        await _svc.RemoveFolderAsync("web", "/mnt/data");
        Assert.Empty(await _svc.FoldersAsync("web"));
    }

    [Fact]
    public async Task Changing_folders_updates_what_the_start_at_boot_waits_for()
    {
        Managed("web");
        var path = Share("photos");
        _unitEnabled = true;
        await _svc.AddFolderAsync("web", Folder("photos"));
        Assert.Contains(path, File.ReadAllText(DropInOf("web")));
        await _svc.RemoveFolderAsync("web", "/mnt/data");
        Assert.DoesNotContain(path, File.ReadAllText(DropInOf("web")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_an_unprivileged_container_gets_an_ID_mapped_mount(bool privileged)
    {
        Managed("web", privileged ? [] : ["lxc.idmap = u 0 1000000 65536", "lxc.idmap = g 0 1000000 65536"]);
        Share("photos");
        await _svc.AddFolderAsync("web", Folder("photos"));
        Assert.Equal(!privileged, ConfigText().Contains("idmap=container"));
    }

    string LxcPath => _dir + "/lxc";
    string SubUid => _dir + "/subuid";
    string SubGid => _dir + "/subgid";

    public LxcServiceTests()
    {
        Directory.CreateDirectory(_dir + "/net/br0/bridge");
        Directory.CreateDirectory(_dir + "/net/lxcbr0/bridge");
        Directory.CreateDirectory(_dir + "/mnt/disk1");
        Directory.CreateDirectory(LxcPath);
        _cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Platform:Architecture"] = "X64",
            ["Lxc:Path"] = LxcPath,
            ["Lxc:DefaultConf"] = _dir + "/default.conf",
            ["Lxc:SubUid"] = SubUid,
            ["Lxc:SubGid"] = SubGid,
            ["Lxc:UnitDir"] = _dir + "/units",
            ["Lxc:CacheDir"] = _dir + "/image-cache",
            ["Lxc:SystemCacheDir"] = _dir + "/system-cache",
            ["Lxc:RunDir"] = _dir + "/run",
            ["Lxc:CheckCommand"] = "/opt/Nas.Agent lxc-check",
            ["Backup:MountInfo"] = _dir + "/mountinfo",
            ["Vm:NetDir"] = _dir + "/net",
            ["Backup:Roots:0"] = _dir + "/mnt",
            ["Backup:RequireMountPoint"] = "false",
        }).Build();
        _run.Handler = Handle;
        var users = new UserService(_run);
        var acl = new AclService(_run, users, new GroupService(_run, users), _cfg);
        var backup = new BackupService(_run, acl, _cfg, NullLogger<BackupService>.Instance, new StubLifetime());
        _svc = new LxcService(_run, new VmService(_run, acl, backup, _cfg), backup, new FakeLxcImageSource(), _cfg, acl, _archiver);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    CommandResult Handle(FakeRunner.Call c)
    {
        switch (c.File)
        {
            case "testparm":
                var section = c.Args.First(a => a.StartsWith("--section-name=", StringComparison.Ordinal))["--section-name=".Length..];
                return _shares.TryGetValue(section, out var path) ? new(0, path + "\n", "") : new(1, "", "unknown section");
            case "lxc-ls": return new(0, c.Args[0] == "--version" ? "6.0.4\n" : string.Concat(_containers.Select(n => n + "\n")), "");
            case "lxc-info": return new(0, c.Args.Contains("-sH") ? _state + "\n" : "10.0.3.5\n", "");
            case "ovs-vsctl": return new(1, "", "");
            case "lxc-cgroup": return new(0, c.Args[^1] switch { "cpu.stat" => "usage_usec 4200\n", "memory.current" => "5000\n", _ => "inactive_file 1000\n" }, "");
            case "sh" when c.Args.Contains("lxc-create") && c.Args.Contains("-P"):
                var download = c.Args.ToList();
                _createdConfig = File.ReadAllText(download[download.IndexOf("-f") + 1]);
                if (_createFails) return new(1, "", "download failed");
                var staging = download.First(a => a.StartsWith("LXC_CACHE_PATH=", StringComparison.Ordinal))["LXC_CACHE_PATH=".Length..];
                Copy(staging, download[download.IndexOf("-d") + 1], download[download.IndexOf("-r") + 1], "20261120_00:00");
                return new(0, "", "");
            case "sh" when c.Args.Contains("lxc-create"):
                var args = c.Args.ToList();
                _createdConfig = File.ReadAllText(args[args.IndexOf("-f") + 1]);
                if (_createFails) return new(1, "", "download failed");
                var name = args[args.IndexOf("-n") + 1];
                Directory.CreateDirectory(LxcPath + "/" + name);
                File.WriteAllText(LxcPath + "/" + name + "/config", _createdConfig);
                _containers.Add(name);
                return new(0, "", "");
            case "zfs" when c.Args[0] == "list" && c.Args.Contains("snapshot"): return new(0, _snapshotList, "");
            case "zfs" when c.Args[0] == "list" && c.Args.Contains("filesystem,volume"):
                return _datasetListError is { } error ? new(1, "", error) : new(0, _datasetList, "");
            case "zfs" when c.Args[0] == "list": return new(1, "", "dataset does not exist");
            case "zfs" when c.Args.Contains("refquota"): return new(0, _quota + "\n", "");
            case "zfs" when c.Args[0] == "get": return new(0, _dir + "/pool/" + c.Args[^1] + "\n", "");
            case "zfs" when c.Args[0] == "set": return _quotaFails ? new(1, "", "size is less than current used") : new(0, "", "");
            case "systemctl" when c.Args[0] == "is-enabled": return _unitEnabled ? new(0, "enabled\n", "") : new(1, "disabled\n", "");
            default: return new(0, "", "");
        }
    }

    string SystemCache => _dir + "/system-cache";
    string OwnCache => _dir + "/image-cache";

    static string Copy(string cache, string distribution, string release, string build = "20261117_13:00")
    {
        var folder = $"{cache}/download/{distribution}/{release}/amd64/default";
        Directory.CreateDirectory(folder);
        File.WriteAllText(folder + "/rootfs.tar.xz", "1234567890");
        File.WriteAllText(folder + "/build_id", build + "\n");
        File.WriteAllText(folder + "/expiry", "1797571632\n");
        return folder;
    }

    [Fact]
    public void The_images_of_both_caches_are_listed()
    {
        Copy(SystemCache, "debian", "trixie");
        var own = Copy(OwnCache, "debian", "trixie", "not a date");
        File.Delete(own + "/expiry");
        Directory.CreateDirectory(OwnCache + "/download/ubuntu/noble/amd64/default"); // without its files: not an image

        var images = _svc.CachedImages();

        Assert.Equal([false, true], images.Select(i => i.Privileged));
        Assert.All(images, i => Assert.Equal(("debian", "trixie"), (i.Distribution, i.Release)));
        Assert.Null(images[0].Build);
        Assert.Null(images[0].Expires);
        Assert.Equal("20261117_13:00", images[1].Build);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797571632), images[1].Expires);
        Assert.True(images[1].SizeBytes > 10);
    }

    [Fact]
    public void A_link_in_a_cache_is_not_followed()
    {
        if (OperatingSystem.IsWindows()) return;
        Copy(_dir + "/elsewhere", "debian", "trixie");
        Directory.CreateDirectory(OwnCache + "/download");
        Directory.CreateSymbolicLink(OwnCache + "/download/debian", _dir + "/elsewhere/download/debian");

        Assert.Empty(_svc.CachedImages());
    }

    [Fact]
    public async Task Deleting_an_image_leaves_the_others()
    {
        Copy(OwnCache, "debian", "trixie");
        Copy(OwnCache, "debian", "bookworm");
        Copy(SystemCache, "debian", "trixie");

        await _svc.DeleteImageAsync("debian", "trixie", privileged: false);

        Assert.False(Directory.Exists(OwnCache + "/download/debian/trixie"));
        Assert.True(Directory.Exists(OwnCache + "/download/debian/bookworm"));
        Assert.True(Directory.Exists(SystemCache + "/download/debian/trixie"));
        await Assert.ThrowsAsync<OperationException>(() => _svc.DeleteImageAsync("debian", "trixie", false));
        await Assert.ThrowsAsync<OperationException>(() => _svc.DeleteImageAsync("..", "trixie", false));
        await Assert.ThrowsAsync<OperationException>(() => _svc.DeleteImageAsync("debian", "..", false));

        await _svc.DeleteAllImagesAsync();
        Assert.Empty(_svc.CachedImages());
        Assert.True(Directory.Exists(OwnCache));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_download_replaces_the_copy_and_leaves_no_container(bool privileged)
    {
        var cache = privileged ? SystemCache : OwnCache;
        Copy(cache, "debian", "trixie");

        await _svc.DownloadImageAsync(new("debian", "trixie", privileged));

        var image = Assert.Single(_svc.CachedImages());
        Assert.Equal(("20261120_00:00", privileged), (image.Build, image.Privileged));
        Assert.False(Directory.Exists(cache + "/.ursanas-download"));
        var commands = Commands("lxc-destroy", "chown", "sh").ToList();
        Assert.Contains(commands, x => x.StartsWith("sh ") && x.Contains("LXC_CACHE_PATH=" + cache + "/.ursanas-download/cache lxc-create -P "));
        Assert.Contains(commands, x => x.StartsWith("lxc-destroy -P " + cache + "/.ursanas-download/lxc -n ursanas-image"));
        Assert.Equal(privileged, !commands.Any(x => x.StartsWith("chown ")));
        Assert.Equal(privileged, !_createdConfig.Contains("lxc.idmap"));
    }

    [Fact]
    public async Task A_failed_download_keeps_the_copy_the_NAS_has()
    {
        Copy(OwnCache, "debian", "trixie");
        _createFails = true;

        await Assert.ThrowsAsync<OperationException>(() => _svc.DownloadImageAsync(new("debian", "trixie", false)));

        Assert.Equal("20261117_13:00", Assert.Single(_svc.CachedImages()).Build);
        Assert.False(Directory.Exists(OwnCache + "/.ursanas-download"));
    }

    void Existing(string name, params string[] config)
    {
        _containers.Add(name);
        Directory.CreateDirectory(LxcPath + "/" + name);
        File.WriteAllLines(LxcPath + "/" + name + "/config", config);
    }

    /// <summary>The commands run, one line each, without the read-only ones.</summary>
    IEnumerable<string> Commands(params string[] files) =>
        _run.Calls.Where(c => files.Contains(c.File)).Select(c => c.File + " " + string.Join(' ', c.Args));

    [Fact]
    public async Task On_arm64_containers_are_unsupported_and_nothing_is_run()
    {
        _cfg["Platform:Architecture"] = "Arm64";
        Assert.Equal(LxcHostState.Unsupported, (await _svc.StatusAsync()).State);
        await Assert.ThrowsAsync<OperationException>(() => _svc.CreateAsync(new("web", "debian", "trixie")));
        Assert.Empty(_run.Calls);
    }

    [Fact]
    public async Task The_list_gives_the_network_and_the_addresses_of_running_containers()
    {
        Existing("web", "lxc.idmap = u 0 1000000 65536", "lxc.net.0.link = lxcbr0", "lxc.rootfs.path = dir:/x/rootfs");
        _state = "RUNNING";
        var c = Assert.Single(await _svc.ListAsync());
        Assert.Equal(("web", "running", false, "", "/x/rootfs"), (c.Name, c.State, c.Privileged, c.Bridge, c.RootFs));
        Assert.Equal(["10.0.3.5"], c.Addresses);
    }

    [Fact]
    public async Task The_list_tells_the_distribution_and_the_start_at_boot()
    {
        var rootfs = _dir + "/roots/web";
        Directory.CreateDirectory(rootfs + "/etc");
        File.WriteAllText(rootfs + "/etc/os-release", "ID=ubuntu\nVERSION_CODENAME=noble\n");
        Existing("web", "lxc.rootfs.path = dir:" + rootfs);

        var c = Assert.Single(await _svc.ListAsync());
        Assert.Equal((OperatingSystem.IsLinux() ? "ubuntu noble" : null, false), (c.Distribution, c.Autostart));
        _unitEnabled = true;
        Assert.True(Assert.Single(await _svc.ListAsync()).Autostart);
    }

    [Fact]
    public async Task Only_running_containers_report_what_they_use()
    {
        Existing("web");
        Assert.Empty(await _svc.StatsAsync());
        Assert.DoesNotContain(_run.Calls, c => c.File == "lxc-cgroup");

        _state = "RUNNING";
        var s = Assert.Single(await _svc.StatsAsync());
        Assert.Equal(("web", 4200L, 4000L), (s.Name, s.CpuMicroseconds, s.MemoryBytes)); // without the file cache
    }

    [Fact]
    public async Task A_container_on_the_system_disk_uses_the_private_network_and_reserves_the_id_range()
    {
        await _svc.CreateAsync(new("web", "debian", "trixie"));

        var create = Assert.Single(_run.Calls, c => c.File == "sh");
        Assert.Equal(["-c", "umask 022 && exec \"$@\"", "sh", "env", "LXC_CACHE_PATH=" + _dir + "/image-cache", "lxc-create", "-n", "web", "-f"],
            create.Args.Take(9));
        // The unprivileged download runs as the container's root, which must own the cache it writes to.
        Assert.True(Directory.Exists(_dir + "/image-cache"));
        Assert.Contains("chmod 0755 " + _dir + "/image-cache", Commands("chmod"));
        Assert.Contains("chown 1000000:1000000 " + _dir + "/image-cache", Commands("chown"));
        Assert.Equal(["-t", "download", "--", "-d", "debian", "-r", "trixie", "-a", "amd64"], create.Args.TakeLast(9));
        Assert.DoesNotContain("-B", create.Args);
        Assert.Contains("lxc.net.0.link = lxcbr0", _createdConfig);
        Assert.Contains("lxc.idmap = u 0 1000000 65536", _createdConfig);
        Assert.Equal("root:1000000:65536\n", File.ReadAllText(SubUid));
        Assert.Equal("root:1000000:65536\n", File.ReadAllText(SubGid));
    }

    [Fact]
    public async Task A_privileged_container_on_a_bridge_leaves_the_id_files_alone()
    {
        await _svc.CreateAsync(new("web", "debian", "trixie", Privileged: true, Bridge: "br0"));
        Assert.Contains("lxc.net.0.link = br0", _createdConfig);
        Assert.DoesNotContain("lxc.idmap", _createdConfig);
        Assert.False(File.Exists(SubUid));
        // A privileged container keeps the system cache.
        var args = Assert.Single(_run.Calls, c => c.File == "sh").Args;
        Assert.DoesNotContain(args, a => a.StartsWith("LXC_CACHE_PATH=", StringComparison.Ordinal));
        Assert.Equal("lxc-create", args[3]);
        Assert.False(Directory.Exists(_dir + "/image-cache"));
    }

    [Fact]
    public async Task An_unknown_bridge_or_an_existing_name_is_refused_before_anything_is_created()
    {
        await Assert.ThrowsAsync<OperationException>(() => _svc.CreateAsync(new("web", "debian", "trixie", Bridge: "br9")));
        Existing("db");
        await Assert.ThrowsAsync<OperationException>(() => _svc.CreateAsync(new("db", "debian", "trixie")));
        Assert.DoesNotContain(_run.Calls, c => c.File is "sh" or "zfs" or "lxc-destroy");
    }

    [Fact]
    public async Task A_container_in_a_pool_gets_its_own_dataset()
    {
        await _svc.CreateAsync(new("web", "debian", "trixie", Pool: "tank"));

        var rootfs = _dir + "/pool/tank/ursanas-lxc/web/rootfs";
        var shell = Commands("sh").ToList();
        Assert.EndsWith("zfs create tank/ursanas-lxc", shell[0]);
        Assert.EndsWith("zfs create -o acltype=posixacl -o xattr=sa tank/ursanas-lxc/web", shell[1]);
        Assert.Contains("-B dir --dir=" + rootfs, shell[2]);
        Assert.Contains("chown 1000000:1000000 " + rootfs, Commands("chown"));
        Assert.True(Directory.Exists(rootfs));
        Assert.Contains("# ursanas.dataset = tank/ursanas-lxc/web", File.ReadAllText(LxcPath + "/web/config"));
    }

    [Fact]
    public async Task A_failed_creation_in_a_pool_removes_only_what_it_made()
    {
        _createFails = true;
        var e = await Assert.ThrowsAsync<OperationException>(() => _svc.CreateAsync(new("web", "debian", "trixie", Pool: "tank")));
        Assert.Contains("download failed", e.Message);
        Assert.Equal(["lxc-destroy -n web", "zfs destroy tank/ursanas-lxc/web"],
            Commands("lxc-destroy", "zfs").Where(c => c.Contains("destroy")));
    }

    [Fact]
    public async Task A_container_in_a_chosen_folder_gets_a_folder_named_after_it_which_a_failure_removes()
    {
        var parent = _dir + "/mnt/disk1/containers";
        Directory.CreateDirectory(parent);
        await _svc.CreateAsync(new("web", "debian", "trixie", StorageDir: parent));
        Assert.Contains("--dir=" + parent + "/web/rootfs", Commands("sh").Single());

        _createFails = true;
        await Assert.ThrowsAsync<OperationException>(() => _svc.CreateAsync(new("db", "debian", "trixie", StorageDir: parent)));
        Assert.False(Directory.Exists(parent + "/db"));
        Assert.True(Directory.Exists(parent + "/web"));
    }

    [Fact]
    public async Task On_a_volume_the_container_goes_in_its_ursanas_lxc_folder_not_at_its_root()
    {
        var volume = _dir + "/mnt/disk1";
        Directory.CreateDirectory(volume);
        await _svc.CreateAsync(new("web", "debian", "trixie", StorageDir: volume + "/ursanas-lxc"));
        Assert.Contains("--dir=" + volume + "/ursanas-lxc/web/rootfs", Commands("sh").Single());
        Assert.False(Directory.Exists(volume + "/web"));
    }

    [Fact]
    public async Task A_folder_outside_the_shares_and_the_disks_is_refused()
        => await Assert.ThrowsAsync<OperationException>(() => _svc.CreateAsync(new("web", "debian", "trixie", StorageDir: "/etc")));

    [Fact]
    public async Task An_existing_folder_is_never_taken_over()
    {
        var folder = _dir + "/mnt/disk1/web";
        Directory.CreateDirectory(folder);
        await Assert.ThrowsAsync<OperationException>(() => _svc.CreateAsync(new("web", "debian", "trixie", StorageDir: _dir + "/mnt/disk1")));
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public void The_id_range_is_reserved_once_and_never_over_another_account()
    {
        File.WriteAllText(SubUid, "admin:100000:65536");
        _svc.ReserveIdRange();
        _svc.ReserveIdRange();
        Assert.Equal("admin:100000:65536\nroot:1000000:65536\n", File.ReadAllText(SubUid));

        File.WriteAllText(SubGid, "other:1000100:10\n");
        var e = Assert.Throws<OperationException>(() => _svc.ReserveIdRange());
        Assert.Contains("other", e.Message);
        Assert.Equal("other:1000100:10\n", File.ReadAllText(SubGid));
    }

    [Fact]
    public async Task A_running_container_cannot_be_deleted()
    {
        Existing("web");
        _state = "RUNNING";
        await Assert.ThrowsAsync<OperationException>(() => _svc.ActionAsync("web", "remove"));
        Assert.DoesNotContain(_run.Calls, c => c.File is "lxc-destroy" or "zfs");
    }

    [Fact]
    public async Task Deleting_a_container_destroys_its_own_dataset_without_recursion()
    {
        Existing("web", "lxc.rootfs.path = dir:/tank/ursanas-lxc/web/rootfs", "# ursanas.dataset = tank/ursanas-lxc/web");
        await _svc.ActionAsync("web", "remove");
        Assert.Equal(["lxc-destroy -n web", "zfs destroy tank/ursanas-lxc/web"], Changes("lxc-destroy", "zfs"));
    }

    // ---- Snapshots

    const string Dataset = "tank/ursanas-lxc/web";

    void InDataset() => Existing("web", "lxc.rootfs.path = dir:/tank/ursanas-lxc/web/rootfs", "# ursanas.dataset = " + Dataset);

    static string Snapshot(string name, long created, int holds = 0, string clones = "-") =>
        $"{Dataset}@{name}\t4096\t{created}\t{holds}\t{clones}\n";

    /// <summary>The commands run, without the ones that only read.</summary>
    IEnumerable<string> Changes(params string[] files) =>
        Commands(files).Where(c => !c.StartsWith("zfs list ", StringComparison.Ordinal) && !c.StartsWith("zfs get ", StringComparison.Ordinal));

    [Fact]
    public void Snapshots_of_the_dataset_alone_are_read()
    {
        var list = LxcParser.Snapshots(Snapshot("a", 100) + Snapshot("b", 200, holds: 1) + Snapshot("c", 300, clones: "tank/copy")
            + Snapshot("d", 400, clones: "") + "tank/ursanas-lxc/web/child@x\t1\t1\t0\t-\n", Dataset);
        Assert.Equal(["a", "b", "c", "d"], list.Select(s => s.Name));
        Assert.Equal([false, true, false, false], list.Select(s => s.Held));
        Assert.Equal([false, false, true, false], list.Select(s => s.Cloned));
        Assert.Equal((4096L, DateTimeOffset.FromUnixTimeSeconds(100)), (list[0].UsedBytes, list[0].Created));
    }

    [Fact]
    public async Task A_container_outside_zfs_has_no_snapshots()
    {
        Existing("web");
        Assert.Empty(await _svc.SnapshotsAsync("web"));
        await Assert.ThrowsAsync<OperationException>(() => _svc.CreateSnapshotAsync("web", "before"));
        Assert.DoesNotContain(_run.Calls, c => c.File == "zfs");
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("a@b")]
    [InlineData("a%b")]
    [InlineData("a,b")]
    [InlineData("-r")]
    public async Task A_snapshot_name_cannot_name_something_else(string snapshot)
    {
        InDataset();
        await Assert.ThrowsAsync<OperationException>(() => _svc.CreateSnapshotAsync("web", snapshot));
        await Assert.ThrowsAsync<OperationException>(() => _svc.DeleteSnapshotAsync("web", snapshot));
        await Assert.ThrowsAsync<OperationException>(() => _svc.RestoreSnapshotAsync("web", snapshot, []));
        Assert.Empty(_run.Calls);
    }

    [Fact]
    public async Task A_snapshot_can_be_taken_while_the_container_runs()
    {
        InDataset();
        _state = "RUNNING";
        await _svc.CreateSnapshotAsync("web", "before");
        Assert.Equal(["zfs snapshot " + Dataset + "@before"], Changes("zfs"));
    }

    [Fact]
    public async Task Restoring_needs_a_stopped_container()
    {
        InDataset();
        _snapshotList = Snapshot("a", 100);
        _state = "RUNNING";
        await Assert.ThrowsAsync<OperationException>(() => _svc.RestoreSnapshotAsync("web", "a", []));
        Assert.Empty(Changes("zfs"));
    }

    [Fact]
    public async Task Restoring_the_latest_snapshot_destroys_nothing_else()
    {
        InDataset();
        _snapshotList = Snapshot("a", 100) + Snapshot("b", 200);
        await _svc.RestoreSnapshotAsync("web", "b", []);
        Assert.Equal(["zfs rollback " + Dataset + "@b"], Changes("zfs"));
    }

    [Fact]
    public async Task Restoring_an_older_snapshot_needs_the_list_of_what_is_lost()
    {
        InDataset();
        _snapshotList = Snapshot("a", 100) + Snapshot("b", 200) + Snapshot("c", 300);
        // "c" appeared after the user was asked.
        await Assert.ThrowsAsync<OperationException>(() => _svc.RestoreSnapshotAsync("web", "a", ["b"]));
        Assert.Empty(Changes("zfs"));

        await _svc.RestoreSnapshotAsync("web", "a", ["c", "b"]);
        Assert.Equal(["zfs rollback -r " + Dataset + "@a"], Changes("zfs"));
    }

    [Theory]
    [InlineData(1, "-")]
    [InlineData(0, "tank/copy")]
    public async Task A_held_or_cloned_snapshot_is_never_destroyed(int holds, string clones)
    {
        InDataset();
        _snapshotList = Snapshot("a", 100) + Snapshot("b", 200, holds, clones);
        await Assert.ThrowsAsync<OperationException>(() => _svc.DeleteSnapshotAsync("web", "b"));
        await Assert.ThrowsAsync<OperationException>(() => _svc.RestoreSnapshotAsync("web", "a", ["b"]));
        await Assert.ThrowsAsync<OperationException>(() => _svc.ActionAsync("web", "remove"));
        Assert.Empty(Changes("lxc-destroy", "zfs"));
    }

    [Fact]
    public async Task Only_a_listed_snapshot_is_deleted()
    {
        InDataset();
        _snapshotList = Snapshot("a", 100);
        await Assert.ThrowsAsync<OperationException>(() => _svc.DeleteSnapshotAsync("web", "b"));
        await _svc.DeleteSnapshotAsync("web", "a");
        Assert.Equal(["zfs destroy " + Dataset + "@a"], Changes("zfs"));
    }

    [Fact]
    public async Task Deleting_a_container_deletes_its_snapshots_one_by_one()
    {
        InDataset();
        _datasetList = Dataset + "\n";
        _snapshotList = Snapshot("a", 100) + Snapshot("b", 200);
        await _svc.ActionAsync("web", "remove");
        Assert.Equal(["lxc-destroy -n web", "zfs destroy " + Dataset + "@a", "zfs destroy " + Dataset + "@b", "zfs destroy " + Dataset],
            Changes("lxc-destroy", "zfs"));
    }

    [Fact]
    public async Task Nothing_is_erased_when_the_dataset_contains_another_one()
    {
        InDataset();
        _datasetList = Dataset + "\n" + Dataset + "/data\n";
        await Assert.ThrowsAsync<OperationException>(() => _svc.ActionAsync("web", "remove"));
        Assert.Empty(Changes("lxc-destroy", "zfs"));
    }

    [Fact]
    public async Task Nothing_is_erased_when_the_dataset_cannot_be_read()
    {
        InDataset();
        _datasetListError = "pool is suspended";
        await Assert.ThrowsAsync<OperationException>(() => _svc.ActionAsync("web", "remove"));
        Assert.Empty(Changes("lxc-destroy", "zfs"));
    }

    [Fact]
    public async Task A_container_whose_dataset_is_gone_can_still_be_deleted()
    {
        InDataset();
        _datasetListError = "cannot open 'tank/ursanas-lxc/web': dataset does not exist";
        await _svc.ActionAsync("web", "remove");
        Assert.Equal(["lxc-destroy -n web"], Changes("lxc-destroy", "zfs"));
    }

    [Theory]
    [InlineData("tank")]
    [InlineData("tank/ursanas-lxc")]
    [InlineData("tank/ursanas-lxc/db")]
    [InlineData("tank/data/web")]
    public async Task Another_dataset_named_in_the_configuration_is_left_alone(string dataset)
    {
        Existing("web", "# ursanas.dataset = " + dataset);
        await _svc.ActionAsync("web", "remove");
        Assert.DoesNotContain(_run.Calls, c => c.File == "zfs");
    }

    [Fact]
    public async Task Starting_goes_through_the_systemd_unit_and_reports_its_log_on_failure()
    {
        Existing("web");
        var handler = _run.Handler!;
        _run.Handler = c => c.File switch
        {
            "lxc-wait" => new(1, "", "timeout"),
            "journalctl" => new(0, "lxc-start: web: failed to mount\n", ""),
            _ => handler(c),
        };
        var e = await Assert.ThrowsAsync<OperationException>(() => _svc.ActionAsync("web", "start"));
        Assert.Contains("failed to mount", e.Message);
        Assert.Contains("systemctl start lxc@web.service", Commands("systemctl"));
    }

    [Fact]
    public async Task A_shutdown_never_kills_and_unknown_containers_or_actions_are_refused()
    {
        Existing("web");
        await _svc.ActionAsync("web", "shutdown");
        Assert.Contains("lxc-stop -n web -t 60 --nokill", Commands("lxc-stop"));
        await Assert.ThrowsAsync<OperationException>(() => _svc.ActionAsync("db", "stop"));
        await Assert.ThrowsAsync<OperationException>(() => _svc.ActionAsync("web", "destroy"));
        await Assert.ThrowsAsync<OperationException>(() => _svc.ActionAsync("-k", "stop"));
        Assert.Single(Commands("lxc-stop"));
    }

    [Fact]
    public void The_private_lxc_network_is_not_offered_as_a_bridge()
    {
        var users = new UserService(_run);
        var acl = new AclService(_run, users, new GroupService(_run, users), _cfg);
        var vm = new VmService(_run, acl, new BackupService(_run, acl, _cfg, NullLogger<BackupService>.Instance, new StubLifetime()), _cfg);
        Assert.Equal(["br0"], vm.LinuxBridges());
    }

    [Theory]
    [InlineData(true, "DOCKER-USER")]
    [InlineData(false, "FORWARD")]
    public async Task The_firewall_adds_the_missing_rules_in_the_right_chain(bool docker, string chain)
    {
        _run.Handler = c => c.Args[1] switch
        {
            "-S" => new(docker ? 0 : 1, "", ""),
            "-C" => new(c.Args.Contains("-i") ? 0 : 1, "", ""), // the incoming rule is already there
            _ => new(0, "", ""),
        };
        await new LxcFirewall(_run, _cfg, NullLogger<LxcFirewall>.Instance).EnsureAsync();
        Assert.Equal([$"iptables -w -I {chain} -o lxcbr0 -j ACCEPT"], Commands("iptables").Where(c => c.Contains(" -I ")));
    }

    [Fact]
    public async Task The_firewall_is_left_alone_without_the_lxc_network()
    {
        Directory.Delete(_dir + "/net/lxcbr0", true);
        await new LxcFirewall(_run, _cfg, NullLogger<LxcFirewall>.Instance).EnsureAsync();
        Assert.Empty(_run.Calls);
    }

    string ConfigOf(string name) => File.ReadAllText(LxcPath + "/" + name + "/config").Replace("\r\n", "\n");
    string DropInOf(string name) => _dir + "/units/lxc@" + name + ".service.d/ursanas.conf";
    /// <summary>The systemctl commands that change something.</summary>
    IEnumerable<string> UnitCommands() => Commands("systemctl").Where(c => !c.Contains("is-enabled") && !c.Contains("reset-failed"));

    static LxcSettings Settings(bool autostart = false, int? memory = null, int? cpus = null, string? bridge = "", int? size = null) =>
        new(autostart, memory, cpus, bridge, size);

    void Managed(string name, params string[] more) => Existing(name,
        ["# ursanas.managed = true", "lxc.apparmor.profile = generated", "lxc.net.0.link = lxcbr0", "lxc.rootfs.path = dir:/x/rootfs", .. more]);

    [Fact]
    public async Task The_settings_of_a_container_made_elsewhere_are_never_changed()
    {
        Existing("other", "lxc.net.0.link = lxcbr0");
        await Assert.ThrowsAsync<OperationException>(() => _svc.SaveSettingsAsync("other", Settings(autostart: true, memory: 512)));
        Assert.DoesNotContain(_run.Calls, c => c.File is "systemctl" or "zfs");
        Assert.DoesNotContain("memory", ConfigOf("other"));
        Assert.False((await _svc.DetailAsync("other")).Managed);
    }

    [Fact]
    public async Task The_storage_location_is_repointed_to_a_folder_that_holds_the_files()
    {
        Managed("web");
        var rootfs = _dir + "/mnt/butter/ursanas-lxc/web/rootfs";
        await Assert.ThrowsAsync<OperationException>(() => _svc.SaveSettingsAsync("web", Settings() with { RootFs = rootfs })); // not there yet
        Directory.CreateDirectory(rootfs + "/etc");
        await Assert.ThrowsAsync<OperationException>(() => _svc.SaveSettingsAsync("web", Settings() with { RootFs = "/etc" })); // not on a drive
        await _svc.SaveSettingsAsync("web", Settings() with { RootFs = rootfs });
        Assert.Contains("lxc.rootfs.path = dir:" + rootfs + "\n", ConfigOf("web"));
        Assert.Equal(rootfs, (await _svc.DetailAsync("web")).Container.RootFs);
    }

    [Fact]
    public async Task Limits_and_network_are_written_to_a_stopped_container_and_can_be_removed()
    {
        Managed("web", "lxc.net.0.hwaddr = 00:16:3e:aa:bb:cc");
        await _svc.SaveSettingsAsync("web", Settings(memory: 512, cpus: 2, bridge: "br0"));

        var text = ConfigOf("web");
        foreach (var line in new[] { "lxc.apparmor.profile = generated", "lxc.net.0.link = br0", "lxc.net.0.hwaddr = 00:16:3e:aa:bb:cc",
                     "lxc.cgroup2.memory.max = 512M", "lxc.cgroup2.memory.swap.max = 0", "lxc.cgroup2.cpu.max = 200000 100000" })
            Assert.Contains(line + "\n", text);
        Assert.Contains("lxc.net.0.link = lxcbr0", File.ReadAllText(LxcPath + "/web/config.ursanas-bak"));
        var detail = await _svc.DetailAsync("web");
        Assert.Equal(Settings(memory: 512, cpus: 2, bridge: "br0"), detail.Settings);
        Assert.Equal("00:16:3e:aa:bb:cc", detail.Mac);

        await _svc.SaveSettingsAsync("web", Settings());
        Assert.DoesNotContain("lxc.cgroup2", ConfigOf("web"));
        Assert.Contains("lxc.net.0.link = lxcbr0", ConfigOf("web"));
    }

    [Fact]
    public async Task A_running_container_keeps_its_limits_but_its_start_at_boot_can_change()
    {
        Managed("web", "lxc.cgroup2.memory.max = 1G");
        _state = "RUNNING";
        await Assert.ThrowsAsync<OperationException>(() => _svc.SaveSettingsAsync("web", Settings(memory: 512)));
        await Assert.ThrowsAsync<OperationException>(() => _svc.SaveSettingsAsync("web", Settings(memory: 1024, cpus: 1)));
        await Assert.ThrowsAsync<OperationException>(() => _svc.SaveSettingsAsync("web", Settings(memory: 1024, bridge: "br0")));

        var before = ConfigOf("web");
        await _svc.SaveSettingsAsync("web", Settings(autostart: true, memory: 1024));
        Assert.Equal(before, ConfigOf("web")); // an unchanged limit stays as it was written
        Assert.Contains("systemctl enable lxc@web.service", UnitCommands());
    }

    [Fact]
    public async Task An_unknown_bridge_is_refused_and_nothing_changes()
    {
        Managed("web");
        var before = ConfigOf("web");
        await Assert.ThrowsAsync<OperationException>(() => _svc.SaveSettingsAsync("web", Settings(autostart: true, memory: 512, bridge: "br9")));
        Assert.Equal(before, ConfigOf("web"));
        Assert.Empty(UnitCommands());
    }

    [Fact]
    public async Task The_start_at_boot_enables_the_unit_which_waits_for_the_disk_and_the_network()
    {
        Managed("web");
        await _svc.SaveSettingsAsync("web", Settings(autostart: true));
        Assert.Contains("RequiresMountsFor=\"/x/rootfs\"", File.ReadAllText(DropInOf("web")));
        Assert.Equal(["systemctl daemon-reload", "systemctl enable lxc@web.service"], UnitCommands());
        Assert.Contains("chmod 0644 " + DropInOf("web"), Commands("chmod"));

        _unitEnabled = true;
        _run.Calls.Clear();
        await _svc.SaveSettingsAsync("web", Settings());
        Assert.False(File.Exists(DropInOf("web")));
        Assert.Equal(["systemctl disable lxc@web.service", "systemctl daemon-reload"], UnitCommands());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lxcs_own_start_at_boot_is_replaced(bool keep)
    {
        Managed("web", "lxc.start.auto = 1");
        Assert.True((await _svc.DetailAsync("web")).Settings.Autostart);
        await _svc.SaveSettingsAsync("web", Settings(autostart: keep));
        Assert.DoesNotContain("lxc.start.auto", ConfigOf("web"));
        Assert.Equal(keep, UnitCommands().Contains("systemctl enable lxc@web.service"));
    }

    [Fact]
    public async Task A_maximum_size_is_set_on_the_containers_own_dataset_only()
    {
        Managed("web", "# ursanas.dataset = tank/ursanas-lxc/web");
        await _svc.SaveSettingsAsync("web", Settings(size: 10));
        Assert.Contains("zfs set refquota=10G tank/ursanas-lxc/web", Commands("zfs"));

        _quota = (10L << 30).ToString();
        _run.Calls.Clear();
        await _svc.SaveSettingsAsync("web", Settings(size: 10));
        Assert.DoesNotContain(Commands("zfs"), c => c.StartsWith("zfs set"));
        await _svc.SaveSettingsAsync("web", Settings());
        Assert.Contains("zfs set refquota=none tank/ursanas-lxc/web", Commands("zfs"));

        _quota = "0";
        _run.Calls.Clear();
        Managed("db");
        await Assert.ThrowsAsync<OperationException>(() => _svc.SaveSettingsAsync("db", Settings(size: 10)));
        Managed("odd", "# ursanas.dataset = tank/data");
        await Assert.ThrowsAsync<OperationException>(() => _svc.SaveSettingsAsync("odd", Settings(size: 10)));
        Assert.Empty(Commands("zfs"));
    }

    [Fact]
    public async Task A_size_zfs_refuses_leaves_everything_else_unchanged()
    {
        Managed("web", "# ursanas.dataset = tank/ursanas-lxc/web");
        _quotaFails = true;
        var before = ConfigOf("web");
        var e = await Assert.ThrowsAsync<OperationException>(() => _svc.SaveSettingsAsync("web", Settings(autostart: true, memory: 512, size: 1)));
        Assert.Contains("less than current used", e.Message);
        Assert.Equal(before, ConfigOf("web"));
        Assert.Empty(UnitCommands());
    }

    [Fact]
    public async Task Deleting_a_container_removes_its_start_at_boot()
    {
        Managed("web");
        await _svc.SaveSettingsAsync("web", Settings(autostart: true));
        _unitEnabled = true;
        await _svc.ActionAsync("web", "remove");
        Assert.Contains("systemctl disable lxc@web.service", UnitCommands());
        Assert.False(File.Exists(DropInOf("web")));
    }

    [Fact]
    public async Task A_new_container_is_marked_as_created_by_ursanas()
    {
        await _svc.CreateAsync(new("web", "debian", "trixie"));
        Assert.True((await _svc.DetailAsync("web")).Managed);
    }

    [Fact]
    public async Task The_fake_mode_creates_starts_and_deletes_containers()
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["URSANAS_FAKE"] = "1",
            ["Platform:Architecture"] = "X64",
        }).Build();
        var run = new FakeCommandRunner();
        var users = new UserService(run);
        var acl = new AclService(run, users, new GroupService(run, users), cfg);
        var backup = new BackupService(run, acl, cfg, NullLogger<BackupService>.Instance, new StubLifetime());
        var svc = new LxcService(run, new VmService(run, acl, backup, cfg), backup, new FakeLxcImageSource(), cfg, acl, new FakeLxcArchiver());

        Assert.Equal(LxcHostState.Ready, (await svc.StatusAsync()).State);
        Assert.Equal(["test-alpine", "web"], (await svc.ListAsync()).Select(c => c.Name));
        await svc.CreateAsync(new("demo", "debian", "trixie"));
        await svc.SaveSettingsAsync("demo", new(true, 256, 1, "", null));
        var detail = await svc.DetailAsync("demo");
        Assert.True(detail.Managed);
        Assert.Equal(new LxcSettings(true, 256, 1, "", null), detail.Settings);
        await svc.ActionAsync("demo", "start");
        Assert.Equal("running", (await svc.ListAsync()).Single(c => c.Name == "demo").State);
        await svc.ActionAsync("demo", "stop");
        await svc.ActionAsync("demo", "remove");
        Assert.DoesNotContain(await svc.ListAsync(), c => c.Name == "demo");

        await svc.CreateAsync(new("zed", "debian", "trixie", Pool: "tank"));
        await svc.CreateSnapshotAsync("zed", "one");
        await svc.CreateSnapshotAsync("zed", "two");
        await svc.RestoreSnapshotAsync("zed", "one", ["two"]);
        Assert.Equal("one", Assert.Single(await svc.SnapshotsAsync("zed")).Name);
        await svc.DeleteSnapshotAsync("zed", "one");
        Assert.Empty(await svc.SnapshotsAsync("zed"));
        await svc.ActionAsync("zed", "remove");
    }
}

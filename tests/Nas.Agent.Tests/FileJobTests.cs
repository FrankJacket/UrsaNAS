using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nas.Agent.Services;
using Nas.Contracts;

namespace Nas.Agent.Tests;

public class FileJobTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "ursanas-filejob-" + Guid.NewGuid().ToString("N"));
    readonly string _docs, _photos, _usb, _partial;
    readonly FakeRunner _run = new();
    readonly FileJobService _svc;
    readonly Func<FileJobService> _create;
    long _id;

    string Usb => _usb.Replace((char)92, '/');

    public FileJobTests()
    {
        var roots = Path.Combine(_dir, "mnt");
        _usb = Path.Combine(roots, "usb");
        _docs = Path.Combine(_dir, "srv", "docs");
        _photos = Path.Combine(_dir, "srv", "photos");
        _partial = Path.Combine(_dir, "state", "filejob-partial");
        Directory.CreateDirectory(Path.Combine(_docs, "2024"));
        Directory.CreateDirectory(_photos);
        Directory.CreateDirectory(_usb);
        File.WriteAllText(Path.Combine(_docs, "a.txt"), "alpha");
        File.WriteAllText(Path.Combine(_docs, "2024", "b.txt"), "beta");

        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Backup:Roots:0"] = roots.Replace((char)92, '/'),
            ["Backup:RequireMountPoint"] = "false",
            ["Acl:AuthFile"] = Path.Combine(_dir, "acl-auth").Replace((char)92, '/'), // otherwise the test writes under /var/lib/ursanas
            ["FileJobs:PartialFile"] = _partial,
        }).Build();
        _run.Handler = c => c.File switch
        {
            "testparm" when c.Args.Contains("--parameter-name=vfs objects") => new(0, c.Args.Any(a => a.EndsWith("=photos")) ? "\n" : "acl_xattr\n", ""), // photos is an ordinary share
            "testparm" => new(0, (c.Args.Any(a => a.EndsWith("=photos")) ? _photos : _docs) + "\n", ""),
            "pdbedit" => new(0, "User SID:       S-1-5-21-1-2-3-1000\n", ""),
            _ => new(0, "", ""),
        };
        var users = new UserService(_run);
        var acl = new AclService(_run, users, new GroupService(_run, users), cfg);
        var backup = new BackupService(_run, acl, cfg, NullLogger<BackupService>.Instance, new StubLifetime());
        _create = () => new FileJobService(acl, backup, cfg, NullLogger<FileJobService>.Instance, new StubLifetime());
        _svc = _create();
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    FileJobRequest Copy(string from, string path, string parent, string name, bool file = false, string? to = null) =>
        new(++_id, false, from, path, to ?? from, parent, name, file);

    async Task<FileJobStatus> Run(FileJobRequest r)
    {
        await _svc.StartAsync(r);
        await _svc.Completion(r.Id);
        return _svc.Statuses().Single(s => s.Id == r.Id);
    }

    [Fact]
    public async Task Copies_a_folder_from_a_share_to_a_disk_and_keeps_the_original()
    {
        var s = await Run(Copy("docs", "2024", "", "2024", to: Usb));
        Assert.Equal(FileJobState.Completed, s.State);
        Assert.Equal((4L, 4L, 1, 1), (s.BytesDone, s.BytesTotal, s.FilesDone, s.FilesTotal));
        Assert.Equal("beta", File.ReadAllText(Path.Combine(_usb, "2024", "b.txt")));
        Assert.True(File.Exists(Path.Combine(_docs, "2024", "b.txt")));
        Assert.DoesNotContain(_run.Calls, c => c.File == "chgrp"); // a disk has no NAS group and no ACL
        Assert.False(File.Exists(_partial));
    }

    [Fact]
    public async Task Copies_inside_a_disk_and_keeps_the_modification_date()
    {
        var source = Path.Combine(_usb, "root.txt");
        File.WriteAllText(source, "r");
        File.SetLastWriteTimeUtc(source, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        Assert.Equal(FileJobState.Completed, (await Run(Copy(Usb, "root.txt", "", "root - copy.txt", file: true))).State);
        var copy = Path.Combine(_usb, "root - copy.txt");
        Assert.Equal("r", File.ReadAllText(copy));
        Assert.Equal(new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), File.GetLastWriteTimeUtc(copy));
    }

    [Fact]
    public async Task Moves_a_file_from_a_disk_to_a_share_then_gives_it_the_rights_of_the_share()
    {
        File.WriteAllText(Path.Combine(_usb, "photo.jpg"), "pic");
        var s = await Run(new FileJobRequest(1, true, Usb, "photo.jpg", "docs", "2024", "photo.jpg", true));

        Assert.Equal(FileJobState.Completed, s.State);
        Assert.Equal("pic", File.ReadAllText(Path.Combine(_docs, "2024", "photo.jpg")));
        Assert.False(File.Exists(Path.Combine(_usb, "photo.jpg")));
        Assert.Contains(_run.Calls, c => c.File == "chgrp");
        Assert.Contains(_run.Calls, c => c.File == "smbcacls"); // neutral ACL before the destination is inherited
    }

    [Fact]
    public async Task An_ordinary_share_gets_the_unix_rights_without_acl()
    {
        await Run(Copy("docs", "2024", "", "2024", to: "photos"));
        Assert.Equal("beta", File.ReadAllText(Path.Combine(_photos, "2024", "b.txt")));
        Assert.Contains(_run.Calls, c => c.File == "chgrp");
        Assert.DoesNotContain(_run.Calls, c => c.File == "smbcacls");
    }

    [Fact]
    public async Task Creates_a_folder_in_an_ordinary_share_without_samba()
    {
        var acl = new AclService(_run, new UserService(_run), new GroupService(_run, new UserService(_run)), new ConfigurationBuilder().Build());
        await acl.CreateFolderAsync(new CreateFolderRequest("photos", "", "holidays"));
        Assert.True(Directory.Exists(Path.Combine(_photos, "holidays")));
        Assert.Contains(_run.Calls, c => c.File == "chmod");
        Assert.DoesNotContain(_run.Calls, c => c.File == "smbclient");
        await Assert.ThrowsAsync<OperationException>(() => acl.CreateFolderAsync(new CreateFolderRequest("photos", "", "HOLIDAYS")));
    }

    [Fact]
    public async Task Moves_a_folder_from_a_share_to_another()
    {
        await Run(new FileJobRequest(1, true, "docs", "2024", "photos", "", "archive"));
        Assert.Equal("beta", File.ReadAllText(Path.Combine(_photos, "archive", "b.txt")));
        Assert.False(Directory.Exists(Path.Combine(_docs, "2024")));
    }

    [Fact]
    public async Task Refuses_a_name_already_taken_without_removing_anything()
    {
        File.WriteAllText(Path.Combine(_usb, "A.TXT"), "x");
        await Assert.ThrowsAsync<OperationException>(() => _svc.StartAsync(new FileJobRequest(1, true, "docs", "a.txt", Usb, "", "a.txt", true)));
        Assert.True(File.Exists(Path.Combine(_docs, "a.txt")));
        Assert.Empty(_svc.Statuses());
    }

    [Theory]
    [InlineData("/etc")]
    [InlineData("../x")]
    [InlineData("not a share")]
    public async Task Refuses_a_destination_that_is_neither_a_share_nor_a_mounted_disk(string dest) =>
        await Assert.ThrowsAsync<OperationException>(() => _svc.StartAsync(Copy("docs", "a.txt", "", "a.txt", file: true, to: dest)));

    [Fact]
    public async Task Refuses_a_path_that_leaves_the_location_and_a_folder_copied_into_itself()
    {
        await Assert.ThrowsAsync<OperationException>(() => _svc.StartAsync(Copy("docs", "../a.txt", "", "a.txt", true, Usb)));
        await Assert.ThrowsAsync<OperationException>(() => _svc.StartAsync(Copy("docs", "a.txt", "../../x", "a.txt", true, Usb)));
        await Assert.ThrowsAsync<OperationException>(() => _svc.StartAsync(Copy("docs", "", "", "x", false, Usb))); // the root
        await Assert.ThrowsAsync<OperationException>(() => _svc.StartAsync(Copy("docs", "2024", "2024", "again")));
    }

    [Fact]
    public async Task A_cancelled_copy_leaves_nothing_behind()
    {
        // Large enough to be cancelled while it runs.
        var big = Path.Combine(_docs, "2024", "big.bin");
        using (var f = File.Create(big)) f.SetLength(256L * 1024 * 1024);

        var r = Copy("docs", "2024", "", "2024", to: Usb);
        await _svc.StartAsync(r);
        _svc.Cancel(r.Id);
        await _svc.Completion(r.Id);

        Assert.Equal(FileJobState.Cancelled, _svc.Statuses().Single().State);
        Assert.False(Directory.Exists(Path.Combine(_usb, "2024")));
        Assert.True(File.Exists(big));
        Assert.False(File.Exists(_partial));
    }

    [Fact]
    public async Task A_finished_job_is_forgotten_once_acknowledged()
    {
        var r = Copy("docs", "a.txt", "", "a.txt", true, Usb);
        await Run(r);
        _svc.Acknowledge(r.Id);
        Assert.Empty(_svc.Statuses());
    }

    [Fact]
    public void A_copy_interrupted_by_a_restart_is_removed()
    {
        var target = Path.Combine(_usb, "half");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "part.bin"), "x");
        Directory.CreateDirectory(Path.GetDirectoryName(_partial)!);
        File.WriteAllText(_partial, target);

        _create();

        Assert.False(Directory.Exists(target));
        Assert.False(File.Exists(_partial));
    }
}

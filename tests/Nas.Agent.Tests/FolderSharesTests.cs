using Microsoft.Extensions.Configuration;
using Nas.Agent.Services;
using Nas.Contracts;
using Nas.Web;
using Nas.Web.Data;

namespace Nas.Agent.Tests;

public class FolderSharesTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "ursanas-fshares-" + Guid.NewGuid().ToString("N"));
    readonly FakeFileJobAgent _agent = new();
    readonly AgentClient _client;
    readonly Repo _repo;
    readonly Db _db;

    public FolderSharesTests()
    {
        var db = _db = new Db(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["DataDir"] = _dir }).Build());
        db.Init();
        _repo = new Repo(db);
        _client = new AgentClient(new HttpClient(_agent) { BaseAddress = new Uri("http://agent/") });
        _agent.Volumes.Clear();
        _agent.Volumes.Add(new VolumeInfo("data", VolumeKinds.Disk, "/storage/data", "ext4", 100, 50, []));
        _agent.Volumes.Add(new VolumeInfo("usb", VolumeKinds.Disk, "/storage/usb", "ntfs", 100, 50, []));
        _agent.Volumes.Add(new VolumeInfo("other", VolumeKinds.Disk, "/storage/other", "btrfs", 100, 50, []));
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    async Task<FolderShares> ShareAsync(string name, string folder, bool acl = false)
    {
        await _repo.UpsertShareAsync(new ShareDef(name, "", false, [], Acl: acl, Disk: "/storage/data", Folder: folder));
        return await FolderShares.LoadAsync(_client, _repo);
    }

    async Task<ShareDef> SavedAsync(string name) => (await _repo.GetSharesAsync()).Single(s => s.Name == name);

    [Theory]
    [InlineData("films", "movies", "movies")] // the shared folder itself
    [InlineData("media", "archive", "archive/films")] // a folder that contains it
    public async Task A_share_follows_its_folder(string renamed, string newName, string expected)
    {
        var places = await ShareAsync("films", renamed == "films" ? "films" : "media/films");

        var moved = await places.AfterMoveAsync("/storage/data", renamed, "/storage/data", newName, isFile: false, copied: false);

        Assert.Equal(["films"], moved);
        Assert.Equal(expected, (await SavedAsync("films")).Folder);
        Assert.Equal(expected, Assert.Single(_agent.Applied).Shares.Single().Folder); // the agent gets the new path
    }

    [Fact]
    public async Task A_share_follows_its_folder_to_another_volume_and_gets_its_rules_again()
    {
        await _repo.SetFolderStateAsync("films", "private", new FolderState([], Inherit: false));
        var places = await ShareAsync("films", "films", acl: true);

        places.CheckMove("/storage/data", "films", "/storage/other", "films");
        await places.AfterMoveAsync("/storage/data", "films", "/storage/other", "films", isFile: false, copied: true);

        var share = await SavedAsync("films");
        Assert.Equal(("/storage/other", "films"), (share.Disk, share.Folder));
        Assert.Equal(["", "private"], _agent.Rewritten.Select(r => r.Path));
    }

    [Fact]
    public async Task A_move_the_share_could_not_follow_is_refused_before_it_starts()
    {
        var places = await ShareAsync("films", "films", acl: true);
        Assert.Throws<AgentException>(() => places.CheckMove("/storage/data", "films", "/storage/usb", "films")); // NTFS has no permissions
    }

    [Fact]
    public async Task A_shared_folder_or_its_parent_cannot_be_deleted()
    {
        var places = await ShareAsync("films", "media/films");
        Assert.Throws<AgentException>(() => places.CheckDelete("/storage/data", "media"));
        Assert.Throws<AgentException>(() => places.CheckDelete("/storage/data", "media/films"));
        places.CheckDelete("/storage/data", "media/films/old");
        places.CheckDelete("/storage/data", "media/film");
    }

    [Fact]
    public async Task A_copy_into_a_shared_disk_folder_gets_the_rights_of_the_share()
    {
        var places = await ShareAsync("films", "films", acl: true);

        Assert.True(places.EndsInShare(false, "/storage/usb", "new", "/storage/data", "films/new"));
        Assert.False(places.EndsInShare(false, "/storage/usb", "new", "/storage/data", "elsewhere/new"));
        await places.AfterCopyAsync("/storage/usb", "new", "/storage/data", "films/new", isFile: false);

        Assert.Equal(("films", "new"), Assert.Single(_agent.Rewritten.Select(r => (r.Share, r.Path))));
    }

    [Fact]
    public void The_folders_of_the_shares_are_read_back_from_the_Samba_configuration()
    {
        var conf = ShareConf.Render([new ShareDef("films", "", false, [], Disk: "/storage/data", Folder: "films"), new ShareDef("docs", "", false, [])], "/srv/nas");
        var places = ShareConf.Places(conf);
        Assert.Equal(("/storage/data/films", false), places["films"]);
        Assert.Equal(("/srv/nas/docs", false), places["docs"]);
    }

    [Theory]
    [InlineData(FileJobState.Completed)]
    [InlineData(FileJobState.Failed)]
    public async Task The_shares_of_a_moving_folder_are_read_only_until_the_move_ends(FileJobState end)
    {
        await ShareAsync("films", "films");
        var jobs = new FileJobRepo(_db);
        var coordinator = new FileJobCoordinator(_client, _repo, jobs);
        var job = new FileJobRow { Move = true, Location = "/storage/data", Path = "films", DestLocation = "/storage/other", DestParent = "", NewName = "films", Actor = "frank" };

        await coordinator.StartAsync(job);
        Assert.True((await SavedAsync("films")).Locked);
        Assert.True(_agent.Applied[^1].Shares.Single().Locked);
        var places = await FolderShares.LoadAsync(_client, _repo);
        Assert.Throws<AgentException>(() => places.CheckMove("/storage/data", "films", "/storage/data", "movies"));

        _agent.Jobs.Add(new FileJobStatus(job.Id, end, 1, 1, 1, 1));
        await coordinator.SyncAsync();

        Assert.False((await SavedAsync("films")).Locked);
        Assert.False(_agent.Applied[^1].Shares.Single().Locked);
        Assert.Equal(end == FileJobState.Completed ? "/storage/other" : "/storage/data", (await SavedAsync("films")).Disk);
    }
}

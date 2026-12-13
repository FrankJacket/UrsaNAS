using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Nas.Contracts;
using Nas.Web;
using Nas.Web.Data;

namespace Nas.Agent.Tests;

/// <summary>A minimal agent: remembers the jobs started and the rules rewritten.</summary>
sealed class FakeFileJobAgent : HttpMessageHandler
{
    public List<FileJobRequest> Started { get; } = [];
    public List<SetFolderAclRequest> Rewritten { get; } = [];
    public List<FileJobStatus> Jobs { get; } = [];
    public bool Refuse { get; set; }
    public List<VolumeInfo> Volumes { get; } = [new VolumeInfo("tank/photos", VolumeKinds.Zfs, "/mnt/tank/photos", "zfs", 100, 50, [], "tank")];
    public List<ApplySharesRequest> Applied { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath.TrimStart('/');
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        T Read<T>() => JsonSerializer.Deserialize<T>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var ok = new HttpResponseMessage(HttpStatusCode.NoContent);
        switch (request.Method.Method, path)
        {
            case ("GET", "volumes"): return new(HttpStatusCode.OK) { Content = JsonContent.Create(Volumes.ToList()) };
            case ("PUT", "shares"): Applied.Add(Read<ApplySharesRequest>()); return ok;
            case ("POST", "acl/reset"): return ok;
            case ("GET", "filejobs"): return new(HttpStatusCode.OK) { Content = JsonContent.Create(Jobs.ToList()) };
            case ("POST", "filejobs") when Refuse: return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { detail = "no" }) };
            case ("POST", "filejobs"): Started.Add(Read<FileJobRequest>()); return ok;
            case ("PUT", "acl/folder"): Rewritten.Add(Read<SetFolderAclRequest>()); return ok;
            case ("DELETE", _) when path.StartsWith("filejobs/"): Jobs.RemoveAll(j => j.Id == long.Parse(path["filejobs/".Length..])); return ok;
            default: return new(HttpStatusCode.NotFound);
        }
    }
}

public class FileJobCoordinatorTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "ursanas-fjcoord-" + Guid.NewGuid().ToString("N"));
    readonly FakeFileJobAgent _agent = new();
    readonly FileJobRepo _jobs;
    readonly Repo _repo;
    readonly FileJobCoordinator _coordinator;

    public FileJobCoordinatorTests()
    {
        var db = new Db(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["DataDir"] = _dir }).Build());
        db.Init();
        _jobs = new FileJobRepo(db);
        _repo = new Repo(db);
        _coordinator = new FileJobCoordinator(new AgentClient(new HttpClient(_agent) { BaseAddress = new Uri("http://agent/") }), _repo, _jobs);
        _repo.UpsertShareAsync(new ShareDef("photos", "", false, [], "tank/photos", Acl: true)).Wait();
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    async Task<FileJobRow> StartAsync(bool move = false, string dest = "photos")
    {
        var job = new FileJobRow { Move = move, Location = "photos", Path = "2024", DestLocation = dest, DestParent = "", NewName = "copy", Actor = "frank" };
        await _coordinator.StartAsync(job);
        return job;
    }

    void End(long id, FileJobState state, string? error = null) => _agent.Jobs.Add(new FileJobStatus(id, state, 1, 1, 1, 1, Error: error));

    async Task<FileJobRow> RowAsync(long id) => (await _jobs.GetAsync()).Single(j => j.Id == id);

    [Fact]
    public async Task A_finished_copy_keeps_the_own_rules_of_the_folders_and_is_audited()
    {
        await _repo.SetFolderStateAsync("photos", "2024/private", new FolderState([], Inherit: false));
        var job = await StartAsync();
        Assert.Equal(job.Id, Assert.Single(_agent.Started).Id);

        End(job.Id, FileJobState.Completed);
        await _coordinator.SyncAsync();

        Assert.Equal("Completed", (await RowAsync(job.Id)).Status);
        Assert.Equal(["copy", "copy/private"], _agent.Rewritten.Select(r => r.Path)); // top down
        Assert.True((await _repo.GetFolderStatesAsync("photos")).ContainsKey("copy/private"));
        Assert.Contains(await _repo.GetAllAuditAsync(), a => a.Actor == "frank" && a.Action == "Folder copied");
        Assert.Empty(_agent.Jobs); // acknowledged
    }

    [Fact]
    public async Task A_running_job_is_left_alone_and_a_lost_one_is_marked_interrupted()
    {
        var job = await StartAsync();
        End(job.Id, FileJobState.Running);
        await _coordinator.SyncAsync();
        Assert.Null((await RowAsync(job.Id)).Status);

        _agent.Jobs.Clear(); // the agent restarted
        await _coordinator.SyncAsync();
        Assert.Equal("Interrupted", (await RowAsync(job.Id)).Status);
    }

    [Fact]
    public async Task A_failed_move_keeps_the_rules_of_the_source()
    {
        await _repo.SetFolderStateAsync("photos", "2024", new FolderState([], Inherit: false));
        var job = await StartAsync(move: true, dest: "/mnt/usb");
        End(job.Id, FileJobState.Failed, "disk full");
        await _coordinator.SyncAsync();

        var row = await RowAsync(job.Id);
        Assert.Equal(("Failed", "disk full"), (row.Status, row.Message));
        Assert.True((await _repo.GetFolderStatesAsync("photos")).ContainsKey("2024"));
        Assert.Empty(_agent.Rewritten);
    }

    [Fact]
    public async Task A_finished_move_out_of_a_share_forgets_the_rules_of_the_source()
    {
        await _repo.SetFolderStateAsync("photos", "2024", new FolderState([], Inherit: false));
        var job = await StartAsync(move: true, dest: "/mnt/usb");
        End(job.Id, FileJobState.Completed);
        await _coordinator.SyncAsync();
        Assert.False((await _repo.GetFolderStatesAsync("photos")).ContainsKey("2024"));
    }

    [Fact]
    public async Task A_job_the_agent_refuses_is_not_kept()
    {
        _agent.Refuse = true;
        await Assert.ThrowsAsync<AgentException>(() => StartAsync());
        Assert.Empty(await _jobs.GetAsync());
    }
}

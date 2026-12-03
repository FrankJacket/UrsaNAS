using Microsoft.AspNetCore.Components.Authorization;
using Nas.Contracts;
using Nas.Web.Data;

namespace Nas.Web;

/// <summary>Operations on LXC containers made from the interface: validate, ask the agent, write to the audit log.</summary>
public class LxcOperations(AgentClient agent, Repo repo, AuthenticationStateProvider auth)
{
    async Task<string> ActorAsync() => (await auth.GetAuthenticationStateAsync()).User.Identity?.Name ?? "unknown";

    static readonly Dictionary<string, string> Audit = new()
    {
        ["start"] = "LXC container started", ["shutdown"] = "LXC container shut down",
        ["stop"] = "LXC container powered off", ["remove"] = "LXC container deleted",
    };

    public async Task ActionAsync(string name, string action)
    {
        if (LxcRules.ValidateName(name) is { } e) throw new AgentException(e);
        if (!Audit.TryGetValue(action, out var label)) throw new AgentException(Msg.F("Unknown action."));
        await agent.LxcActionAsync(name, action);
        await repo.AuditAsync(await ActorAsync(), label, name);
    }

    public async Task SaveSettingsAsync(string name, LxcSettings s)
    {
        if ((LxcRules.ValidateName(name) ?? LxcRules.ValidateSettings(s)) is { } e) throw new AgentException(e);
        await agent.SaveLxcSettingsAsync(name, s);
        await repo.AuditAsync(await ActorAsync(), "LXC container settings changed", name);
    }

    public async Task SaveIpAsync(string name, SetLxcIpRequest r)
    {
        if ((LxcRules.ValidateName(name) ?? LxcRules.ValidateIp(r)) is { } e) throw new AgentException(e);
        await agent.SaveLxcIpAsync(name, r);
        await repo.AuditAsync(await ActorAsync(), "LXC container IP address changed",
            name + ": " + (r.Manual ? $"{r.Address}/{r.Prefix}, gateway {(string.IsNullOrEmpty(r.Gateway) ? "none" : r.Gateway)}, DNS {string.Join(", ", r.Dns ?? [])}, domain {(string.IsNullOrEmpty(r.Domain) ? "none" : r.Domain)}" : "DHCP"));
    }

    public async Task AddFolderAsync(string name, AddLxcFolderRequest r)
    {
        if ((LxcRules.ValidateName(name) ?? LxcRules.ValidateFolder(r)) is { } e) throw new AgentException(e);
        await agent.AddLxcFolderAsync(name, r);
        var source = r.Path.Length == 0 ? r.Place : r.Place + "/" + r.Path;
        await repo.AuditAsync(await ActorAsync(), "LXC container folder added", $"{name}: {source} → {r.Target} ({(r.ReadOnly ? "read only" : "read and write")})");
    }

    public async Task UpdateFolderAsync(string name, string oldTarget, AddLxcFolderRequest r)
    {
        if ((LxcRules.ValidateName(name) ?? LxcRules.ValidateTarget(oldTarget) ?? LxcRules.ValidateFolder(r)) is { } e) throw new AgentException(e);
        await agent.UpdateLxcFolderAsync(name, oldTarget, r);
        var source = r.Path.Length == 0 ? r.Place : r.Place + "/" + r.Path;
        await repo.AuditAsync(await ActorAsync(), "LXC container folder changed", $"{name}: {oldTarget} → {source} → {r.Target} ({(r.ReadOnly ? "read only" : "read and write")})");
    }

    public async Task RemoveFolderAsync(string name, string target)
    {
        if ((LxcRules.ValidateName(name) ?? LxcRules.ValidateTarget(target)) is { } e) throw new AgentException(e);
        await agent.RemoveLxcFolderAsync(name, target);
        await repo.AuditAsync(await ActorAsync(), "LXC container folder removed", $"{name}: {target}");
    }

    static void CheckSnapshot(string name, string snapshot)
    {
        if ((LxcRules.ValidateName(name) ?? Rules.ValidateSnapshotName(snapshot)) is { } e) throw new AgentException(e);
    }

    public async Task CreateSnapshotAsync(string name, string snapshot)
    {
        CheckSnapshot(name, snapshot);
        await agent.CreateLxcSnapshotAsync(name, snapshot);
        await repo.AuditAsync(await ActorAsync(), "LXC snapshot created", $"{name}@{snapshot}");
    }

    public async Task RestoreSnapshotAsync(string name, string snapshot, IReadOnlyList<string> newer)
    {
        CheckSnapshot(name, snapshot);
        await agent.RestoreLxcSnapshotAsync(name, snapshot, newer);
        await repo.AuditAsync(await ActorAsync(), "LXC snapshot restored",
            newer.Count == 0 ? $"{name}@{snapshot}" : $"{name}@{snapshot} (-{string.Join(", -", newer)})");
    }

    public async Task DeleteSnapshotAsync(string name, string snapshot)
    {
        CheckSnapshot(name, snapshot);
        await agent.DeleteLxcSnapshotAsync(name, snapshot);
        await repo.AuditAsync(await ActorAsync(), "LXC snapshot deleted", $"{name}@{snapshot}");
    }

    public async Task ExportAsync(string name, ExportLxcRequest r)
    {
        if ((LxcRules.ValidateName(name) ?? LxcRules.ValidateExport(r)) is { } e) throw new AgentException(e);
        await agent.ExportLxcAsync(name, r);
        var destination = r.Path.Length == 0 ? r.Place : r.Place + "/" + r.Path;
        await repo.AuditAsync(await ActorAsync(), "LXC container export started", $"{name} → {destination}");
    }

    public async Task RestoreAsync(RestoreLxcRequest r)
    {
        if (LxcRules.ValidateRestore(r) is { } e) throw new AgentException(e);
        await agent.RestoreLxcAsync(r);
        await repo.AuditAsync(await ActorAsync(), "LXC container restore started",
            r.TrustPrivileged ? $"{r.Name} ← {r.File} (privileged)" : $"{r.Name} ← {r.File}");
    }

    public async Task CancelJobAsync(LxcJob job)
    {
        await agent.CancelLxcJobAsync(job.Id);
        await repo.AuditAsync(await ActorAsync(), "LXC export or restore cancelled", job.Name);
    }

    static string ImageName(string distribution, string release, bool privileged) =>
        $"{distribution} {release} ({(privileged ? "privileged" : "unprivileged")})";

    public async Task DownloadImageAsync(LxcImageRequest r)
    {
        if (!LxcRules.IsImage(r.Distribution, r.Release)) throw new AgentException(Msg.F("Choose a distribution and a version."));
        await agent.DownloadLxcImageAsync(r);
        await repo.AuditAsync(await ActorAsync(), "LXC image downloaded", ImageName(r.Distribution, r.Release, r.Privileged));
    }

    public async Task DeleteImageAsync(LxcCachedImage image)
    {
        await agent.DeleteLxcImageAsync(image.Distribution, image.Release, image.Privileged);
        await repo.AuditAsync(await ActorAsync(), "LXC image deleted", ImageName(image.Distribution, image.Release, image.Privileged));
    }

    public async Task DeleteAllImagesAsync()
    {
        await agent.DeleteAllLxcImagesAsync();
        await repo.AuditAsync(await ActorAsync(), "All LXC images deleted", "");
    }

    public async Task CreateAsync(CreateLxcRequest r)
    {
        if (LxcRules.ValidateCreate(r) is { } e) throw new AgentException(e);
        await agent.CreateLxcAsync(r);
        await repo.AuditAsync(await ActorAsync(), "LXC container created",
            $"{r.Name} ({r.Distribution} {r.Release}, {(r.Privileged ? "privileged" : "unprivileged")})");
    }
}

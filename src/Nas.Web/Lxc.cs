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

    public async Task CreateAsync(CreateLxcRequest r)
    {
        if (LxcRules.ValidateCreate(r) is { } e) throw new AgentException(e);
        await agent.CreateLxcAsync(r);
        await repo.AuditAsync(await ActorAsync(), "LXC container created",
            $"{r.Name} ({r.Distribution} {r.Release}, {(r.Privileged ? "privileged" : "unprivileged")})");
    }
}

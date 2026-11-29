using System.ComponentModel;
using System.Globalization;
using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>
/// The NAS folders are checked at every start, whoever asks for it: the start at boot, lxc-start by hand or UrsaNAS. LXC runs
/// two hooks of the container's configuration, which run this program again (see <see cref="LxcCheckCommand"/>):
/// before the mounts, the checks of <see cref="CheckMountAsync"/>; after them, before anything of the container runs, that what
/// was mounted is the expected folder, in case it was swapped in between. A hook that fails stops the start.
/// </summary>
public sealed partial class LxcService
{
    public const string BeforeMounts = "pre-start", AfterMounts = "start-host";

    // Run by a shell, with no environment of ours: the folder of the single-file program is named again.
    string CheckCommand => cfg["Lxc:CheckCommand"]
        ?? $"/usr/bin/env DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/ursanas/.net {Environment.ProcessPath} {LxcCheckCommand.Verb}";

    /// <summary>Why the last start was refused, for the interface: LXC does not keep what a hook says.</summary>
    string RefusalFile(string name) => (cfg["Lxc:RunDir"] ?? (Fake ? FakeRoot + "/.run" : "/run/ursanas-lxc")) + "/" + name + ".refused";

    /// <summary>The check LXC asks for during a start. True lets the start go on. Anything unexpected refuses it.</summary>
    /// <param name="pid">The process of LXC that holds the container; only needed after the mounts.</param>
    public async Task<bool> CheckStartAsync(string name, string phase, int? pid, CancellationToken ct = default)
    {
        if (!LxcRules.IsName(name)) return false;
        try
        {
            if (phase is not (BeforeMounts or AfterMounts) || (phase == AfterMounts && pid is not > 0))
                throw new OperationException(Msg.F("The folders of the container could not be checked: {0}", "invalid request"));
            // Not ReadMounts: a configuration that cannot be read must refuse the start, not look like one without folders.
            var mounts = LxcParser.Mounts(await File.ReadAllLinesAsync(ConfigFile(name), ct));
            foreach (var m in mounts)
            {
                await CheckMountAsync(m, ct);
                if (phase == AfterMounts && !SameFolder(m, pid!.Value))
                    throw new OperationException(Msg.F("The folder “{0}” changed while the container was starting.", m.Path));
            }
            if (phase == BeforeMounts) ForgetRefusal(name);
            return true;
        }
        catch (Exception e)
        {
            await RefuseAsync(name, e is OperationException ? e.Message : Msg.F("The folders of the container could not be checked: {0}", e.Message));
            return false;
        }
    }

    bool SameFolder(LxcMount m, int pid) =>
        ContainerFile.SameFolder(m.Path, "/proc/" + pid.ToString(CultureInfo.InvariantCulture) + "/root", m.Target.TrimStart('/'));

    async Task RefuseAsync(string name, string reason)
    {
        reason = reason.ReplaceLineEndings(" ");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RefusalFile(name))!);
            await File.WriteAllTextAsync(RefusalFile(name), reason);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // The journal keeps the reason of a refusal at boot.
        try { await run.RunAsync("logger", ["-t", "ursanas-lxc", "--", $"Container {name} not started: {reason}"]); }
        catch (Win32Exception) { }
    }

    string? Refusal(string name)
    {
        try { return File.Exists(RefusalFile(name)) ? File.ReadAllText(RefusalFile(name)) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    void ForgetRefusal(string name)
    {
        try { File.Delete(RefusalFile(name)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

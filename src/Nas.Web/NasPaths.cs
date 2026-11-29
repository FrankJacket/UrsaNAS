using MudBlazor;
using Nas.Contracts;
using Nas.Web.Components.Pages;
using Nas.Web.Data;
using Nas.Web.Localization;

namespace Nas.Web;

/// <summary>A place chosen in a folder window: the share or mounted drive, and the path inside it.</summary>
public sealed record FolderPick(string Location, string Path);

/// <summary>
/// Paths of the NAS as the user types or chooses them: always the real path on the machine, which is what Docker expects.
/// </summary>
public class NasPaths(IDialogService dialogs, AgentClient agent, Repo repo, Loc L)
{
    /// <summary>What was typed, without the spaces around it nor the final "/". A Docker volume name stays as it is.</summary>
    public static string Normalize(string? text)
    {
        var path = (text ?? "").Trim();
        return path.Length > 1 && path[0] == '/' ? path.TrimEnd('/') is { Length: > 0 } t ? t : "/" : path;
    }

    /// <summary>
    /// The share or drive a folder is in: the one with the deepest root, and the first of the list when two have the same
    /// root. Null for a folder outside them all.
    /// </summary>
    public static FolderPick? Locate(string path, IEnumerable<(string Place, string Root)> places)
    {
        var found = places.Select(p => (p.Place, Root: p.Root.TrimEnd('/')))
            .Where(p => p.Root.Length > 0 && (path == p.Root || path.StartsWith(p.Root + "/", StringComparison.Ordinal)))
            .OrderByDescending(p => p.Root.Length).FirstOrDefault(); // a stable sort: the first of the list wins a tie
        return found.Place is null ? null : new FolderPick(found.Place, path == found.Root ? "" : path[(found.Root.Length + 1)..]);
    }

    /// <summary>Opens the folder window; returns the real path of what was chosen, or null if the user cancels.</summary>
    /// <param name="fileExtension">To choose a file whose name ends this way, instead of a folder.</param>
    public async Task<string?> PickAsync(bool remotes = false, string? fileExtension = null)
    {
        var parameters = new DialogParameters<NasDirectoryDialog> { { x => x.IncludeRemote, remotes }, { x => x.FileExtension, fileExtension } };
        var dialog = await dialogs.ShowAsync<NasDirectoryDialog>(fileExtension is null ? L["Choose a folder"] : L["Choose a file"], parameters,
            new DialogOptions { MaxWidth = MaxWidth.Large, FullWidth = true, CloseButton = true, BackdropClick = false });
        return await dialog.Result is { Canceled: false, Data: string path } ? path : null;
    }

    /// <summary>A storage of a Docker container: any folder or file that exists, or the name of a Docker volume.</summary>
    public async Task CheckDockerAsync(string path)
    {
        if (!path.StartsWith('/')) return; // a volume name
        if (!(await agent.GetPathInfoAsync(path)).Exists) throw new AgentException(Msg.F("“{0}” does not exist on the NAS.", path));
    }

    /// <summary>
    /// A container archive in a share, on a mounted drive or on mounted remote storage: where its folder is, and its name.
    /// </summary>
    public async Task<(FolderPick Folder, string File)> LocateArchiveAsync(string path)
    {
        var slash = path.LastIndexOf('/');
        var file = path[(slash + 1)..];
        if (!path.StartsWith('/') || slash == 0 || !LxcRules.IsArchiveFile(file))
            throw new AgentException(Msg.F("Choose the complete path of a container archive (a file ending in {0}).", LxcRules.ArchiveExtension));
        return (await LocateFolderAsync(path[..slash], remotes: true), file);
    }

    /// <summary>An existing folder of a share or of a mounted drive, as a container receives it.</summary>
    /// <param name="remotes">Also accepts mounted remote storage.</param>
    public Task<FolderPick> LocateFolderAsync(string path, bool remotes = false) => LocateFolderAsync(agent, repo, path, remotes);

    /// <summary>The same, for what has no window: scheduled tasks.</summary>
    public static async Task<FolderPick> LocateFolderAsync(AgentClient agent, Repo repo, string path, bool remotes)
    {
        if (!path.StartsWith('/') || path.Split('/').Skip(1).Any(p => p is "" or "." or ".."))
            throw new AgentException(Msg.F("The folder “{0}” does not exist.", path));
        var info = await agent.GetPathInfoAsync(path);
        if (!info.Exists) throw new AgentException(Msg.F("The folder “{0}” does not exist.", path));
        if (!info.IsFolder) throw new AgentException(Msg.F("“{0}” is not a folder.", path));
        var places = new List<(string, string)>();
        foreach (var share in await repo.GetSharesAsync())
        {
            try { places.Add((share.Name, await agent.GetShareRootAsync(share.Name))); }
            catch (AgentException) { } // a share Samba no longer knows
        }
        places.AddRange((await agent.GetBackupTargetsAsync()).Where(t => !t.Remote).Select(t => (t.Dir, t.Dir)));
        if (remotes) places.AddRange((await agent.GetRemotesAsync()).Where(r => r.Mounted).Select(r => (r.MountPoint, r.MountPoint)));
        return Locate(path, places) ?? throw new AgentException(Msg.F("“{0}” is not in a share or on a mounted drive.", path));
    }
}

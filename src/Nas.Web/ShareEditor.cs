using MudBlazor;
using Nas.Contracts;
using Nas.Web.Components.Pages;
using Nas.Web.Data;
using Nas.Web.Localization;

namespace Nas.Web;

/// <summary>
/// Creates and edits shares (the share dialog, with its permissions tab): used by the Shares window and by the File Manager, which
/// shows the shares inside the volumes and can share a folder.
/// </summary>
public sealed class ShareEditor(Repo repo, AgentClient agent, IDialogService dialogs, ISnackbar snack, Loc L)
{
    static readonly DialogOptions Options = new() { MaxWidth = MaxWidth.Large, FullWidth = true, CloseButton = true, BackdropClick = false };

    /// <summary>How a volume is named for a share: its name, and for a ZFS volume its pool.</summary>
    public static string VolumeLabel(VolumeInfo v) => v.Kind == VolumeKinds.Zfs ? $"{VolumeBuilder.ShortName(v)} ({v.Group})" : v.Name;

    /// <summary>What a share stores for a volume: the dataset, or the folder where the disk is mounted.</summary>
    public static string ValueOf(VolumeInfo v) => v.Kind == VolumeKinds.Zfs ? v.Name : ShareVolume.DiskPrefix + v.MountPoint;

    /// <summary>The volume a share is on (null for an older share in the share folder, or when the volume is gone).</summary>
    public static VolumeInfo? VolumeOf(IEnumerable<VolumeInfo> volumes, ShareDef s) =>
        volumes.FirstOrDefault(v => s.Dataset is not null ? v.Name == s.Dataset : s.Disk is not null && v.MountPoint == s.Disk);

    /// <summary>The full path of the folder a share exposes, when its volume is known.</summary>
    public static string? PathOf(IEnumerable<VolumeInfo> volumes, ShareDef s) =>
        VolumeOf(volumes, s) is { } v ? (s.Folder is null ? v.MountPoint : v.MountPoint.TrimEnd('/') + "/" + s.Folder) : null;

    /// <summary>
    /// Opens the share dialog. <paramref name="existing"/> edits a share (<paramref name="startTab"/>: 0 = settings, 1 = permissions);
    /// otherwise a new share is made, on <paramref name="volume"/> and <paramref name="folder"/> when they are given (a folder of the
    /// volume, relative to its root; null = a folder named after the share, made in the volume). True when something was saved.
    /// </summary>
    public async Task<bool> ShowAsync(ShareDef? existing, int startTab = 0, VolumeInfo? volume = null, string? folder = null)
    {
        List<string> users;
        List<ShareDef> shares;
        IReadOnlyList<VolumeInfo> volumes;
        try
        {
            users = (await agent.GetUsersAsync()).Select(u => u.Name).ToList();
            shares = await repo.GetSharesAsync();
            volumes = await agent.GetVolumesAsync();
        }
        catch (Exception e) when (e is AgentException or HttpRequestException)
        {
            snack.Add(e is AgentException a ? L.Translate(a.Message) : L["Agent unreachable."], Severity.Error);
            return false;
        }
        // A share is made on a volume: every volume is offered, except one that is shared whole by another share.
        var takenDatasets = shares.Where(s => s.Dataset is not null && s.Folder is null && s.Name != existing?.Name).Select(s => s.Dataset!).ToHashSet();
        var takenDisks = shares.Where(s => s.Disk is not null && s.Folder is null && s.Name != existing?.Name).Select(s => s.Disk!).ToHashSet();
        var choices = new List<ShareVolume>();
        foreach (var v in volumes)
        {
            if (v.Kind == VolumeKinds.Zfs)
            {
                if (!takenDatasets.Contains(v.Name)) choices.Add(new(v.Name, VolumeLabel(v), v.FileSystem));
            }
            else if (Rules.ValidateShareDisk(v.MountPoint) is null && !takenDisks.Contains(v.MountPoint))
                choices.Add(new(ShareVolume.DiskPrefix + v.MountPoint, VolumeLabel(v), v.FileSystem));
        }
        // The disk this share uses now stays in the list, even if it is no longer mounted there.
        if (existing?.Disk is { } own && !choices.Any(c => c.Value == ShareVolume.DiskPrefix + own))
            choices.Add(new(ShareVolume.DiskPrefix + own, L["{0} — not found", own], null));
        var parameters = new DialogParameters<ShareDialog>
        {
            { x => x.Existing, existing }, { x => x.Users, users }, { x => x.Choices, choices }, { x => x.StartTab, startTab },
            { x => x.Volume, volume is null ? null : ValueOf(volume) }, { x => x.FolderPath, folder },
        };
        var dialog = await dialogs.ShowAsync<ShareDialog>(existing is null ? L["New share"] : L["Edit {0}", existing.Name], parameters, Options);
        var saved = await dialog.Result is { Canceled: false };
        if (saved) snack.Add(L["Share saved."], Severity.Success);
        return saved;
    }
}

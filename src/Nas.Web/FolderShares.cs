using Nas.Contracts;
using Nas.Web.Data;

namespace Nas.Web;

/// <summary>
/// What a change in the folders means for the shares. The File Manager works on volumes: a folder is found in the shares by its
/// path. A share follows its folder when it is renamed or moved, the rules of a share with advanced permissions follow the folders
/// inside it, and a shared folder cannot be deleted. No dependency on the signed-in user: the job monitor uses it too.
/// </summary>
public sealed class FolderShares
{
    readonly AgentClient _agent;
    readonly Repo _repo;
    readonly IReadOnlyList<ShareDef> _shares;
    readonly IReadOnlyList<VolumeInfo> _volumes;

    FolderShares(AgentClient agent, Repo repo, IReadOnlyList<ShareDef> shares, IReadOnlyList<VolumeInfo> volumes) =>
        (_agent, _repo, _shares, _volumes) = (agent, repo, shares, volumes);

    /// <summary>Reads the shares and, when one of them is on a volume or a disk location is involved, the volumes.</summary>
    public static async Task<FolderShares> LoadAsync(AgentClient agent, Repo repo)
    {
        var shares = await repo.GetSharesAsync();
        var volumes = shares.Any(s => s.Dataset is not null || s.Disk is not null) ? await agent.GetVolumesAsync() : [];
        return new FolderShares(agent, repo, shares, volumes);
    }

    /// <summary>A folder in a share: the share, and the path in it.</summary>
    sealed record Spot(ShareDef Share, string Rel);

    static string Join(string parent, string name) => parent.Length == 0 ? name : name.Length == 0 ? parent : parent.TrimEnd('/') + "/" + name;

    string? PathOf(ShareDef s) => ShareEditor.PathOf(_volumes, s);

    ShareDef Named(string name) => _shares.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? throw new AgentException(Msg.F("Share “{0}” not found.", name));

    /// <summary>The full path of a folder; null for a share that is not on a volume.</summary>
    string? Full(string location, string path) =>
        NasOperations.IsDisk(location) ? Join(location, path) : PathOf(Named(location)) is { } root ? Join(root, path) : null;

    static bool IsAtOrUnder(string path, string root) => path == root || path.StartsWith(root + "/", StringComparison.Ordinal);

    /// <summary>The shares whose own folder is this one, or is inside it.</summary>
    List<ShareDef> Exposing(string? full) =>
        full is null ? [] : _shares.Where(s => PathOf(s) is { } p && IsAtOrUnder(p, full)).ToList();

    /// <summary>The closest share that contains this folder, leaving out <paramref name="except"/>.</summary>
    Spot? Containing(string location, string path, IReadOnlyCollection<ShareDef> except)
    {
        if (!NasOperations.IsDisk(location))
        {
            var named = Named(location);
            return except.Contains(named) ? null : new Spot(named, path);
        }
        var full = Join(location, path);
        var share = _shares.Where(s => !except.Contains(s) && PathOf(s) is { } p && IsAtOrUnder(full, p)).OrderByDescending(s => PathOf(s)!.Length).FirstOrDefault();
        if (share is null) return null;
        var root = PathOf(share)!;
        return new Spot(share, full == root ? "" : full[(root.Length + 1)..]);
    }

    VolumeInfo? VolumeHolding(string full) =>
        _volumes.Where(v => full.StartsWith(v.MountPoint.TrimEnd('/') + "/", StringComparison.Ordinal)).OrderByDescending(v => v.MountPoint.Length).FirstOrDefault();

    /// <summary>Do the files of a copy or a move end up in a share? They then get the group and rights the shares use.</summary>
    public bool EndsInShare(bool move, string location, string path, string destLocation, string destPath) =>
        Containing(destLocation, destPath, []) is not null || (move && Exposing(Full(location, path)).Count > 0);

    /// <summary>The names of the shares that expose this folder or one inside it: those a move takes along.</summary>
    public IReadOnlyList<string> SharesOf(string location, string path) => Exposing(Full(location, path)).Select(s => s.Name).ToList();

    static void RefuseLocked(IEnumerable<ShareDef> shares)
    {
        if (shares.FirstOrDefault(s => s.Locked) is { } s)
            throw new AgentException(Msg.F("Share “{0}” is being moved. Wait for the move to finish.", s.Name));
    }

    /// <summary>Refuses, before anything is touched, a move that a share exposing the folder could not follow.</summary>
    public void CheckMove(string location, string path, string destLocation, string destPath)
    {
        var from = Full(location, path);
        var followers = Exposing(from);
        if (followers.Count == 0) return;
        RefuseLocked(followers);
        var to = Full(destLocation, destPath);
        if (to is null || VolumeHolding(to) is not { } volume)
            throw new AgentException(Msg.F("A shared folder can only be moved to a volume."));
        if (volume.Kind != VolumeKinds.Zfs && Rules.ValidateShareDisk(volume.MountPoint) is { } e) throw new AgentException(e);
        if (VolumeHolding(from!)?.MountPoint != volume.MountPoint && followers.Any(s => s.Acl) && !Rules.SupportsAdvancedPermissions(volume.FileSystem))
            throw new AgentException(Msg.F("Advanced permissions are not available on a {0} file system: it cannot store them.", volume.FileSystem));
    }

    /// <summary>Refuses to delete a folder that a share exposes.</summary>
    public void CheckDelete(string location, string path)
    {
        var shares = Exposing(Full(location, path));
        RefuseLocked(shares);
        if (shares.Count > 0)
            throw new AgentException(Msg.F("Cannot delete {0}: share {1} uses it. Delete or move that share first.", path, string.Join(", ", shares.Select(s => s.Name))));
    }

    public async Task AfterDeleteAsync(string location, string path, bool isFile)
    {
        if (!isFile && Containing(location, path, []) is { Share.Acl: true, Rel.Length: > 0 } spot)
            await _repo.DeleteFolderStatesAsync(spot.Share.Name, spot.Rel);
    }

    /// <summary>
    /// After a rename or a move. <paramref name="copied"/>: the files were copied rather than renamed, so their permissions were lost
    /// and are written again from what the interface knows. Returns the names of the shares that now point somewhere else.
    /// </summary>
    public async Task<IReadOnlyList<string>> AfterMoveAsync(string location, string path, string destLocation, string destPath, bool isFile, bool copied)
    {
        var from = Full(location, path);
        var to = Full(destLocation, destPath);
        var followers = isFile ? [] : Exposing(from);
        var source = Containing(location, path, followers);
        var dest = Containing(destLocation, destPath, followers);
        var moved = followers.Count == 0 ? [] : await FollowAsync(followers, from!, to!);

        if (copied)
            foreach (var share in moved.Where(s => s.Acl))
                await RewriteShareAsync(share.Name);

        if (source is { Share.Acl: true, Rel.Length: > 0 } && dest is not null && source.Share == dest.Share)
        {
            var parentChanged = NasOperations.ParentOf(source.Rel) != NasOperations.ParentOf(dest.Rel);
            if (!isFile) await _repo.RenameFolderStatesAsync(source.Share.Name, source.Rel, dest.Rel);
            if (copied) await _agent.ResetAclAsync(dest.Share.Name, dest.Rel);
            // A file that changes folder: the destination passes its rights on again (it loses those of the old parent).
            if (parentChanged || copied) await ReapplyAsync(dest.Share.Name, isFile ? NasOperations.ParentOf(dest.Rel) : dest.Rel, below: !isFile && copied);
            return moved.Select(s => s.Name).ToList();
        }

        if (!isFile && source is { Share.Acl: true, Rel.Length: > 0 }) await _repo.DeleteFolderStatesAsync(source.Share.Name, source.Rel);
        // A share that moved keeps its own rules: the share around its new place must not overwrite them.
        if (dest is { Share.Acl: true } && followers.Count == 0)
        {
            await _agent.ResetAclAsync(dest.Share.Name, dest.Rel);
            await ReapplyAsync(dest.Share.Name, isFile ? NasOperations.ParentOf(dest.Rel) : dest.Rel, below: false);
        }
        return moved.Select(s => s.Name).ToList();
    }

    /// <summary>
    /// After a copy: it gets the rights of its destination; inside the same share it also keeps the own rules of the original.
    /// </summary>
    public async Task AfterCopyAsync(string location, string path, string destLocation, string destPath, bool isFile)
    {
        if (Containing(destLocation, destPath, []) is not { Share.Acl: true } dest) return;
        var share = dest.Share.Name;
        if (dest.Rel.Length > 0) await _agent.ResetAclAsync(share, dest.Rel);
        if (isFile) { await ReapplyAsync(share, NasOperations.ParentOf(dest.Rel), below: false); return; }

        var source = Containing(location, path, []);
        var sameShare = source is { Rel.Length: > 0 } && source.Share == dest.Share;
        if (sameShare) await _repo.CopyFolderStatesAsync(share, source!.Rel, dest.Rel);
        await ReapplyAsync(share, dest.Rel, below: sameShare);
    }

    /// <summary>Points each share to the new place of its folder, then applies the whole list once.</summary>
    async Task<List<ShareDef>> FollowAsync(List<ShareDef> followers, string from, string to)
    {
        var moved = followers.Select(s =>
        {
            var full = to + PathOf(s)![from.Length..];
            var volume = VolumeHolding(full) ?? throw new AgentException(Msg.F("A shared folder can only be moved to a volume."));
            var zfs = volume.Kind == VolumeKinds.Zfs;
            return s with { Dataset = zfs ? volume.Name : null, Disk = zfs ? null : volume.MountPoint, Folder = full[(volume.MountPoint.TrimEnd('/').Length + 1)..], Locked = false };
        }).ToList();
        var next = _shares.Select(s => moved.FirstOrDefault(m => m.Name == s.Name) ?? s).ToList();
        await _agent.ApplySharesAsync(next, await _repo.GetFtpSettingsAsync());
        foreach (var share in moved) await _repo.UpsertShareAsync(share);
        return moved;
    }

    async Task RewriteShareAsync(string share)
    {
        await _agent.ResetAclAsync(share);
        await ReapplyAsync(share, "", below: true);
    }

    /// <summary>Writes the rules of a folder again and, with <paramref name="below"/>, those of the folders that have their own under it.</summary>
    async Task ReapplyAsync(string share, string path, bool below)
    {
        var states = await _repo.GetFolderStatesAsync(share);
        var under = below ? states.Keys.Where(k => k.Length > path.Length && (path.Length == 0 || k.StartsWith(path + "/", StringComparison.Ordinal)))
            .OrderBy(k => k.Count(c => c == '/')) : Enumerable.Empty<string>();
        foreach (var p in new[] { path }.Concat(under)) // top down: each folder is rewritten after its parent
            await NasOperations.ReapplyFolderAsync(_agent, share, p, states);
    }
}

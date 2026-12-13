namespace Nas.Contracts;

/// <summary>
/// A copy, or a move to another location, that the agent runs in the background. A location is a share name or, when it contains a
/// slash, the mount point of a disk. <paramref name="Id"/> is chosen by the caller. <paramref name="ShareRights"/>: the destination is
/// a disk folder that a share exposes, so the files get the group and rights of the shares.
/// </summary>
public sealed record FileJobRequest(long Id, bool Move, string Location, string Path, string DestLocation, string DestParent, string NewName, bool IsFile = false, bool ShareRights = false);

public enum FileJobState { Queued, Running, Finishing, Completed, Failed, Cancelled }

/// <summary>Where a background job stands. The totals stay 0 until the source has been counted.</summary>
public sealed record FileJobStatus(long Id, FileJobState State, long BytesDone, long BytesTotal, int FilesDone, int FilesTotal, string? Current = null, string? Error = null)
{
    public bool Finished => State is FileJobState.Completed or FileJobState.Failed or FileJobState.Cancelled;
}

namespace Nas.Contracts;

// The API of the web interface for the mobile app (/api/v1, on its own port). Shared with the app.

public sealed record ApiInfo(string Product, string Version, int Api);

/// <summary><paramref name="Device"/>: how the phone names itself, for the audit log.</summary>
public sealed record ApiSignInRequest(string Name, string Password, string Device);

public sealed record ApiSignInResponse(string Token, string Name);

public sealed record ApiError(string Error);

/// <summary>A place to browse: a volume or a mounted remote storage. <paramref name="Location"/> identifies it in the other calls.</summary>
public sealed record ApiLocation(string Location, string Name, string Kind, string? FileSystem, long TotalBytes, long FreeBytes);

/// <summary><paramref name="Share"/>: the name of the share whose folder this is.</summary>
public sealed record ApiItem(string Name, bool IsFile, long Size, DateTime ModifiedUtc, string? Share = null);

public sealed record ApiFolderRequest(string Location, string Path, string Name);

public sealed record ApiRenameRequest(string Location, string Path, string Name, bool IsFile = false);

public sealed record ApiTransferItem(string Path, bool IsFile = false);

/// <summary>Copies or moves items of one location into the folder <paramref name="DestPath"/> of another one, or of the same.</summary>
public sealed record ApiTransferRequest(string Location, IReadOnlyList<ApiTransferItem> Items, string DestLocation, string DestPath, bool Move = false);

/// <summary>What happened to one item: done at once (<paramref name="JobId"/> null), started as a job, or refused.</summary>
public sealed record ApiTransferResult(string Path, bool Ok, long? JobId = null, string? Error = null);

/// <summary><paramref name="State"/>: Queued, Running, Finishing, Completed, Failed, Cancelled or Interrupted.</summary>
public sealed record ApiJob(long Id, bool Move, string Location, string Path, string DestLocation, string DestPath, string State, string? Message,
    long BytesDone, long BytesTotal, int FilesDone, int FilesTotal, string? Current);

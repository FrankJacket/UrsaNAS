using Dapper;

namespace Nas.Web.Data;

/// <summary>A background copy or move as the interface remembers it. <see cref="Status"/> is null while it is not over.</summary>
public sealed class FileJobRow
{
    public long Id { get; set; }
    public bool Move { get; set; }
    public string Location { get; set; } = "";
    public string Path { get; set; } = "";
    public string DestLocation { get; set; } = "";
    public string DestParent { get; set; } = "";
    public string NewName { get; set; } = "";
    public bool IsFile { get; set; }
    public string Actor { get; set; } = "";
    /// <summary>The shares kept read-only while this move runs, one name per line.</summary>
    public string LockedShares { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public DateTime? EndedUtc { get; set; }
    public string? Status { get; set; }
    public string? Message { get; set; }
}

public class FileJobRepo(Db db)
{
    public async Task<long> AddAsync(FileJobRow job)
    {
        using var c = db.Open();
        return await c.ExecuteScalarAsync<long>("""
            INSERT INTO FileJobs(Move, Location, Path, DestLocation, DestParent, NewName, IsFile, Actor, CreatedUtc, LockedShares)
            VALUES(@Move, @Location, @Path, @DestLocation, @DestParent, @NewName, @IsFile, @Actor, @CreatedUtc, @LockedShares);
            SELECT last_insert_rowid();
            """, job);
    }

    /// <summary>The jobs, newest first.</summary>
    public async Task<List<FileJobRow>> GetAsync()
    {
        using var c = db.Open();
        return (await c.QueryAsync<FileJobRow>("SELECT * FROM FileJobs ORDER BY Id DESC")).ToList();
    }

    public async Task<List<FileJobRow>> GetOpenAsync()
    {
        using var c = db.Open();
        return (await c.QueryAsync<FileJobRow>("SELECT * FROM FileJobs WHERE Status IS NULL ORDER BY Id")).ToList();
    }

    public async Task FinishAsync(long id, string status, string? message)
    {
        using var c = db.Open();
        await c.ExecuteAsync("UPDATE FileJobs SET Status = @status, Message = @message, EndedUtc = @now WHERE Id = @id",
            new { id, status, message, now = DateTime.UtcNow });
    }

    public async Task DeleteAsync(long id)
    {
        using var c = db.Open();
        await c.ExecuteAsync("DELETE FROM FileJobs WHERE Id = @id", new { id });
    }

    /// <summary>Keeps the last finished jobs only.</summary>
    public async Task PruneAsync(int keep = 50)
    {
        using var c = db.Open();
        await c.ExecuteAsync("""
            DELETE FROM FileJobs WHERE Status IS NOT NULL AND Id NOT IN
                (SELECT Id FROM FileJobs WHERE Status IS NOT NULL ORDER BY Id DESC LIMIT @keep)
            """, new { keep });
    }
}

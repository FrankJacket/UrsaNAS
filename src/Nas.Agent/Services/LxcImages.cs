using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>The images a container can be created from.</summary>
public interface ILxcImageSource
{
    Task<IReadOnlyList<LxcImage>> ListAsync(CancellationToken ct = default);
}

/// <summary>The public catalog that the "download" template of LXC installs from.</summary>
public sealed class LxcImageCatalog : ILxcImageSource
{
    public const string IndexUrl = "https://images.linuxcontainers.org/meta/1.0/index-system";

    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };
    IReadOnlyList<LxcImage> _cache = [];
    DateTime _readUtc;

    public async Task<IReadOnlyList<LxcImage>> ListAsync(CancellationToken ct = default)
    {
        if (_cache.Count > 0 && DateTime.UtcNow - _readUtc < TimeSpan.FromHours(1)) return _cache;
        string text;
        try { text = await _http.GetStringAsync(IndexUrl, ct); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        { throw new OperationException(Msg.F("The image catalog could not be read: check the NAS's Internet connection.")); }
        var list = Parse(text, "amd64");
        if (list.Count == 0) throw new OperationException(Msg.F("The image catalog could not be read: check the NAS's Internet connection."));
        (_cache, _readUtc) = (list, DateTime.UtcNow);
        return list;
    }

    /// <summary>One image per line: distribution;release;architecture;variant;date;path. Only the default variant is offered.</summary>
    public static IReadOnlyList<LxcImage> Parse(string text, string architecture) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split(';'))
            .Where(f => f.Length >= 4 && f[2] == architecture && f[3] == "default" && LxcRules.IsImage(f[0], f[1]))
            .GroupBy(f => (Distribution: f[0], Release: f[1]))
            .Select(g => new LxcImage(g.Key.Distribution, g.Key.Release, g.Max(f => f.Length > 4 ? f[4] : null)))
            .OrderBy(i => i.Distribution, StringComparer.Ordinal).ThenBy(i => i.Release, StringComparer.Ordinal)
            .ToList();
}

/// <summary>Fake mode: a short catalog, without any network access.</summary>
public sealed class FakeLxcImageSource : ILxcImageSource
{
    public Task<IReadOnlyList<LxcImage>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<LxcImage>>(
        [new("alpine", "3.24"), new("debian", "bookworm"), new("debian", "trixie"), new("ubuntu", "noble"), new("ubuntu", "resolute")]);
}

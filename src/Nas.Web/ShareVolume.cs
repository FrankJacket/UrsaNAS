namespace Nas.Web;

/// <summary>A volume a share can be made on. <paramref name="Value"/> is what the share stores: the dataset, or the folder where the disk is mounted.</summary>
public sealed record ShareVolume(string Value, string Label, string? Fs)
{
    /// <summary>Prefix of the value of a volume that is a disk: what follows is the folder where it is mounted.</summary>
    public const string DiskPrefix = "__disk:";
}

using Nas.Contracts;
using Xunit;

namespace Nas.Agent.Tests;

public class VolumeTests
{
    static DiskInfo Disk(string name, string? memberOf = null) => new(name, "/dev/" + name, 100, null, null, null, [], MemberOf: memberOf);

    [Fact]
    public void Un_disque_monte_est_un_volume_disque_seul()
    {
        var v = Assert.Single(VolumeBuilder.Build([Disk("sdb")], [new BackupTarget("/storage/data", "/dev/sdb1", "ext4", 100, 40, null, false, "Data")], [], []));
        Assert.Equal("Data", v.Name);
        Assert.Equal(VolumeKinds.Disk, v.Kind);
        Assert.Equal(["/dev/sdb1"], v.Devices);
    }

    [Fact]
    public void Un_btrfs_sur_deux_disques_est_un_seul_volume_avec_ses_membres()
    {
        var disks = new[] { Disk("sda", "/storage/mirror"), Disk("sdb", "/storage/mirror"), Disk("sdc") };
        var v = Assert.Single(VolumeBuilder.Build(disks, [new BackupTarget("/storage/mirror", "/dev/sda", "btrfs", 254, 126, null)], [], []));
        Assert.Equal(VolumeKinds.Btrfs, v.Kind);
        Assert.Equal(["/dev/sda", "/dev/sdb"], v.Devices);
        Assert.Equal(254, v.TotalBytes);
    }

    [Fact]
    public void Les_jeux_de_donnees_zfs_sont_des_volumes_sans_ceux_du_nas_ni_les_racines_dupliquees()
    {
        var pool = new PoolInfo("tank", "ONLINE", 100, 10, 90, "", "", [new("tank", "ONLINE", "0", "0", "0", 0), new("/dev/sdb1", "ONLINE", "0", "0", "0", 1)]);
        DatasetInfo Ds(string n, string mp) => new(n, 10, 90, 10, mp);
        var volumes = VolumeBuilder.Build([], [new BackupTarget("/srv/zfs/tank", null, "zfs", 100, 90, null, false, "tank")], [pool],
            [Ds("tank", "/srv/zfs/tank"), Ds("tank/photos", "/srv/zfs/tank/photos"), Ds("tank/ursanas-lxc", "/srv/zfs/tank/ursanas-lxc"), Ds("tank/ursanas-lxc/web", "/srv/zfs/tank/ursanas-lxc/web"), Ds("tank/raw", "none")]);
        Assert.Equal(["tank/photos"], volumes.Select(v => v.Name)); // the root of the pool is not a volume
        Assert.All(volumes, v => Assert.Equal(VolumeKinds.Zfs, v.Kind));
        Assert.Equal(["/dev/sdb1"], volumes[0].Devices);
        Assert.Equal("ONLINE", volumes[0].Health);
    }
}

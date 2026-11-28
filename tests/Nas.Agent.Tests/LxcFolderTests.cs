using Nas.Agent.Services;
using Nas.Contracts;

namespace Nas.Agent.Tests;

public class LxcMountLineTests
{
    static LxcMount Mount(string target, bool readOnly, string path, string mountPoint = "/", string place = "photos") =>
        new(target, readOnly, mountPoint, place, path);

    [Fact]
    public void An_unprivileged_mount_maps_the_ids_and_forbids_devices_and_setuid()
    {
        Assert.Equal("lxc.mount.entry = /srv/nas/photos mnt/photos none bind,ro,idmap=container,nosuid,nodev,create=dir 0 0",
            LxcParser.MountLine(Mount("/mnt/photos", true, "/srv/nas/photos"), privileged: false));
        Assert.Equal("lxc.mount.entry = /srv/nas/photos mnt/photos none bind,nosuid,nodev,create=dir 0 0",
            LxcParser.MountLine(Mount("/mnt/photos", false, "/srv/nas/photos"), privileged: true));
    }

    [Fact]
    public void Spaces_and_backslashes_cannot_add_fields_to_the_line()
    {
        var line = LxcParser.MountLine(Mount("/mnt/my data", false, "/mnt/my disk\\040x"), privileged: true);
        Assert.StartsWith("lxc.mount.entry = /mnt/my\\040disk\\134040x mnt/my\\040data none ", line);
    }

    [Fact]
    public void A_folder_is_read_back_and_removed_without_touching_other_mounts()
    {
        string[] config = ["lxc.mount.entry = proc proc proc defaults 0 0", "# a comment"];
        var photos = Mount("/mnt/my photos", true, "/srv/nas/photos/2026");
        var other = Mount("/mnt/d", false, "/mnt/d/media", "/mnt/d", "/mnt/d");
        var two = LxcParser.AddMount(LxcParser.AddMount(config, photos, false), other, false);

        Assert.Equal([photos, other], LxcParser.Mounts(two));
        var left = LxcParser.RemoveMount(two, "/mnt/my photos");
        Assert.Equal(other, Assert.Single(LxcParser.Mounts(left)));
        Assert.Equal(config, LxcParser.RemoveMount(left, "/mnt/d"));
    }

    [Fact]
    public void The_start_at_boot_waits_for_the_disks_of_the_folders()
    {
        var text = LxcService.DropIn("/var/lib/lxc/web/rootfs", ["/mnt/my disk", "relative"]);
        Assert.Contains("RequiresMountsFor=\"/var/lib/lxc/web/rootfs\"\n", text);
        Assert.Contains("RequiresMountsFor=\"/mnt/my disk\"\n", text);
        Assert.DoesNotContain("relative", text);
    }
}

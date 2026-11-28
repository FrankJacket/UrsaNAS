using Nas.Agent.Services;
using Nas.Contracts;
using Nas.Web;

namespace Nas.Agent.Tests;

public class NasPathTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("  /srv/nas/photos/ ", "/srv/nas/photos")]
    [InlineData("/", "/")]
    [InlineData("//", "/")]
    [InlineData("my-volume", "my-volume")]
    public void A_typed_path_is_tidied(string? typed, string expected) => Assert.Equal(expected, NasPaths.Normalize(typed));

    static readonly (string, string)[] Places =
        [("photos", "/srv/nas/photos"), ("disk", "/mnt/extpart"), ("inside", "/mnt/extpart/data"), ("/mnt/extpart", "/mnt/extpart")];

    [Theory]
    [InlineData("/srv/nas/photos", "photos", "")]
    [InlineData("/srv/nas/photos/2026/june", "photos", "2026/june")]
    [InlineData("/mnt/extpart/data/x", "inside", "x")] // the deepest root
    [InlineData("/mnt/extpart/other", "disk", "other")] // a share before the drive with the same root
    public void A_folder_is_found_in_its_share_or_drive(string path, string place, string relative) =>
        Assert.Equal(new FolderPick(place, relative), NasPaths.Locate(path, Places));

    [Theory]
    [InlineData("/srv/nas")]
    [InlineData("/srv/nas/photos2")]
    [InlineData("/etc")]
    public void A_folder_outside_the_shares_and_drives_has_no_place(string path) => Assert.Null(NasPaths.Locate(path, Places));

    [Fact]
    public void The_NAS_tells_folders_files_and_missing_paths_apart()
    {
        var dir = Directory.CreateTempSubdirectory("ursanas-path-").FullName;
        try
        {
            File.WriteAllText(dir + "/a.conf", "x");
            Assert.Equal(new PathInfo(true, true), DiskFilesService.Inspect(dir));
            Assert.Equal(new PathInfo(true, false), DiskFilesService.Inspect(dir + "/a.conf"));
            Assert.Equal(new PathInfo(false, false), DiskFilesService.Inspect(dir + "/missing"));
            Assert.Equal(new PathInfo(false, false), DiskFilesService.Inspect("relative"));
            Assert.Equal(new PathInfo(false, false), DiskFilesService.Inspect(null));
        }
        finally { Directory.Delete(dir, true); }
    }
}

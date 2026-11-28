using System.Diagnostics;
using Nas.Agent.Services;
using Nas.Contracts;

namespace Nas.Agent.Tests;

public class LxcInfoTests : IDisposable
{
    readonly string _dir = Directory.CreateTempSubdirectory("ursanas-lxc-info-").FullName.Replace((char)92, '/');
    string Root => _dir + "/rootfs";

    public LxcInfoTests()
    {
        Directory.CreateDirectory(Root + "/etc");
        Directory.CreateDirectory(Root + "/usr/lib");
        File.WriteAllText(_dir + "/secret", "ID=secret\n"); // outside the container
    }

    public void Dispose() => Directory.Delete(_dir, true);

    [Theory]
    [InlineData("PRETTY_NAME=\"Debian GNU/Linux 13 (trixie)\"\nVERSION_ID=\"13\"\nVERSION_CODENAME=trixie\nID=debian\n", "debian trixie")]
    [InlineData("ID=alpine\r\nVERSION_ID=3.22.1\r\n", "alpine 3.22.1")]
    [InlineData("ID='arch'\n", "arch")]
    [InlineData("ID=<script>\nVERSION_ID=1\n", null)]
    [InlineData("VERSION_ID=1\n", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void The_distribution_comes_from_the_os_release_file(string? text, string? expected) =>
        Assert.Equal(expected, LxcParser.Distribution(text));

    [Fact]
    public void A_control_group_value_is_read_by_its_name()
    {
        var text = "usage_usec 1500\nuser_usec 1000\n";
        Assert.Equal(1500, LxcParser.Stat(text, "usage_usec"));
        Assert.Null(LxcParser.Stat(text, "usec"));
        Assert.Null(LxcParser.Stat(null, "usage_usec"));
    }

    [Fact]
    public void The_processor_use_is_counted_like_docker_does()
    {
        var before = new LxcStats("web", 1_000_000, 10_000, 0);
        // Ten seconds of processor time in five seconds: two whole processors.
        Assert.Equal(200, LxcRules.CpuPercent(before, new("web", 11_000_000, 15_000, 0)));
        Assert.Null(LxcRules.CpuPercent(null, before));
        Assert.Null(LxcRules.CpuPercent(before, before));
        Assert.Null(LxcRules.CpuPercent(before, new("web", 10, 15_000, 0))); // restarted in between
    }

    // The reading relies on the Linux kernel: these tests have nothing to check elsewhere.

    [Theory]
    [InlineData("../usr/lib/os-release")] // the usual link
    [InlineData("/usr/lib/os-release")]   // absolute: from the container's root
    public void A_link_is_followed_inside_the_container(string link)
    {
        if (!OperatingSystem.IsLinux()) return;
        File.WriteAllText(Root + "/usr/lib/os-release", "ID=debian\n");
        File.CreateSymbolicLink(Root + "/etc/os-release", link);
        Assert.Equal("ID=debian\n", ContainerFile.Read(Root, "etc/os-release"));
    }

    [Theory]
    [InlineData("../../secret")]
    [InlineData("../../../../../../etc/passwd")]
    [InlineData("{dir}/secret")]
    [InlineData("/proc/self/environ")]
    public void A_link_never_leads_outside_the_container(string link)
    {
        if (!OperatingSystem.IsLinux()) return;
        File.CreateSymbolicLink(Root + "/etc/os-release", link.Replace("{dir}", _dir));
        Assert.Null(ContainerFile.Read(Root, "etc/os-release"));
    }

    [Fact]
    public void A_folder_replaced_by_a_link_does_not_lead_outside_either()
    {
        if (!OperatingSystem.IsLinux()) return;
        Directory.Delete(Root + "/etc");
        Directory.CreateSymbolicLink(Root + "/etc", "../..");
        Assert.Null(ContainerFile.Read(Root, "etc/secret"));
    }

    [Fact]
    public async Task A_pipe_in_place_of_the_file_does_not_block()
    {
        if (!OperatingSystem.IsLinux()) return;
        using (var p = Process.Start("mkfifo", [Root + "/etc/os-release"])) p.WaitForExit();
        var reading = Task.Run(() => ContainerFile.Read(Root, "etc/os-release"));
        Assert.Same(reading, await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(5))));
        Assert.True(string.IsNullOrEmpty(await reading));
    }

    [Fact]
    public void Only_the_beginning_of_a_large_file_is_read()
    {
        if (!OperatingSystem.IsLinux()) return;
        File.WriteAllText(Root + "/etc/os-release", new string('a', 100_000));
        Assert.Equal(100, ContainerFile.Read(Root, "etc/os-release", 100)!.Length);
        Assert.Null(ContainerFile.Read(Root, "etc/missing"));
        Assert.Null(ContainerFile.Read(Root + "/missing", "etc/os-release"));
    }
}

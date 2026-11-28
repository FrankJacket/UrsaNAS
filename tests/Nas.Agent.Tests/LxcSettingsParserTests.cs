using Nas.Agent.Services;
using Nas.Contracts;

namespace Nas.Agent.Tests;

public class LxcSettingsParserTests
{
    [Fact]
    public void The_settings_written_in_a_configuration_are_read()
    {
        var c = LxcParser.Config(["# ursanas.managed = true", "lxc.net.0.hwaddr = 00:16:3e:aa:bb:cc", "lxc.cgroup2.memory.max = 512M",
            "lxc.cgroup2.cpu.max = 200000 100000", "lxc.start.auto = 1"]);
        Assert.Equal((true, "00:16:3e:aa:bb:cc", (int?)512, (int?)2, true), (c.Managed, c.Mac, c.MemoryMb, c.Cpus, c.StartAuto));
        var plain = LxcParser.Config(["lxc.start.auto = 0"]);
        Assert.Equal((false, (string?)null, (int?)null, (int?)null, false), (plain.Managed, plain.Mac, plain.MemoryMb, plain.Cpus, plain.StartAuto));
    }

    [Theory]
    [InlineData("max", null)]
    [InlineData("", null)]
    [InlineData("junk", null)]
    [InlineData("536870912", 512)]
    [InlineData("512M", 512)]
    [InlineData("1g", 1024)]
    [InlineData("1025K", 2)]
    public void A_memory_limit_is_read_in_megabytes(string value, int? expected) => Assert.Equal(expected, LxcParser.MemoryMb(value));

    [Theory]
    [InlineData("max 100000", null)]
    [InlineData("", null)]
    [InlineData("200000 100000", 2)]
    [InlineData("150000 100000", 2)]
    [InlineData("50000", 1)]
    public void A_processor_limit_is_read_as_a_number_of_processors(string value, int? expected) => Assert.Equal(expected, LxcParser.Cpus(value));

    [Fact]
    public void Changing_a_key_keeps_every_other_line_in_place()
    {
        string[] lines = ["# note", "a = 1", "b = 2", "a = 3", "c = 4"];
        Assert.Equal(["# note", "a = 9", "b = 2", "c = 4"], LxcParser.Set(lines, "a", "9"));
        Assert.Equal(["# note", "b = 2", "c = 4"], LxcParser.Set(lines, "a", null));
        Assert.Equal(["# note", "a = 1", "b = 2", "a = 3", "c = 4", "d = 5"], LxcParser.Set(lines, "d", "5"));
    }

    [Theory]
    [InlineData(63, null, null, false)]
    [InlineData(64, 1, 1, true)]
    [InlineData(null, 0, null, false)]
    [InlineData(null, null, 0, false)]
    [InlineData(null, null, null, true)]
    public void Limits_have_a_minimum(int? memory, int? cpus, int? size, bool valid) =>
        Assert.Equal(valid, LxcRules.ValidateSettings(new(false, memory, cpus, null, size)) is null);

    [Fact]
    public void The_boot_dependencies_name_the_folder_of_the_container_safely()
    {
        var text = LxcService.DropIn("/mnt/my disk%1/ursanas-lxc/web/rootfs");
        Assert.Contains("After=network-online.target openvswitch-switch.service networking.service zfs-mount.service\n", text);
        Assert.Contains("RequiresMountsFor=\"/mnt/my disk%%1/ursanas-lxc/web/rootfs\"\n", text);
        Assert.DoesNotContain("RequiresMountsFor", LxcService.DropIn("/x\nExecStart=/bin/sh"));
        Assert.DoesNotContain("RequiresMountsFor", LxcService.DropIn(""));
    }
}

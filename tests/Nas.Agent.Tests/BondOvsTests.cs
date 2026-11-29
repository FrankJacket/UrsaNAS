using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Nas.Agent.Services;
using Nas.Contracts;

namespace Nas.Agent.Tests;

/// <summary>Une agrégation de liens devient la sortie d'un pont Open vSwitch (et inversement).</summary>
public class BondOvsTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "ursanas-bondovs-" + Guid.NewGuid().ToString("N"));

    public BondOvsTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    string P(string p) => Path.Combine(root, p.TrimStart('/'));

    const string Eth0 = """{"ifname":"eth0","flags":["UP","LOWER_UP"],"mtu":1500,"link_type":"ether","address":"00:15:5d:00:aa:01","master":"bond0","addr_info":[]}""";
    const string Eth1 = """{"ifname":"eth1","flags":["UP","LOWER_UP"],"mtu":1500,"link_type":"ether","address":"00:15:5d:00:aa:01","master":"bond0","addr_info":[]}""";
    const string BondFree = """{"ifname":"bond0","flags":["UP","LOWER_UP"],"mtu":1500,"link_type":"ether","address":"00:15:5d:00:aa:01","linkinfo":{"info_kind":"bond"},"addr_info":[{"family":"inet","local":"192.168.1.50","prefixlen":24,"scope":"global"}]}""";
    const string BondPort = """{"ifname":"bond0","flags":["UP","LOWER_UP"],"mtu":1500,"link_type":"ether","address":"00:15:5d:00:aa:01","master":"ovs-system","linkinfo":{"info_kind":"bond"},"addr_info":[]}""";
    const string Bridge = """{"ifname":"ovsbr0","flags":["UP","LOWER_UP"],"mtu":1500,"link_type":"ether","address":"00:15:5d:00:aa:01","linkinfo":{"info_kind":"openvswitch"},"addr_info":[{"family":"inet","local":"192.168.1.50","prefixlen":24,"scope":"global"}]}""";
    const string Route4 = """[{"dst":"default","gateway":"192.168.1.1","dev":"%DEV%","metric":100}]""";
    const string Neighbor = """[{"dst":"192.168.1.1","dev":"%DEV%","lladdr":"aa:bb:cc:dd:ee:01","state":["REACHABLE"]}]""";

    static readonly NetEditRequest BondReq = new("bond0",
        new NetIpConfig("manual", "192.168.1.50", "255.255.255.0", "192.168.1.1", "auto", []),
        new NetIpConfig("auto", null, null, null, "auto", []));

    bool BridgeInPlace() => File.Exists(P("/etc/netplan/90-ursanas-ovs-ovsbr0.yaml")) || File.Exists(P("/etc/network/interfaces.d/ursanas-ovs-ovsbr0"));

    // On ifupdown, the aggregation is gone once no file defines it: its first card then has the address.
    bool BondRemoved() => !BridgeInPlace() && File.Exists(P("/sbin/ifup"))
        && !Directory.GetFiles(P("/etc/network"), "*", SearchOption.AllDirectories).Any(f => File.ReadAllText(f).Contains("iface bond0 ", StringComparison.Ordinal));

    (NetworkChangeService Svc, FakeRunner Runner) Make()
    {
        var runner = new FakeRunner
        {
            Handler = c =>
            {
                var removed = BondRemoved();
                var dev = BridgeInPlace() ? "ovsbr0" : removed ? "eth0" : "bond0";
                if (c.File == "ovs-vsctl")
                {
                    if (c.Args.Contains("list-br")) return new CommandResult(0, BridgeInPlace() ? "ovsbr0\n" : "", "");
                    if (c.Args.Contains("list-ports")) return new CommandResult(0, BridgeInPlace() ? "bond0\n" : "", "");
                    return new CommandResult(0, "", "");
                }
                if (c.File == "ip" && c.Args.Contains("neigh")) return new CommandResult(0, Neighbor.Replace("%DEV%", dev), "");
                if (c.File == "ip" && c.Args.Contains("route")) return new CommandResult(0, c.Args.Contains("-4") ? Route4.Replace("%DEV%", dev) : "[]", "");
                if (c.File == "ip" && c.Args.Contains("addr") && c.Args.Contains("show"))
                    return new CommandResult(0, "[" + (removed ? BondFree.Replace("bond0", "eth0").Replace("\"linkinfo\":{\"info_kind\":\"bond\"},", "")
                        : Eth0 + "," + Eth1 + "," + (BridgeInPlace() ? BondPort + "," + Bridge : BondFree)) + "]", "");
                return new CommandResult(0, "[]", "");
            },
        };
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Network:Root"] = root, ["Network:PendingFile"] = P("/state/pending.json"), ["Network:SysClassNet"] = P("/sys/class/net"),
            ["Network:ResolvConf:0"] = P("/none"), ["Network:VerifySeconds"] = "1", ["Network:VerifyPollMs"] = "50",
            ["Network:BackupDir"] = P("/backup"),
        }).Build();
        return (new NetworkChangeService(runner, new NetworkService(runner, cfg), cfg, NullLogger<NetworkChangeService>.Instance), runner);
    }

    [Fact]
    public async Task NetplanBondBecomesThePortOfANewBridgeAndComesBack()
    {
        Directory.CreateDirectory(P("/etc/netplan"));
        Directory.CreateDirectory(P("/usr/sbin"));
        File.WriteAllText(P("/usr/sbin/netplan"), "");
        File.WriteAllText(P("/etc/netplan/90-ursanas-bond-bond0.yaml"), NetplanConfig.GenerateBond(BondReq, ["eth0", "eth1"], "active-backup", "00:15:5d:00:aa:01"));
        var (svc, runner) = Make();

        await svc.UplinkAsync(new OvsUplinkRequest(true, "bond0"));
        var ovs = File.ReadAllText(P("/etc/netplan/90-ursanas-ovs-ovsbr0.yaml"));
        Assert.Contains("  bonds:\n    bond0:\n      dhcp4: false", ovs);
        Assert.Contains("interfaces: [bond0]", ovs);
        Assert.Contains("192.168.1.50/24", ovs);
        var bond = File.ReadAllText(P("/etc/netplan/90-ursanas-bond-bond0.yaml"));
        Assert.DoesNotContain("addresses", bond);
        Assert.Contains("mode: active-backup", bond);   // l'agrégation elle-même reste

        // tant que l'agrégation est un port, elle ne peut pas être retirée
        await Assert.ThrowsAsync<OperationException>(() => svc.BondAsync(new BondRequest(false, "bond0", [], "")));

        await svc.UplinkAsync(new OvsUplinkRequest(false, "ovsbr0"));
        Assert.False(File.Exists(P("/etc/netplan/90-ursanas-ovs-ovsbr0.yaml")));
        var back = File.ReadAllText(P("/etc/netplan/90-ursanas-bond0.yaml"));
        Assert.Contains("  bonds:\n    bond0:", back);
        Assert.Contains("192.168.1.50/24", back);
        Assert.Contains(runner.Calls, c => c.File == "ovs-vsctl" && c.Args.SequenceEqual(["--if-exists", "del-br", "ovsbr0"]));
    }

    [Fact]
    public async Task IfupdownBondKeepsItsOptionsWhileItIsAPort()
    {
        Directory.CreateDirectory(P("/etc/network/interfaces.d"));
        Directory.CreateDirectory(P("/sbin"));
        File.WriteAllText(P("/sbin/ifup"), "");
        File.WriteAllText(P("/etc/network/interfaces"), "source /etc/network/interfaces.d/*\n\nauto lo\niface lo inet loopback\n");
        File.WriteAllText(P("/etc/network/interfaces.d/ursanas-bond-bond0"), IfupdownConfig.GenerateBond(BondReq, ["eth0", "eth1"], "active-backup", "00:15:5d:00:aa:01"));
        var (svc, _) = Make();

        await svc.UplinkAsync(new OvsUplinkRequest(true, "bond0"));
        var ovs = File.ReadAllText(P("/etc/network/interfaces.d/ursanas-ovs-ovsbr0"));
        Assert.Contains("iface bond0 inet manual\n    bond-slaves eth0 eth1\n    bond-mode active-backup\n    bond-miimon 100\n    hwaddress ether 00:15:5d:00:aa:01\n    ovs_bridge ovsbr0", ovs);
        var bond = File.ReadAllText(P("/etc/network/interfaces.d/ursanas-bond-bond0"));
        Assert.DoesNotContain("iface bond0 inet", bond);
        Assert.Contains("iface eth0 inet manual\n    bond-master bond0", bond);   // les membres restent

        await svc.UplinkAsync(new OvsUplinkRequest(false, "ovsbr0"));
        // One block again, as when the aggregation was created: no second file.
        Assert.False(File.Exists(P("/etc/network/interfaces.d/ursanas-bond0")));
        var back = File.ReadAllText(P("/etc/network/interfaces.d/ursanas-bond-bond0"));
        Assert.StartsWith("# ursanas-bond bond0 eth0,eth1\n", back);
        Assert.Contains("auto bond0\niface bond0 inet static\n    bond-slaves eth0 eth1\n    bond-mode active-backup", back);
        Assert.Contains("hwaddress ether 00:15:5d:00:aa:01", back);
        Assert.Contains("address 192.168.1.50/24", back);
        Assert.Contains("iface eth1 inet manual\n    bond-master bond0\n# end ursanas-bond bond0", back);
    }

    const string Main = "source /etc/network/interfaces.d/*\n\nauto lo\niface lo inet loopback\n";

    void Ifupdown(string main = Main)
    {
        Directory.CreateDirectory(P("/etc/network/interfaces.d"));
        Directory.CreateDirectory(P("/sbin"));
        File.WriteAllText(P("/sbin/ifup"), "");
        File.WriteAllText(P("/etc/network/interfaces"), main);
    }

    string[] NetworkFiles() => [P("/etc/network/interfaces"), .. Directory.GetFiles(P("/etc/network/interfaces.d"))];
    string AllNetworkText() => string.Join('\n', NetworkFiles().Select(File.ReadAllText));
    int Count(string line) => AllNetworkText().Split('\n').Count(l => l == line);

    [Fact]
    public async Task The_port_of_a_bridge_is_only_started_by_the_bridge()
    {
        Ifupdown();
        File.WriteAllText(P("/etc/network/interfaces.d/ursanas-bond-bond0"), IfupdownConfig.GenerateBond(BondReq, ["eth0", "eth1"], "802.3ad", "00:15:5d:00:aa:01"));
        var (svc, _) = Make();

        await svc.UplinkAsync(new OvsUplinkRequest(true, "bond0"));

        Assert.Equal(0, Count("auto bond0"));
        Assert.Equal(1, Count("auto ovsbr0"));
        Assert.Equal(1, Count("allow-ovsbr0 bond0"));
    }

    [Fact]
    public async Task An_aggregation_that_was_a_port_keeps_its_mode_when_it_is_edited_and_leaves_nothing_when_removed()
    {
        Ifupdown();
        File.WriteAllText(P("/etc/network/interfaces.d/ursanas-bond-bond0"), IfupdownConfig.GenerateBond(BondReq, ["eth0", "eth1"], "802.3ad", "00:15:5d:00:aa:01"));
        var (svc, _) = Make();
        await svc.UplinkAsync(new OvsUplinkRequest(true, "bond0"));
        await svc.UplinkAsync(new OvsUplinkRequest(false, "ovsbr0"));
        Assert.Equal(1, Count("    bond-mode 802.3ad"));

        await svc.BondAsync(new BondRequest(false, "bond0", [], ""));

        Assert.DoesNotContain("iface bond0", AllNetworkText());
        Assert.DoesNotContain("bond-", AllNetworkText().Replace("ursanas-bond", ""));
        Assert.Contains("iface eth0 inet static", AllNetworkText());
    }

    // As earlier versions left it after the bridge was removed: the members in the block, the addressing in a second file.
    void SplitBond()
    {
        Ifupdown();
        File.WriteAllText(P("/etc/network/interfaces.d/ursanas-bond-bond0"),
            "# ursanas-bond bond0 eth0,eth1\n# Written by UrsaNAS.\nauto bond0\niface eth0 inet manual\n    bond-master bond0\n\niface eth1 inet manual\n    bond-master bond0\n# end ursanas-bond bond0\n");
        File.WriteAllText(P("/etc/network/interfaces.d/ursanas-bond0"),
            "# Written by UrsaNAS.\niface bond0 inet static\n    bond-slaves eth0 eth1\n    bond-mode balance-alb\n    address 192.168.1.50/24\niface bond0 inet6 auto\n");
    }

    [Fact]
    public async Task Editing_an_aggregation_left_in_two_files_makes_it_whole_again()
    {
        SplitBond();
        var (svc, _) = Make();

        await svc.EditAsync(BondReq);

        Assert.False(File.Exists(P("/etc/network/interfaces.d/ursanas-bond0")));
        Assert.Equal(1, Count("iface bond0 inet static"));
        Assert.Equal(1, Count("auto bond0"));
        Assert.Equal(1, Count("    bond-mode balance-alb"));
    }

    [Fact]
    public async Task Removing_an_aggregation_left_in_two_files_leaves_nothing_of_it()
    {
        SplitBond();
        var (svc, _) = Make();

        await svc.BondAsync(new BondRequest(false, "bond0", [], ""));

        Assert.False(File.Exists(P("/etc/network/interfaces.d/ursanas-bond0")));
        Assert.DoesNotContain("iface bond0", AllNetworkText());
    }

    [Fact]
    public async Task Bridges_made_before_are_repaired_once_with_a_copy_of_the_file()
    {
        const string before = "source /etc/network/interfaces.d/*\n\nauto lo eth0 eth3\niface lo inet loopback\n\n# The primary network interface\nallow-hotplug eth0";
        Ifupdown(before);
        var bridge = IfupdownConfig.GenerateOvsBridge(BondReq with { Iface = "ovsbr0" }, "eth0", null);
        File.WriteAllText(P("/etc/network/interfaces.d/ursanas-ovs-ovsbr0"), bridge);
        var (svc, runner) = Make();

        await svc.RepairBridgePortsAsync();
        await svc.RepairBridgePortsAsync();

        Assert.Equal("source /etc/network/interfaces.d/*\n\nauto lo eth3\niface lo inet loopback\n\n# The primary network interface",
            File.ReadAllText(P("/etc/network/interfaces")));
        Assert.Equal(bridge, File.ReadAllText(P("/etc/network/interfaces.d/ursanas-ovs-ovsbr0")));
        Assert.Equal(before, File.ReadAllText(Assert.Single(Directory.GetFiles(P("/backup")))));
        Assert.Empty(runner.Calls); // the network is not touched
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nothing_is_repaired_without_a_bridge_of_ours_or_during_a_change(bool pending)
    {
        const string main = Main + "\nallow-hotplug eth0\niface eth0 inet manual\n    ovs_bridge handmade\n";
        Ifupdown(main);
        if (pending)
        {
            File.WriteAllText(P("/etc/network/interfaces.d/ursanas-ovs-ovsbr0"), IfupdownConfig.GenerateOvsBridge(BondReq with { Iface = "ovsbr0" }, "eth0", null));
            Directory.CreateDirectory(P("/state"));
            File.WriteAllText(P("/state/pending.json"), "{}");
        }
        var (svc, _) = Make();

        await svc.RepairBridgePortsAsync();

        Assert.Equal(main, File.ReadAllText(P("/etc/network/interfaces")));
        Assert.False(Directory.Exists(P("/backup")));
    }
}

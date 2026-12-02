using Nas.Agent.Services;
using Nas.Contracts;

namespace Nas.Agent.Tests;

public class LxcIpRulesTests
{
    static SetLxcIpRequest Fixed(string? address = "192.168.1.50", int? prefix = 24, string? gateway = "192.168.1.1", params string[] dns) =>
        new(true, address, prefix, gateway, dns);

    [Fact]
    public void DHCP_needs_nothing_else_and_a_good_fixed_setting_is_accepted()
    {
        Assert.Null(LxcRules.ValidateIp(new(false, null, null, null, null)));
        Assert.Null(LxcRules.ValidateIp(Fixed(dns: ["1.1.1.1", "192.168.1.1"])));
        Assert.Null(LxcRules.ValidateIp(Fixed(gateway: null)));
        Assert.Null(LxcRules.ValidateIp(Fixed(gateway: "")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("192.168.1")]
    [InlineData("192.168.1.256")]
    [InlineData("192.168.01.5")]
    [InlineData("192.168.1.5.6")]
    [InlineData("192.168.1.5 ")]
    [InlineData("a.b.c.d")]
    [InlineData("0.0.0.5")]
    [InlineData("127.0.0.1")]
    [InlineData("224.0.0.5")]
    [InlineData("255.255.255.255")]
    [InlineData("192.168.1.0")]   // the network itself, with a /24
    [InlineData("192.168.1.255")] // its broadcast address
    public void A_bad_address_is_refused(string? address) => Assert.NotNull(LxcRules.ValidateIp(Fixed(address)));

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(32)]
    [InlineData(-1)]
    public void A_bad_prefix_is_refused(int? prefix) => Assert.NotNull(LxcRules.ValidateIp(Fixed(prefix: prefix)));

    [Theory]
    [InlineData("192.168.2.1")] // another network
    [InlineData("192.168.1.50")] // the container itself
    [InlineData("192.168.1.255")]
    [InlineData("192.168.1")]
    public void A_gateway_must_be_another_address_of_the_same_network(string gateway) =>
        Assert.NotNull(LxcRules.ValidateIp(Fixed(gateway: gateway)));

    [Fact]
    public void Name_servers_are_limited_and_checked()
    {
        Assert.NotNull(LxcRules.ValidateIp(Fixed(dns: ["1.1.1.1", "8.8.8.8", "9.9.9.9", "8.8.4.4"])));
        Assert.NotNull(LxcRules.ValidateIp(Fixed(dns: ["1.1.1.1", "1.1.1.1"])));
        Assert.NotNull(LxcRules.ValidateIp(Fixed(dns: ["dns.example.com"])));
        Assert.NotNull(LxcRules.ValidateIp(Fixed(dns: ["1.1.1.1\nnameserver 6.6.6.6"])));
        Assert.NotNull(LxcRules.ValidateIp(Fixed(dns: ["127.0.0.53"])));
    }
}

public class LxcNetworkFilesTests
{
    internal static string Show(LxcFixedIp? ip) => ip is null ? "none" : $"{ip.Cidr} via {ip.Gateway} dns {string.Join(',', ip.Dns)}";

    static readonly LxcFixedIp Ip = new("10.0.3.250", 24, "10.0.3.1", ["1.1.1.1", "10.0.3.1"]);

    [Theory]
    [InlineData(LxcNetStack.Networkd)]
    [InlineData(LxcNetStack.Netplan)]
    [InlineData(LxcNetStack.Ifupdown)]
    public void What_is_written_is_read_back_and_nothing_else_is(LxcNetStack stack)
    {
        Assert.Equal(Show(Ip), Show(LxcNetwork.Read(LxcNetwork.Fixed(stack, Ip))));
        var bare = Ip with { Gateway = null, Dns = [] };
        Assert.Equal(Show(bare), Show(LxcNetwork.Read(LxcNetwork.Fixed(stack, bare))));
        Assert.Null(LxcNetwork.Read(LxcNetwork.Dhcp(stack)));
        Assert.Null(LxcNetwork.Read(null));
    }

    [Fact]
    public void A_mark_that_is_not_one_of_ours_is_not_believed()
    {
        Assert.Equal("10.0.3.250/24 via  dns 1.1.1.1", Show(LxcNetwork.Read("# Written by UrsaNAS: address=10.0.3.250/24 gateway= dns=1.1.1.1\n# the rest\n")));
        Assert.Null(LxcNetwork.Read("# Written by UrsaNAS: address=300.0.0.1/24 gateway= dns=\n"));
        Assert.Null(LxcNetwork.Read("# Written by UrsaNAS: address=10.0.3.250/40 gateway= dns=\n"));
        Assert.Null(LxcNetwork.Read("# Written by UrsaNAS: address=10.0.3.250 gateway= dns=\n"));
        Assert.Null(LxcNetwork.Read("# Written by someone: address=10.0.3.250/24 gateway= dns=\n"));
    }

    [Fact]
    public void Each_system_gets_its_own_syntax()
    {
        Assert.Contains("[Network]\nAddress=10.0.3.250/24\nGateway=10.0.3.1\nDNS=1.1.1.1\nDNS=10.0.3.1\n", LxcNetwork.Fixed(LxcNetStack.Networkd, Ip));
        Assert.Contains("addresses: [10.0.3.250/24]\n      routes:\n        - to: default\n          via: 10.0.3.1\n      nameservers:\n        addresses: [1.1.1.1, 10.0.3.1]\n",
            LxcNetwork.Fixed(LxcNetStack.Netplan, Ip));
        Assert.Contains("iface eth0 inet static\n\taddress 10.0.3.250/24\n\tgateway 10.0.3.1\n", LxcNetwork.Fixed(LxcNetStack.Ifupdown, Ip));
        Assert.DoesNotContain("gateway", LxcNetwork.Fixed(LxcNetStack.Ifupdown, Ip with { Gateway = null }).Split('\n', 2)[1]);
        Assert.Equal("nameserver 1.1.1.1\nnameserver 10.0.3.1\n", LxcNetwork.Resolv(Ip).Split('\n', 2)[1]);
    }
}

public partial class LxcServiceTests
{
    string NetRoot => _dir + "/netroot";

    void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(NetRoot + "/" + path)!);
        File.WriteAllText(NetRoot + "/" + path, text);
    }

    string Text(string path) => File.ReadAllText(NetRoot + "/" + path);

    static string ShowIp(LxcIp ip) => !ip.Supported ? "unknown system" : !ip.Manual ? "supported, DHCP" : $"supported, fixed {ip.Address}/{ip.Prefix} via {ip.Gateway} dns {string.Join(',', ip.Dns)}";

    /// <summary>A container created by UrsaNAS whose files are in <see cref="NetRoot"/>.</summary>
    void NetContainer(string name = "web", params string[] more) =>
        Managed(name, ["lxc.rootfs.path = dir:" + NetRoot, .. more]);

    const string DebianDhcp = "[Match]\nName=eth0\n\n[Network]\nDHCP=true\n\n[DHCPv4]\nUseDomains=true\n";

    static SetLxcIpRequest Manual(string address = "10.0.3.250", string? gateway = "10.0.3.1", params string[] dns) =>
        new(true, address, 24, gateway, dns);

    static readonly SetLxcIpRequest Dhcp = new(false, null, null, null, null);

    [Fact]
    public async Task A_fixed_address_is_written_in_the_files_of_the_container_and_read_back()
    {
        Write("etc/systemd/network/eth0.network", DebianDhcp);
        NetContainer();
        Assert.Equal("supported, DHCP", ShowIp(await _svc.IpAsync("web")));

        await _svc.SetIpAsync("web", Manual(dns: ["1.1.1.1", "10.0.3.1"]));

        var written = Text("etc/systemd/network/eth0.network");
        Assert.Contains("Address=10.0.3.250/24\nGateway=10.0.3.1\nDNS=1.1.1.1\nDNS=10.0.3.1\n", written);
        Assert.DoesNotContain("DHCP", written);
        Assert.Equal(DebianDhcp, Text("etc/systemd/network/eth0.network.ursanas-orig"));
        Assert.Equal("supported, fixed 10.0.3.250/24 via 10.0.3.1 dns 1.1.1.1,10.0.3.1", ShowIp(await _svc.IpAsync("web")));
        // Nothing is left of the temporary file, and the network files of the container are not ours to touch otherwise.
        Assert.Equal(["eth0.network", "eth0.network.ursanas-orig"], Directory.GetFiles(NetRoot + "/etc/systemd/network").Select(Path.GetFileName).Order());
        if (OperatingSystem.IsLinux()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
            File.GetUnixFileMode(NetRoot + "/etc/systemd/network/eth0.network"));
    }

    [Fact]
    public async Task Going_back_to_DHCP_puts_the_original_file_back()
    {
        Write("etc/systemd/network/eth0.network", DebianDhcp);
        NetContainer();
        await _svc.SetIpAsync("web", Manual());
        // A second change keeps the first original: ours is never taken for it.
        await _svc.SetIpAsync("web", Manual("10.0.3.251", null));
        Assert.Equal(DebianDhcp, Text("etc/systemd/network/eth0.network.ursanas-orig"));
        Assert.Equal("supported, fixed 10.0.3.251/24 via  dns ", ShowIp(await _svc.IpAsync("web")));

        await _svc.SetIpAsync("web", Dhcp);

        Assert.Equal(DebianDhcp, Text("etc/systemd/network/eth0.network"));
        Assert.False(File.Exists(NetRoot + "/etc/systemd/network/eth0.network.ursanas-orig"));
        Assert.False((await _svc.IpAsync("web")).Manual);
    }

    [Fact]
    public async Task Without_an_original_the_default_of_the_system_is_written_for_DHCP()
    {
        Write("etc/netplan/10-lxc.yaml", "network:\n  version: 2\n  ethernets:\n    eth0:\n      dhcp4: true\n");
        NetContainer();
        await _svc.SetIpAsync("web", Manual(dns: ["1.1.1.1"]));
        Assert.Contains("addresses: [10.0.3.250/24]", Text("etc/netplan/10-lxc.yaml"));
        if (OperatingSystem.IsLinux()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(NetRoot + "/etc/netplan/10-lxc.yaml"));

        File.Delete(NetRoot + "/etc/netplan/10-lxc.yaml.ursanas-orig");
        await _svc.SetIpAsync("web", Dhcp);

        Assert.Contains("dhcp4: true", Text("etc/netplan/10-lxc.yaml"));
        Assert.False((await _svc.IpAsync("web")).Manual);
    }

    [Fact]
    public async Task A_file_the_user_wrote_is_left_alone_when_DHCP_is_chosen()
    {
        Write("etc/systemd/network/eth0.network", "[Match]\nName=eth0\n\n[Network]\nAddress=10.9.9.9/24\n");
        NetContainer();
        await _svc.SetIpAsync("web", Dhcp);
        Assert.Contains("10.9.9.9", Text("etc/systemd/network/eth0.network"));
        Assert.False(File.Exists(NetRoot + "/etc/systemd/network/eth0.network.ursanas-orig"));
    }

    [Fact]
    public async Task Alpine_keeps_its_name_servers_in_resolv_conf()
    {
        Write("etc/alpine-release", "3.22.1\n");
        Write("etc/network/interfaces", "auto eth0\niface eth0 inet dhcp\n");
        Write("etc/resolv.conf", "");
        NetContainer();

        await _svc.SetIpAsync("web", Manual(dns: ["1.1.1.1"]));

        Assert.Contains("iface eth0 inet static\n\taddress 10.0.3.250/24\n\tgateway 10.0.3.1\n", Text("etc/network/interfaces"));
        Assert.Contains("nameserver 1.1.1.1\n", Text("etc/resolv.conf"));

        await _svc.SetIpAsync("web", Dhcp);
        Assert.Equal("auto eth0\niface eth0 inet dhcp\n", Text("etc/network/interfaces"));
        Assert.Equal("", Text("etc/resolv.conf"));

        // Without a name server of its own, the original resolv.conf is put back.
        await _svc.SetIpAsync("web", Manual(dns: ["1.1.1.1"]));
        await _svc.SetIpAsync("web", Manual());
        Assert.Equal("", Text("etc/resolv.conf"));
    }

    [Fact]
    public async Task The_file_of_ifupdown_means_Alpine_only()
    {
        Write("etc/network/interfaces", "auto eth0\niface eth0 inet dhcp\n");
        NetContainer();
        Assert.False((await _svc.IpAsync("web")).Supported);
        await Assert.ThrowsAsync<OperationException>(() => _svc.SetIpAsync("web", Manual()));
        Assert.Equal("auto eth0\niface eth0 inet dhcp\n", Text("etc/network/interfaces"));
    }

    [Fact]
    public async Task A_running_container_and_a_container_made_elsewhere_are_not_changed()
    {
        Write("etc/systemd/network/eth0.network", DebianDhcp);
        NetContainer();
        _state = "RUNNING";
        await Assert.ThrowsAsync<OperationException>(() => _svc.SetIpAsync("web", Manual()));
        Assert.Equal(DebianDhcp, Text("etc/systemd/network/eth0.network"));

        _state = "STOPPED";
        Existing("other", "lxc.net.0.link = lxcbr0", "lxc.rootfs.path = dir:" + NetRoot);
        await Assert.ThrowsAsync<OperationException>(() => _svc.SetIpAsync("other", Manual()));
        await Assert.ThrowsAsync<OperationException>(() => _svc.SetIpAsync("web", Manual("999.1.1.1")));
        Assert.Equal(DebianDhcp, Text("etc/systemd/network/eth0.network"));
    }

    [Fact]
    public async Task A_link_in_the_container_never_leads_to_a_file_of_the_NAS()
    {
        if (!OperatingSystem.IsLinux()) return;
        var secret = _dir + "/secret.network";
        File.WriteAllText(secret, DebianDhcp);
        Directory.CreateDirectory(NetRoot + "/etc/systemd/network");
        File.CreateSymbolicLink(NetRoot + "/etc/systemd/network/eth0.network", secret);
        NetContainer();

        // Read inside the container, the link leads to a file that is not there: the system is unknown.
        Assert.False((await _svc.IpAsync("web")).Supported);
        await Assert.ThrowsAsync<OperationException>(() => _svc.SetIpAsync("web", Manual()));
        Assert.Equal(DebianDhcp, File.ReadAllText(secret));
    }

    [Fact]
    public async Task A_link_inside_the_container_is_followed_only_inside_it()
    {
        if (!OperatingSystem.IsLinux()) return;
        // /etc/systemd/network is a link to /usr/lib/network, as the root of the container sees it.
        Directory.CreateDirectory(NetRoot + "/usr/lib/network");
        File.WriteAllText(NetRoot + "/usr/lib/network/eth0.network", DebianDhcp);
        Directory.CreateDirectory(NetRoot + "/etc/systemd");
        Directory.CreateSymbolicLink(NetRoot + "/etc/systemd/network", "/usr/lib/network");
        // A file of the NAS at the same place, outside the container.
        Directory.CreateDirectory(_dir + "/usr/lib/network");
        File.WriteAllText(_dir + "/usr/lib/network/eth0.network", "outside");
        NetContainer();

        await _svc.SetIpAsync("web", Manual());

        Assert.Contains("Address=10.0.3.250/24", File.ReadAllText(NetRoot + "/usr/lib/network/eth0.network"));
        Assert.Equal("outside", File.ReadAllText(_dir + "/usr/lib/network/eth0.network"));
    }

    [Fact]
    public async Task A_link_in_place_of_the_file_is_replaced_and_not_followed()
    {
        if (!OperatingSystem.IsLinux()) return;
        // The file is a link to another file of the container: after the change, the link itself is a file of ours.
        Write("etc/real.network", DebianDhcp);
        Directory.CreateDirectory(NetRoot + "/etc/systemd/network");
        File.CreateSymbolicLink(NetRoot + "/etc/systemd/network/eth0.network", "/etc/real.network");
        NetContainer();

        await _svc.SetIpAsync("web", Manual());

        Assert.Equal(DebianDhcp, Text("etc/real.network"));
        Assert.Null(new FileInfo(NetRoot + "/etc/systemd/network/eth0.network").LinkTarget);
        Assert.Contains("Address=10.0.3.250/24", Text("etc/systemd/network/eth0.network"));
    }
}

public class LxcNetworkSuggestionTests
{
    const string Bridge = """[{"ifname":"br0","addr_info":[{"family":"inet","local":"192.168.84.177","prefixlen":24,"scope":"global"}]}]""";
    const string Routes = """[{"dst":"default","gateway":"192.168.84.3","dev":"br0"},{"dst":"default","gateway":"10.9.9.1","dev":"eth9"}]""";

    [Fact]
    public void A_bridge_gives_its_network_and_the_router_when_the_NAS_uses_it()
    {
        var n = LxcNetwork.NetworkOf(Bridge, Routes, "br0");
        Assert.Equal(new LxcIpNetwork("192.168.84.177", 24, "192.168.84.3"), n);
    }

    [Fact]
    public void A_bridge_that_is_not_the_default_route_has_no_router()
    {
        Assert.Null(LxcNetwork.NetworkOf(Bridge, Routes.Replace("br0", "eth0"), "br0")!.Gateway);
    }

    [Fact]
    public void The_private_network_is_routed_by_the_NAS_itself()
    {
        var json = Bridge.Replace("br0", "lxcbr0").Replace("192.168.84.177", "10.0.3.1");
        Assert.Equal(new LxcIpNetwork("10.0.3.1", 24, "10.0.3.1"), LxcNetwork.NetworkOf(json, "[]", "lxcbr0"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""[{"ifname":"br0","addr_info":[{"family":"inet","local":"169.254.1.1","prefixlen":16,"scope":"link"}]}]""")]
    public void No_address_means_no_suggestion(string addr) => Assert.Null(LxcNetwork.NetworkOf(addr, Routes, "br0"));

    [Fact]
    public void The_network_is_written_by_its_first_address_and_an_address_is_compared_to_it()
    {
        var n = new LxcIpNetwork("192.168.84.177", 24, "192.168.84.3");
        Assert.Equal("192.168.84.0/24", LxcRules.Subnet(n));
        Assert.True(LxcRules.InNetwork("192.168.84.52", 24, n));
        Assert.False(LxcRules.InNetwork("172.22.144.52", 24, n));
        Assert.False(LxcRules.InNetwork("192.168.85.52", null, n));
        Assert.True(LxcRules.InNetwork("192.168.85.52", 16, n));
        Assert.Null(LxcRules.InNetwork("192.168.8", 24, n));
        Assert.Null(LxcRules.InNetwork("192.168.84.52", 24, null));
    }
}

public class LxcSearchDomainTests
{
    static readonly LxcFixedIp Ip = new("192.168.84.52", 24, "192.168.84.3", ["192.168.84.3"], "fcote.local");

    [Theory]
    [InlineData("fcote.local", true)]
    [InlineData("home", true)]
    [InlineData("a-b.example.com", true)]
    [InlineData("", false)]
    [InlineData(".", false)]
    [InlineData("-bad.lan", false)]
    [InlineData("two words.lan", false)]
    [InlineData("a..b", false)]
    [InlineData("lan\nnameserver 6.6.6.6", false)]
    [InlineData("lan\n", false)]
    public void Only_a_plain_domain_is_accepted(string domain, bool good) => Assert.Equal(good, LxcRules.IsDomain(domain));

    [Fact]
    public void A_bad_domain_refuses_the_setting_and_no_domain_is_fine()
    {
        Assert.NotNull(LxcRules.ValidateIp(new SetLxcIpRequest(true, "192.168.1.50", 24, "192.168.1.1", [], "bad domain")));
        Assert.Null(LxcRules.ValidateIp(new SetLxcIpRequest(true, "192.168.1.50", 24, "192.168.1.1", [], "home.lan")));
        Assert.Null(LxcRules.ValidateIp(new SetLxcIpRequest(true, "192.168.1.50", 24, "192.168.1.1", [], null)));
    }

    [Theory]
    [InlineData(LxcNetStack.Networkd)]
    [InlineData(LxcNetStack.Netplan)]
    [InlineData(LxcNetStack.Ifupdown)]
    public void The_domain_is_read_back(LxcNetStack stack)
    {
        Assert.Equal("fcote.local", LxcNetwork.Read(LxcNetwork.Fixed(stack, Ip))!.Domain);
        Assert.Null(LxcNetwork.Read(LxcNetwork.Fixed(stack, Ip with { Domain = null }))!.Domain);
        // A file written before the domain existed has none.
        Assert.Null(LxcNetwork.Read("# Written by UrsaNAS: address=10.0.3.250/24 gateway= dns=1.1.1.1\n")!.Domain);
    }

    [Fact]
    public void Each_system_writes_the_domain_its_own_way()
    {
        Assert.Contains("DNS=192.168.84.3\nDomains=fcote.local\n", LxcNetwork.Fixed(LxcNetStack.Networkd, Ip));
        Assert.Contains("nameservers:\n        addresses: [192.168.84.3]\n        search: [fcote.local]\n", LxcNetwork.Fixed(LxcNetStack.Netplan, Ip));
        Assert.Contains("nameservers:\n        search: [fcote.local]\n", LxcNetwork.Fixed(LxcNetStack.Netplan, Ip with { Dns = [] }));
        Assert.Contains("search fcote.local\nnameserver 192.168.84.3\n", LxcNetwork.Resolv(Ip));
        Assert.DoesNotContain("Domains", LxcNetwork.Fixed(LxcNetStack.Networkd, Ip with { Domain = null }));
    }

    [Fact]
    public void The_domain_of_the_NAS_comes_from_its_resolver_files()
    {
        Assert.Equal("fcote.local", LxcNetwork.SearchDomain(["nameserver 127.0.0.53\nsearch fcote.local\n"]));
        Assert.Equal("fcote.local", LxcNetwork.SearchDomain(["search .\n", "domain fcote.local\nsearch other.lan"]));
        Assert.Equal("a.lan", LxcNetwork.SearchDomain(["search . a.lan b.lan"]));
        Assert.Null(LxcNetwork.SearchDomain(["nameserver 1.1.1.1\nsearch .\n", null]));
        Assert.Null(LxcNetwork.SearchDomain([]));
    }
}

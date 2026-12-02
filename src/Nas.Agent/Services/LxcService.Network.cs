using System.Text;
using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>The network files of the systems an image can bring. Each one configures the first card, <c>eth0</c>, by DHCP.</summary>
public enum LxcNetStack { Networkd, Netplan, Ifupdown }

/// <summary>A fixed IPv4 setting, as UrsaNAS writes it in the files of a container.</summary>
public sealed record LxcFixedIp(string Address, int Prefix, string? Gateway, IReadOnlyList<string> Dns, string? Domain = null)
{
    public string Cidr => Address + "/" + Prefix;
}

public static class LxcNetwork
{
    /// <summary>Starts the first line of every file UrsaNAS writes: the setting it holds is read back from there.</summary>
    public const string Mark = "# Written by UrsaNAS: ";

    public const string NetworkdFile = "etc/systemd/network/eth0.network", NetplanFile = "etc/netplan/10-lxc.yaml",
        InterfacesFile = "etc/network/interfaces", ResolvFile = "etc/resolv.conf", AlpineRelease = "etc/alpine-release";

    /// <summary>The file that holds the address, and the permissions it needs.</summary>
    public static (string Path, int Mode) FileOf(LxcNetStack stack) => stack switch
    {
        LxcNetStack.Netplan => (NetplanFile, 0x180), // netplan warns about a file others can read: 0600
        LxcNetStack.Ifupdown => (InterfacesFile, 0x1A4),
        _ => (NetworkdFile, 0x1A4), // 0644
    };

    public static string MarkLine(LxcFixedIp ip) =>
        Mark + $"address={ip.Cidr} gateway={ip.Gateway} dns={string.Join(',', ip.Dns)}" + (ip.Domain is null ? "" : $" domain={ip.Domain}");

    /// <summary>The setting a file written by UrsaNAS holds; null for any other file.</summary>
    public static LxcFixedIp? Read(string? text)
    {
        var first = text?.Split('\n', 2)[0].TrimEnd('\r');
        if (first is null || !first.StartsWith(Mark + "address=", StringComparison.Ordinal)) return null;
        string? address = null, gateway = null, dns = null, domain = null;
        foreach (var field in first[Mark.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = field.IndexOf('=');
            if (eq <= 0) continue;
            var value = field[(eq + 1)..];
            switch (field[..eq])
            {
                case "address": address = value; break;
                case "gateway": gateway = value; break;
                case "dns": dns = value; break;
                case "domain": domain = value; break;
            }
        }
        var cidr = address?.Split('/');
        if (cidr is not { Length: 2 } || !int.TryParse(cidr[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var prefix))
            return null;
        string[] servers = string.IsNullOrEmpty(dns) ? [] : dns.Split(',');
        var request = new SetLxcIpRequest(true, cidr[0], prefix, string.IsNullOrEmpty(gateway) ? null : gateway, servers, string.IsNullOrEmpty(domain) ? null : domain);
        // Whatever stands there must be something we could have written.
        return LxcRules.ValidateIp(request) is null ? new LxcFixedIp(cidr[0], prefix, request.Gateway, servers, request.Domain) : null;
    }

    /// <summary>The content of the file for a fixed address.</summary>
    public static string Fixed(LxcNetStack stack, LxcFixedIp ip)
    {
        var text = new StringBuilder(MarkLine(ip)).Append('\n');
        switch (stack)
        {
            case LxcNetStack.Netplan:
                text.Append("network:\n  version: 2\n  ethernets:\n    eth0:\n      addresses: [").Append(ip.Cidr).Append("]\n");
                if (ip.Gateway is not null) text.Append("      routes:\n        - to: default\n          via: ").Append(ip.Gateway).Append('\n');
                if (ip.Dns.Count > 0 || ip.Domain is not null) text.Append("      nameservers:\n");
                if (ip.Dns.Count > 0) text.Append("        addresses: [").Append(string.Join(", ", ip.Dns)).Append("]\n");
                if (ip.Domain is not null) text.Append("        search: [").Append(ip.Domain).Append("]\n");
                break;
            case LxcNetStack.Ifupdown:
                text.Append("auto eth0\niface eth0 inet static\n\taddress ").Append(ip.Cidr).Append('\n');
                if (ip.Gateway is not null) text.Append("\tgateway ").Append(ip.Gateway).Append('\n');
                text.Append("hostname $(hostname)\n");
                break;
            default:
                text.Append("[Match]\nName=eth0\n\n[Network]\nAddress=").Append(ip.Cidr).Append('\n');
                if (ip.Gateway is not null) text.Append("Gateway=").Append(ip.Gateway).Append('\n');
                foreach (var server in ip.Dns) text.Append("DNS=").Append(server).Append('\n');
                // Without a domain on the card, systemd-resolved does not send names ending in .local to the name servers.
                if (ip.Domain is not null) text.Append("Domains=").Append(ip.Domain).Append('\n');
                break;
        }
        return text.ToString();
    }

    /// <summary>What a system of this kind has by default, written back when no original was kept.</summary>
    public static string Dhcp(LxcNetStack stack) => stack switch
    {
        LxcNetStack.Netplan => "network:\n  version: 2\n  ethernets:\n    eth0:\n      dhcp4: true\n      dhcp-identifier: mac\n",
        LxcNetStack.Ifupdown => "auto eth0\niface eth0 inet dhcp\niface eth0 inet6 dhcp\nhostname $(hostname)\n",
        _ => "[Match]\nName=eth0\n\n[Network]\nDHCP=true\n\n[DHCPv4]\nUseDomains=true\nUseMTU=true\n\n[DHCP]\nClientIdentifier=mac\n",
    };

    /// <summary>
    /// The network of a link, from <c>ip -j -4 addr show dev</c> and <c>ip -j -4 route show default</c>. The router is the NAS's own
    /// default route when it goes through this link; on the private network it is the NAS itself, which routes and answers DNS.
    /// </summary>
    public static LxcIpNetwork? NetworkOf(string addrJson, string routeJson, string link)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(addrJson)) return null;
            string? host = null;
            var prefix = 0;
            foreach (var iface in System.Text.Json.JsonDocument.Parse(addrJson).RootElement.EnumerateArray())
            {
                if (!iface.TryGetProperty("addr_info", out var infos)) continue;
                foreach (var a in infos.EnumerateArray())
                {
                    if (host is not null || !a.TryGetProperty("local", out var local) || !a.TryGetProperty("prefixlen", out var length)) continue;
                    if (a.TryGetProperty("scope", out var scope) && scope.GetString() != "global") continue;
                    host = local.GetString();
                    prefix = length.GetInt32();
                }
            }
            if (host is null || prefix is < 1 or > 30 || !LxcRules.TryIpv4(host, out _)) return null;

            string? gateway = link == LxcRules.NatBridge ? host : null;
            if (gateway is null && !string.IsNullOrWhiteSpace(routeJson))
                foreach (var r in System.Text.Json.JsonDocument.Parse(routeJson).RootElement.EnumerateArray())
                    if (r.TryGetProperty("dev", out var dev) && dev.GetString() == link && r.TryGetProperty("gateway", out var via)
                        && LxcRules.TryIpv4(via.GetString(), out _))
                    {
                        gateway = via.GetString();
                        break;
                    }
            return new LxcIpNetwork(host, prefix, gateway);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>The first plain domain of the "search" or "domain" line of the resolver files ("." and names we would not write are skipped).</summary>
    public static string? SearchDomain(IEnumerable<string?> files)
    {
        foreach (var text in files)
            foreach (var line in (text ?? "").Split('\n'))
            {
                var words = line.Split([' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries);
                if (words.Length > 1 && words[0] is "search" or "domain" && words.Skip(1).FirstOrDefault(LxcRules.IsDomain) is { } domain) return domain;
            }
        return null;
    }

    /// <summary>The list of name servers of a system without a resolver of its own (Alpine): this is its whole content.</summary>
    public static string Resolv(LxcFixedIp ip) =>
        MarkLine(ip) + "\n" + (ip.Domain is null ? "" : "search " + ip.Domain + "\n") + string.Concat(ip.Dns.Select(server => "nameserver " + server + "\n"));
}

/// <summary>
/// The IPv4 address of a container: from DHCP, as every image does, or fixed, written in the container's own network files. LXC can
/// also give an address (lxc.net.0.ipv4.address), but the DHCP client of the image would then add a second one, and a container
/// without a fixed address in its files would set none of the name servers.
/// </summary>
public sealed partial class LxcService
{
    // The fake mode runs on Windows too, on files it wrote itself: nothing resolves the links there.
    string? ReadInContainer(string rootfs, string path, int max = 4096) =>
        Fake && !OperatingSystem.IsLinux()
            ? File.Exists(rootfs + "/" + path) ? File.ReadAllText(rootfs + "/" + path) : null
            : ContainerFile.Read(rootfs, path, max);

    /// <summary>The system of the container, from its own files; null when it is not one we know.</summary>
    LxcNetStack? NetStack(string rootfs)
    {
        if (rootfs.Length == 0) return null;
        if (ReadInContainer(rootfs, LxcNetwork.NetplanFile) is not null) return LxcNetStack.Netplan;
        if (ReadInContainer(rootfs, LxcNetwork.NetworkdFile) is not null) return LxcNetStack.Networkd;
        // The same file means something else on other systems that use ifupdown.
        if (ReadInContainer(rootfs, LxcNetwork.AlpineRelease) is not null && ReadInContainer(rootfs, LxcNetwork.InterfacesFile) is not null)
            return LxcNetStack.Ifupdown;
        return null;
    }

    public async Task<LxcIp> IpAsync(string name, CancellationToken ct = default)
    {
        await RequireAsync(name, ct);
        var rootfs = ReadConfig(name).RootFs;
        if (NetStack(rootfs) is not { } stack) return new LxcIp(false, false, null, null, null, []);
        if (LxcNetwork.Read(ReadInContainer(rootfs, LxcNetwork.FileOf(stack).Path)) is not { } ip) return new LxcIp(true, false, null, null, null, []);
        return new LxcIp(true, true, ip.Address, ip.Prefix, ip.Gateway, ip.Dns, ip.Domain);
    }

    /// <summary>
    /// The IPv4 network of a bridge ("" for the private network), read from the NAS: its address and prefix, and the router when the
    /// NAS reaches the other networks through this bridge. Null when the NAS has no address on it. Only there to suggest values.
    /// </summary>
    public async Task<LxcIpNetwork?> NetworkOfAsync(string bridge, CancellationToken ct = default)
    {
        var nat = bridge.Length == 0;
        if (!nat && Rules.ValidateBridge(bridge) is not null) return null;
        var link = nat ? LxcRules.NatBridge : bridge;
        var addr = await run.RunAsync("ip", ["-j", "-4", "addr", "show", "dev", link], ct: ct);
        var route = await run.RunAsync("ip", ["-j", "-4", "route", "show", "default"], ct: ct);
        var found = LxcNetwork.NetworkOf(addr.ExitCode == 0 ? addr.StdOut : "", route.ExitCode == 0 ? route.StdOut : "", link);
        // The private network of the LXC package, when its bridge cannot be read (not started yet, or the fake mode).
        found ??= nat ? new LxcIpNetwork("10.0.3.1", 24, "10.0.3.1") : null;
        // A bridge of the local network is on the network of the NAS: its names end in the same domain.
        return found is null || nat ? found : found with { Domain = SearchDomain() };
    }

    /// <summary>The domain the NAS completes short names with, from its own resolver files; null when it has none.</summary>
    string? SearchDomain()
    {
        var files = cfg.GetSection("Network:ResolvConf").Get<string[]>() ?? ["/etc/resolv.conf", "/run/systemd/resolve/resolv.conf"];
        return LxcNetwork.SearchDomain(files.Select(f =>
        {
            try { return File.Exists(f) ? File.ReadAllText(f) : null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }));
    }

    /// <summary>
    /// Writes the files of a stopped container: the address, the gateway and the name servers, or the way back to DHCP. The
    /// original files are kept next to the new ones the first time and put back for DHCP.
    /// </summary>
    public async Task SetIpAsync(string name, SetLxcIpRequest r)
    {
        if (LxcRules.ValidateIp(r) is { } e) throw new OperationException(e);
        await _configGate.WaitAsync();
        try
        {
            var ct = CancellationToken.None;
            EnsureNotBusy(name);
            await RequireAsync(name, ct);
            var c = ReadConfig(name);
            if (!c.Managed) throw new OperationException(Msg.F("UrsaNAS did not create the container “{0}”: its settings are not changed here.", name));
            if (await StateAsync(name, ct) != "stopped") throw new OperationException(Msg.F("Stop the container before changing its IP address."));
            if (c.Link is null) throw new OperationException(Msg.F("The container has no network card."));
            if (NetStack(c.RootFs) is not { } stack)
                throw new OperationException(Msg.F("UrsaNAS does not know how this system sets its IP address: change it inside the container."));
            try { Apply(c.RootFs, stack, r); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new OperationException(Msg.F("The network files of the container could not be changed: {0}", ex.Message));
            }
        }
        finally { _configGate.Release(); }
    }

    void Apply(string rootfs, LxcNetStack stack, SetLxcIpRequest r)
    {
        var (path, mode) = LxcNetwork.FileOf(stack);
        var ours = LxcNetwork.Read(ReadInContainer(rootfs, path)) is not null;
        // Alpine has no resolver of its own: its name servers are in resolv.conf, which DHCP rewrites.
        var resolv = stack == LxcNetStack.Ifupdown;
        if (r.Manual)
        {
            var ip = new LxcFixedIp(r.Address!, r.Prefix!.Value, string.IsNullOrEmpty(r.Gateway) ? null : r.Gateway, r.Dns ?? [],
                string.IsNullOrEmpty(r.Domain) ? null : r.Domain);
            if (resolv && (ip.Dns.Count > 0 || ip.Domain is not null)) ContainerFile.Replace(rootfs, LxcNetwork.ResolvFile, Encoding.UTF8.GetBytes(LxcNetwork.Resolv(ip)), 0x1A4, keepOriginal: true);
            else if (resolv) ContainerFile.RestoreOriginal(rootfs, LxcNetwork.ResolvFile);
            ContainerFile.Replace(rootfs, path, Encoding.UTF8.GetBytes(LxcNetwork.Fixed(stack, ip)), mode, keepOriginal: true);
            return;
        }
        // Back to DHCP: a file we did not write is left alone.
        if (!ours) return;
        if (!ContainerFile.RestoreOriginal(rootfs, path))
            ContainerFile.Replace(rootfs, path, Encoding.UTF8.GetBytes(LxcNetwork.Dhcp(stack)), mode, keepOriginal: false);
        if (resolv) ContainerFile.RestoreOriginal(rootfs, LxcNetwork.ResolvFile);
    }
}

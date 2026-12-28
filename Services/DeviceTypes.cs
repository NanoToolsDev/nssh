namespace nssh.Services;

// Known systems: how to recognize them and how their badge looks.
public static class DeviceTypes
{
    public static readonly IReadOnlyDictionary<string, (string Name, string Label, string Color)> All = new Dictionary<string, (string, string, string)>
    {
        ["almalinux"] = ("AlmaLinux", "ALM", "#0F4C81"), ["alpine"] = ("Alpine Linux", "ALP", "#0E5A7A"), ["amzn"] = ("Amazon Linux", "AMZ", "#B45309"),
        ["arch"] = ("Arch Linux", "ARC", "#14709E"), ["arista"] = ("Arista", "ARI", "#1E3A8A"), ["aruba"] = ("Aruba", "ARU", "#C2570C"),
        ["centos"] = ("CentOS", "CEN", "#6B2C91"), ["checkpoint"] = ("Check Point", "CHK", "#9D174D"), ["cisco"] = ("Cisco", "CSC", "#155E75"),
        ["darwin"] = ("macOS", "MAC", "#4B5563"), ["debian"] = ("Debian", "DEB", "#A8134B"), ["dell"] = ("Dell", "DEL", "#0369A1"),
        ["esxi"] = ("VMware ESXi", "ESX", "#4D7C0F"), ["extreme"] = ("Extreme Networks", "EXT", "#5B21B6"), ["fedora"] = ("Fedora", "FED", "#1D4E89"),
        ["fortigate"] = ("FortiGate", "FGT", "#B91C1C"), ["freebsd"] = ("FreeBSD", "BSD", "#7F1D1D"), ["gentoo"] = ("Gentoo", "GEN", "#54487A"),
        ["hpe"] = ("HPE", "HPE", "#0F766E"), ["huawei"] = ("Huawei", "HUA", "#BE123C"), ["juniper"] = ("Juniper", "JNP", "#3F6212"),
        ["kali"] = ("Kali Linux", "KAL", "#1E40AF"), ["linux"] = ("Linux (other)", "LIN", "#374151"), ["linuxmint"] = ("Linux Mint", "MNT", "#3F7D20"),
        ["manjaro"] = ("Manjaro", "MJR", "#0F766E"), ["mikrotik"] = ("MikroTik", "MKT", "#4B5563"), ["netbsd"] = ("NetBSD", "NBS", "#C2570C"),
        ["nixos"] = ("NixOS", "NIX", "#3B5BA5"), ["ol"] = ("Oracle Linux", "ORA", "#991B1B"), ["openbsd"] = ("OpenBSD", "OBS", "#92700C"),
        ["opensuse"] = ("openSUSE", "SUS", "#3F7D20"), ["openwrt"] = ("OpenWrt", "OWR", "#0369A1"), ["opnsense"] = ("OPNsense", "OPN", "#C2410C"),
        ["paloalto"] = ("Palo Alto", "PAN", "#C2410C"), ["pfsense"] = ("pfSense", "PFS", "#1E3A8A"), ["pop"] = ("Pop!_OS", "POP", "#0E7490"),
        ["proxmox"] = ("Proxmox", "PVE", "#C2570C"), ["qnap"] = ("QNAP", "QNP", "#1D4ED8"), ["raspbian"] = ("Raspberry Pi OS", "PI", "#9D174D"),
        ["rhel"] = ("Red Hat", "RHL", "#9B1C1C"), ["rocky"] = ("Rocky Linux", "RKY", "#0F766E"), ["ruckus"] = ("Ruckus", "RUC", "#B45309"),
        ["sles"] = ("SUSE Enterprise", "SLE", "#166534"), ["solaris"] = ("Solaris", "SOL", "#B45309"), ["sonicwall"] = ("SonicWall", "SNW", "#C2410C"),
        ["synology"] = ("Synology", "SYN", "#374151"), ["truenas"] = ("TrueNAS", "TNS", "#0369A1"), ["ubiquiti"] = ("Ubiquiti", "UBI", "#1D4ED8"),
        ["ubuntu"] = ("Ubuntu", "UBU", "#C2471C"), ["unraid"] = ("Unraid", "UNR", "#C2410C"), ["vyos"] = ("VyOS", "VYO", "#B45309"),
        ["windows"] = ("Windows", "WIN", "#1565C0"),
        ["xcp-ng"] = ("XCP-ng", "XCP", "#C2410C"), ["xenserver"] = ("XenServer", "XEN", "#1E40AF")
    };

    public static (string Label, string Color) Badge(string os) => All.TryGetValue(os, out var known)
        ? (known.Label, known.Color) : (os.Substring(0, Math.Min(3, os.Length)).ToUpperInvariant(), "#374151");

    private static readonly (string Text, string Id)[] Greetings =
    {
        ("FortiSSH", "fortigate"), ("xxxxxxx", "fortigate"), ("Aruba", "aruba"), ("Comware", "hpe"), ("Mocana", "hpe"), ("Cisco", "cisco"),
        ("ROSSSH", "mikrotik"), ("for_Windows", "windows"), ("HUAWEI", "huawei"), ("NetScreen", "juniper"), ("Sun_SSH", "solaris")
    };

    private static readonly (string Text, string Id)[] Versions =
    {
        ("FortiGate", "fortigate"), ("FortiOS", "fortigate"), ("FortiWiFi", "fortigate"), ("Aruba", "aruba"), ("AOS-CX", "aruba"),
        ("Comware", "hpe"), ("ProCurve", "hpe"), ("Hewlett", "hpe"), ("HPE", "hpe"), ("Cisco", "cisco"), ("Arista", "arista"), ("Junos", "juniper"),
        ("Palo Alto", "paloalto"), ("PAN-OS", "paloalto"), ("EdgeOS", "ubiquiti"), ("Ubiquiti", "ubiquiti"), ("UniFi", "ubiquiti"), ("VyOS", "vyos"),
        ("Huawei", "huawei"), ("ExtremeXOS", "extreme"), ("Extreme Networks", "extreme"), ("Ruckus", "ruckus"), ("Brocade", "ruckus"),
        ("SonicWall", "sonicwall"), ("SonicOS", "sonicwall"), ("Check Point", "checkpoint"), ("RouterOS", "mikrotik"), ("Dell", "dell")
    };

    private static string Match((string Text, string Id)[] list, string text) =>
        list.FirstOrDefault(x => text.Contains(x.Text, StringComparison.OrdinalIgnoreCase)).Id ?? "";
    public static string FromGreeting(string greeting) => Match(Greetings, greeting);
    public static string FromVersion(string output) => Match(Versions, output);

    // Read-only. Files show which appliance it is, because many of them call themselves Debian.
    public const string UnixQuestion = """sh -c 'm() { [ -e "$1" ] && echo "NSSH=$2"; }; m /etc/rpi-issue raspbian; m /usr/bin/pveversion proxmox; m /etc/synoinfo.conf synology; m /etc/config/uLinux.conf qnap; m /etc/unraid-version unraid; m /usr/bin/midclt truenas; m /usr/local/bin/midclt truenas; m /etc/pfSense-rc pfsense; m /usr/local/opnsense opnsense; m /usr/bin/ubnt-device-info ubiquiti; m /etc/board.info ubiquiti; cat /etc/os-release 2>/dev/null; echo "KERNEL=$(uname -s)"'""";

    public static string FromUnix(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string Value(string key) => lines.FirstOrDefault(l => l.StartsWith(key, StringComparison.Ordinal))?.Substring(key.Length).Trim('"', '\'').ToLowerInvariant() ?? "";
        string kernel = Value("KERNEL=");
        if (kernel.Length == 0 || kernel.Contains('$')) return "";
        if (Value("NSSH=") is { Length: > 0 } appliance) return appliance;
        string id = Value("ID=");
        if (id.StartsWith("opensuse")) return "opensuse";
        if (id is "xenenterprise" or "xenserver") return Value("NAME=").Contains("xcp") ? "xcp-ng" : "xenserver";
        if (id.Length > 0) return id;
        return kernel switch { "vmkernel" => "esxi", "sunos" => "solaris", _ => kernel };
    }
}
